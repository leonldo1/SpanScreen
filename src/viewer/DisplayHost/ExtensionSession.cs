using System;
using System.Net.Sockets;
using System.Threading;
using System.Windows;

namespace NewLanVncViewer
{
    /// <summary>
    /// 主机 A 的扩展屏会话：查询 B 授权/分辨率 → 启用并排好虚拟屏 → 启动本地引擎 →
    /// 建立显示通道/中继；退出时停流、停引擎、禁用虚拟屏。
    /// 驱动安装由 UI 层在 Start 之前完成（需要管理员）。
    /// </summary>
    internal sealed class ExtensionSession : IDisposable
    {
        HostEngine engine;
        DisplayLink link;
        TcpClient engineTcp;
        NativeProcess watchdog;
        VddLease vddLease;
        bool vddOwned;
        NativeMediaLock.Slot captureSlot;
        Thread videoThread;
        Thread cursorThread;
        volatile bool cursorRun;
        volatile bool stopping;
        int stopFlag;
        readonly object cursorGeomLock = new object();
        System.Drawing.Rectangle cursorRegion;
        double cursorScaleLive = 1.0;
        // 复用进程级 NativeMediaLock.CaptureCallLock，消除跨模块并发踩踏 C++ 单例（DN-01 / CA-07）
        static object CaptureLock { get { return NativeMediaLock.CaptureCallLock; } }
        volatile int stillThresholdMs = 800;

        /// <summary>5.6.8：PNG 网络发送的后台状态；同一时刻只允许一张在途（去除 volatile 消除 CS0420）。</summary>
        sealed class StillSendState
        {
            public readonly byte[] Buffer = new byte[12 * 1024 * 1024];
            public int Sending;
            public volatile int Done;
            public volatile int Ok;
            public volatile int Canceled;
        }

        /// <summary>清晰优先=true 时停手 800ms 补 PNG；false 时 1500ms。</summary>
        public bool SharpMode
        {
            get { return stillThresholdMs <= 1000; }
            set { stillThresholdMs = value ? 800 : 1500; }
        }
        public event Action<string> Lost;
        public bool Active { get; private set; }
        public string PeerText { get; private set; }
        public string Hint { get; private set; }

        public bool Start(string host, int port, string password, out string error)
        {
            error = "";
            Hint = "";
            DisplayLink l = new DisplayLink();
            HostEngine e = new HostEngine();
            TcpClient tcp = null;
            NativeProcess wd = null;
            VddLease lease = null;
            NativeMediaLock.Slot capSlot = null;
            bool ok = false;
            // 只有本次确实动过虚拟屏（排屏/改分辨率）才允许在失败时 DisableDisplay；
            // 对方还没授权就失败时，不能把本机原本已启用的虚拟屏关掉（S7）。
            bool vddTouched = false;
            try
            {
                // VS-03: 跨进程虚拟屏租约互斥，防止与多屏协同/应用共享互拆唯一 MttVDD
                string leaseErr;
                lease = VddLease.TryAcquire("扩展屏", out leaseErr);
                if (lease == null)
                {
                    error = string.IsNullOrEmpty(leaseErr) ? "虚拟显示器正被其他会话占用" : leaseErr;
                    return false;
                }

                if (!l.QueryVideo(host, port, password, out error))
                {
                    // 对端不支持 HELLO 2：重连回落 HELLO 1（TightVNC 引擎）。
                    try { l.Close(); } catch (Exception) { }
                    l = new DisplayLink();
                    if (!l.Query(host, port, password, out error)) return false;
                }
                PeerText = l.PeerWidth + "x" + l.PeerHeight;
                if (!VddController.IsDevicePresent())
                {
                    error = "NEED_DRIVER";
                    return false;
                }
                string wakeErr;
                if (!VddController.EnsureDeviceEnabledForUse(true, out wakeErr))
                {
                    error = string.IsNullOrEmpty(wakeErr) ? "虚拟显示设备当前处于禁用状态，请启用后再试" : wakeErr;
                    return false;
                }
                // DN-06: 先把看门狗挂上再激活/修改虚拟屏，防止排屏阶段崩溃残留幽灵副屏！
                try
                {
                    int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
                    string self = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
                    wd = NativeProcess.Start(self, "--vdd-watchdog " + pid);
                }
                catch (Exception ex) { Log.Write("extension watchdog: " + ex.Message); }
                // 没有实现每显示器 DPI 时，高 DPI 笔记本按“逻辑分辨率”建虚拟屏，
                // 避免主机 100% 缩放下字小到看不清；接收端再放大到物理分辨率。
                int logicalW = l.PeerWidth;
                int logicalH = l.PeerHeight;
                if (l.PeerDpi >= 125)
                {
                    logicalW = Math.Max(640, l.PeerWidth * 100 / l.PeerDpi);
                    logicalH = Math.Max(480, l.PeerHeight * 100 / l.PeerDpi);
                }
                bool prepared = false;
                int vddW = logicalW, vddH = logicalH;
                // 1) 高清优先：按笔记本物理分辨率排屏，并自动把 VDD 缩放设成同一比例。
                //    这样 2160×1440@200% 会以 2160×1440 原生推送，接收端 1:1 不再放大。
                vddTouched = true;
                if (VddController.EnsureDisplay(l.PeerWidth, l.PeerHeight, 8))
                {
                    // 必须在目标分辨率下才能设 200%：先把 VDD 排到 2160×1440，
                    // 再 SET_DPI_SCALE；若驱动异步回到 800×600，PrepareNativeDpi 会重试。
                    int pct;
                    bool native = VddController.PrepareNativeDpi(
                        l.PeerWidth, l.PeerHeight, l.PeerDpi, out pct);
                    if (native)
                    {
                        vddW = l.PeerWidth;
                        vddH = l.PeerHeight;
                        prepared = true;
                        Log.Write("extension native auto dpi=" + pct + " peer=" + l.PeerDpi +
                            " size=" + vddW + "x" + vddH);
                    }
                    else
                    {
                        Log.Write("extension native dpi mismatch pct=" + pct +
                            " peer=" + l.PeerDpi);
                    }
                }
                // 2) 回退：VDD 设回 100%，用逻辑分辨率，接收端放大。自动 DPI 失败时才走这里。
                if (!prepared)
                {
                    DisplayConfigApi.SetVddDpiPercent(100);
                    Thread.Sleep(300);
                    int[][] candidates = new int[][]
                    {
                        new int[] { logicalW, logicalH },
                        new int[] { 1920, 1080 }
                    };
                    foreach (int[] c in candidates)
                    {
                        if (!VddController.EnsureDisplay(c[0], c[1], 8)) continue;
                        if (!VddController.PlaceRightOfPrimary(c[0], c[1])) continue;
                        vddW = c[0];
                        vddH = c[1];
                        prepared = true;
                        break;
                    }
                    Thread.Sleep(200);
                    if (prepared)
                        Hint = "自动 DPI 未生效，已用逻辑分辨率；可重试或检查显示设置。";
                }
                if (!prepared)
                {
                    error = VddController.IsDevicePresent()
                        ? "虚拟显示驱动已安装但虚拟屏未挂载，请重启主机（或重新安装驱动）后再试"
                        : "虚拟屏未启用/无法排屏，请检查虚拟显示驱动和分辨率";
                    return false;
                }
                // RFB 坐标要减去 Windows 虚拟桌面原点，主机左侧有负坐标副屏时才能对位。
                System.Drawing.Rectangle? bounds = VddController.GetVddRfbBounds();
                if (bounds == null)
                {
                    error = "找不到虚拟屏显示区域";
                    return false;
                }

                // 5A/5B：B 支持 HELLO 2 时优先走单屏 DXGI 视频，不再启动本机 TightVNC 引擎。
                if (l.PeerVideo)
                {
                    string capBusy;
                    capSlot = NativeMediaLock.TryAcquireCapture("扩展屏", out capBusy);
                    if (capSlot == null)
                    {
                        Log.Write("extension dxgi capture busy by " + capBusy + ", fallback engine");
                    }
                    else
                    {
                        System.Drawing.Rectangle? vddWin = VddController.GetVddBounds();
                        if (vddWin == null) { error = "找不到虚拟屏显示区域"; return false; }
                        // VDD 刚经历 DPI/模式切换，DXGI duplication 需要等显示栈稳定；
                        // 立即 AcquireNextFrame 会拿到 DXGI_ERROR_ACCESS_LOST（实测 rc=-2）。
                        Thread.Sleep(1000);
                        link = l;
                        watchdog = wd;
                        vddLease = lease;
                        vddOwned = vddTouched;
                        captureSlot = capSlot;
                        Action onDisc = delegate
                        {
                            if (stopping) return;
                            string reason = "扩展屏连接已断开";
                            try { Stop(); } catch (Exception) { }
                            Action<string> h = Lost;
                            if (h != null) { try { h(reason); } catch (Exception) { } }
                        };
                        l.Disconnected += onDisc;
                        ManualResetEvent ready = new ManualResetEvent(false);
                        int videoAborted = 0;
                        int vrc = -1;
                        string verr = "";
                        videoThread = new Thread(delegate()
                        {
                            try
                            {
                                double cursorScale = (l.PeerDpi / 100.0) * vddWin.Value.Width /
                                    Math.Max(1, l.PeerWidth);
                                lock (cursorGeomLock) { cursorRegion = vddWin.Value; cursorScaleLive = cursorScale; }
                                bool h264 = l.PeerH264;
                                int rc = -1;
                                lock (CaptureLock)
                                {
                                    DxgiCapture.SetCursorCompose(true);
                                    if (h264)
                                    {
                                        rc = DxgiCapture.StartH264(vddWin.Value.Left, vddWin.Value.Top,
                                            vddWin.Value.Width, vddWin.Value.Height, 24000000,
                                            cursorScale);
                                        if (rc != 0)
                                        {
                                            Log.Write("h264 capture start rc=" + rc + ", fallback jpeg");
                                            h264 = false;
                                        }
                                    }
                                    if (!h264)
                                        rc = DxgiCapture.Start(vddWin.Value.Left, vddWin.Value.Top,
                                            vddWin.Value.Width, vddWin.Value.Height, 80,
                                            cursorScale);
                                }
                                if (rc != 0) { verr = "DXGI 采集启动失败 rc=" + rc; vrc = -4; return; }
                                if (Interlocked.CompareExchange(ref videoAborted, 0, 0) != 0 || stopping)
                                {
                                    lock (CaptureLock) DxgiCapture.Stop();
                                    return;
                                }
                                string err;
                                if (!l.StartVideo(vddWin.Value.Width, vddWin.Value.Height,
                                    h264 ? 2 : 1, out err))
                                {
                                    verr = err;
                                    vrc = -2;
                                    lock (CaptureLock) DxgiCapture.Stop();
                                    return;
                                }
                                if (Interlocked.CompareExchange(ref videoAborted, 0, 0) != 0 || stopping)
                                {
                                    lock (CaptureLock) DxgiCapture.Stop();
                                    return;
                                }
                                vrc = h264 ? 2 : 0;
                                if (h264)
                                    Log.Write("h264 encoder " + DxgiCapture.EncoderInfo());
                                if (l.PeerCursor)
                                {
                                    bool disabledCompose;
                                    lock (CaptureLock) disabledCompose = DxgiCapture.SetCursorCompose(false);
                                    if (disabledCompose)
                                    {
                                        cursorRun = true;
                                        cursorThread = new Thread(CursorLoop);
                                        cursorThread.IsBackground = true;
                                        cursorThread.Start();
                                    }
                                    else Log.Write("cursor overlay: compose disable failed");
                                }
                            }
                            catch (Exception ex) { verr = ex.Message; vrc = -3; }
                            finally { ready.Set(); }
                            if (Interlocked.CompareExchange(ref videoAborted, 0, 0) != 0 || stopping) return;
                            try
                            {
                                if (vrc == 2) VideoLoopH264();
                                else if (vrc == 0) VideoLoop();
                            }
                            finally
                            {
                                // DN-01: 在初始化 COM 的同一 videoThread 上回收 DXGI 采集，避免跨线程 CoUninitialize 破坏 WPF STA。
                                lock (CaptureLock)
                                {
                                    try { DxgiCapture.StillCancel(); } catch (Exception) { }
                                    try { DxgiCapture.Stop(); } catch (Exception) { }
                                }
                            }
                        });
                        videoThread.IsBackground = true;
                        videoThread.Start();
                        bool signaled = ready.WaitOne(10000);
                        if (signaled && (vrc == 0 || vrc == 2))
                        {
                            Active = true;
                            ok = true;
                            Log.Write(string.Format(
                                "extension video active codec={0} peer={1} region={2},{3} {4}x{5}",
                                vrc == 2 ? "h264" : "jpeg", PeerText, vddWin.Value.X,
                                vddWin.Value.Y, vddWin.Value.Width, vddWin.Value.Height));
                            return true;
                        }
                        // DN-09: 视频就绪超时或失败回退 RFB 前，必须彻底终止原 videoThread 并重建独立 DisplayLink，
                        // 绝不可让残留 videoThread 与 RFB 回退并发混写同一 SslStream！
                        Interlocked.Exchange(ref videoAborted, 1);
                        l.Disconnected -= onDisc;
                        try { l.Close(); } catch (Exception) { }
                        try { if (videoThread != null) videoThread.Join(3000); } catch (Exception) { }
                        videoThread = null;
                        cursorRun = false;
                        try { if (cursorThread != null) cursorThread.Join(500); } catch (Exception) { }
                        cursorThread = null;
                        lock (CaptureLock) { try { DxgiCapture.StillCancel(); DxgiCapture.Stop(); } catch (Exception) { } }
                        try { capSlot.Dispose(); } catch (Exception) { }
                        capSlot = null;
                        captureSlot = null;
                        link = null;
                        watchdog = null;
                        vddLease = null;
                        vddOwned = false;

                        if (signaled && vrc == -2)
                        {
                            error = "视频模式启动失败：" + verr;
                            return false;
                        }
                        Log.Write("dxgi video start failed rc=" + vrc + " signaled=" + signaled + " " + verr + ", fallback engine");
                        // 重建干净的 DisplayLink 走 HELLO 1 RFB 回退
                        l = new DisplayLink();
                        if (!l.Query(host, port, password, out error)) return false;
                    }
                }

                if (!e.Start(out error)) return false;
                if (!l.Start(bounds.Value.X, bounds.Value.Y, bounds.Value.Width,
                    bounds.Value.Height, e.Password, out error))
                    return false;

                tcp = new TcpClient();
                tcp.NoDelay = true;
                tcp.Connect("127.0.0.1", e.Port);
                l.Disconnected += delegate
                {
                    if (stopping) return;
                    string reason = "扩展屏连接已断开";
                    try { Stop(); } catch (Exception) { }
                    Action<string> h = Lost;
                    if (h != null) { try { h(reason); } catch (Exception) { } }
                };
                l.AttachEngine(tcp.GetStream());

                engine = e;
                link = l;
                engineTcp = tcp;
                watchdog = wd;
                vddLease = lease;
                vddOwned = vddTouched;
                Active = true;
                ok = true;
                Log.Write(string.Format("extension active peer={0} region={1},{2} {3}x{4}",
                    PeerText, bounds.Value.X, bounds.Value.Y, bounds.Value.Width, bounds.Value.Height));
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (!ok)
                {
                    try { if (tcp != null) tcp.Close(); } catch (Exception) { }
                    try { e.Stop(); } catch (Exception) { }
                    try { l.Close(); } catch (Exception) { }
                    try { if (videoThread != null) videoThread.Join(2000); } catch (Exception) { }
                    videoThread = null;
                    // VS-03 / CA-07: 只有本会话持有采集槽时才可调 DxgiCapture.Stop，严禁误杀其他活跃模块的采集。
                    if (capSlot != null)
                    {
                        try { lock (CaptureLock) DxgiCapture.Stop(); } catch (Exception) { }
                        try { capSlot.Dispose(); } catch (Exception) { }
                    }
                    captureSlot = null;
                    try { System.Threading.Thread.Sleep(250); } catch (Exception) { }
                    bool disabled = true;
                    if (vddTouched && lease != null)
                    {
                        try { disabled = VddController.DisableDisplay(); } catch (Exception) { disabled = false; }
                    }
                    if (disabled)
                    {
                        try { if (wd != null) wd.Kill(); } catch (Exception) { }
                    }
                    if (wd != null) { try { wd.Dispose(); } catch (Exception) { } }
                    if (lease != null) { try { lease.Dispose(); } catch (Exception) { } }
                    vddLease = null;
                    vddOwned = false;
                    Log.Write("extension start failed, cleaned: " + error);
                }
            }
        }

        /// <summary>5.7.0：60fps 光标小包；位置/形状变化才发，不占视频背压许可（DN-11: 动态同步重建后的区域与缩放比）。</summary>
        void CursorLoop()
        {
            DisplayCursorSampler sampler = new DisplayCursorSampler();
            int packets = 0, shapes = 0;
            long lastSend = 0;
            try
            {
                while (cursorRun && !stopping)
                {
                    DisplayLink l = link;
                    if (l == null || !l.Connected) break;
                    System.Drawing.Rectangle region;
                    double scale;
                    lock (cursorGeomLock) { region = cursorRegion; scale = cursorScaleLive; }
                    long now = System.Diagnostics.Stopwatch.GetTimestamp();
                    bool force = lastSend == 0 ||
                        (now - lastSend) * 1000 /
                        System.Diagnostics.Stopwatch.Frequency >= 500;
                    byte[] packet;
                    int len;
                    if (sampler.Sample(region, scale, force, out packet, out len) && len > 0)
                    {
                        if (!l.SendVideoPacket(packet, len, 0, 0, 8))
                        {
                            Log.Write("cursor send failed, stop loop");
                            break;
                        }
                        lastSend = now;
                        if (packets++ == 0) Log.Write("cursor first packet len=" + len);
                        if (len > 32) shapes++;
                    }
                    Thread.Sleep(15);
                }
            }
            catch (Exception e) { Log.Write("cursor overlay: " + e.Message); }
            Log.Write("cursor overlay exit packets=" + packets + " shapes=" + shapes);
        }

        /// <summary>
        /// 5.7.1：PNG 分 32KB 块发送，每块之间检查取消。画面恢复时最多丢一个块
        /// 就发 abort 并让 H.264 接管；旧 B 没有 stillchunk 能力时仍走整包。
        /// </summary>
        bool SendStillChunks(DisplayLink l, byte[] png, int len,
            int w, int h, StillSendState st)
        {
            const int Chunk = 32 * 1024;
            int chunks = 0;
            for (int off = 0; off < len; off += Chunk)
            {
                if (stopping || st.Canceled != 0)
                {
                    byte[] ab = new byte[16];
                    l.SendVideoPacket(ab, ab.Length, 0, 0, 32);
                    Log.Write("h264 still aborted after chunks=" + chunks);
                    return true;
                }
                int n = Math.Min(Chunk, len - off);
                byte[] pkt = new byte[16 + n];
                Buffer.BlockCopy(BitConverter.GetBytes(len), 0, pkt, 0, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(off), 0, pkt, 4, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(w), 0, pkt, 8, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(h), 0, pkt, 12, 4);
                Buffer.BlockCopy(png, off, pkt, 16, n);
                if (!l.SendVideoPacket(pkt, pkt.Length, w, h, 16)) return false;
                chunks++;
            }
            if (stopping || st.Canceled != 0)
            {
                byte[] ab = new byte[16];
                l.SendVideoPacket(ab, ab.Length, 0, 0, 32);
                Log.Write("h264 still aborted after chunks=" + chunks);
            }
            return true;
        }

        void VideoLoop()
        {
            byte[] buf = new byte[4 * 1024 * 1024];
            try
            {
                while (!stopping)
                {
                    DisplayLink l = link;
                    if (l == null || !l.Connected) break;
                    int len, w, h;
                    int rc;
                    lock (CaptureLock)
                        rc = DxgiCapture.Frame(buf, buf.Length, out len, out w, out h, 200);
                    if (rc == 1) continue;
                    if (rc != 0) { Log.Write("dxgi video frame rc=" + rc); break; }
                    if (!l.SendVideoFrame(buf, len, w, h))
                    {
                        Log.Write("dxgi jpeg send failed, stop loop");
                        break;
                    }
                }
            }
            catch (Exception e) { Log.Write("dxgi video loop: " + e.Message); }
            Log.Write("dxgi video loop exit");
            // DN-07: JPEG 模式无 AckLoop，视频循环异常退出时必须主动触发 Stop() + Lost 拔除虚拟屏
            if (!stopping) TriggerUnexpectedStop("扩展屏视频通道已断开");
        }

        void TriggerUnexpectedStop(string reason)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                if (stopping) return;
                try { Stop(); } catch (Exception) { }
                Action<string> h = Lost;
                if (h != null) { try { h(reason); } catch (Exception) { } }
            });
        }

        /// <summary>
        /// 5B：H.264 连续编码；画面静止 800/1500ms（清晰优先/流畅）后发一张 PNG 无损帧并暂停 H.264 发送，
        /// 再次变化时丢一帧（编码器管道里那一帧）后恢复，GOP=60 保证 1 秒内恢复。
        /// </summary>
        void VideoLoopH264()
        {
            byte[] buf = new byte[16 * 1024 * 1024];
            byte[] tail = new byte[4 * 1024 * 1024];
            byte[] still = new byte[32 * 1024 * 1024];
            StillSendState stillSend = new StillSendState();
            bool stillMode = false;
            bool stillEncoding = false;
            bool stillCanceled = false;
            int resumeDiscard = 0;
            DateTime lastChange = DateTime.UtcNow;
            DateTime stillFailUntil = DateTime.MinValue;
            long frameInterval = System.Diagnostics.Stopwatch.Frequency / 30;
            long nextFrame = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                while (!stopping)
                {
                    long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                    long waitTicks = nextFrame - nowTicks;
                    if (waitTicks > 0)
                    {
                        int waitMs = (int)(waitTicks * 1000 /
                            System.Diagnostics.Stopwatch.Frequency);
                        if (waitMs > 0) Thread.Sleep(waitMs);
                    }
                    nextFrame = System.Diagnostics.Stopwatch.GetTimestamp() + frameInterval;
                    DisplayLink l = link;
                    if (l == null || !l.Connected) break;
                    bool sentThisLoop = false;
                    int len, w, h, key, changed;
                    ulong hash;
                    int rc;
                    lock (CaptureLock)
                        rc = DxgiCapture.FrameH264(buf, buf.Length, out len, out w, out h,
                            15, out key, out hash, out changed);
                    if (changed != 0)
                    {
                        lastChange = DateTime.UtcNow;
                        if (stillEncoding)
                        {
                            lock (CaptureLock) DxgiCapture.StillCancel();
                            stillCanceled = true;
                            Log.Write("h264 still cancel (screen changed)");
                        }
                        if (Interlocked.CompareExchange(ref stillSend.Sending, 0, 0) != 0)
                        {
                            // 网络写已经发出，无法撤回；标记作废，等它写完再恢复 H.264。
                            stillSend.Canceled = 1;
                            Log.Write("h264 still send cancel pending");
                        }
                        if (stillMode)
                        {
                            stillMode = false;
                            resumeDiscard = 1;
                            lock (CaptureLock) DxgiCapture.ForceKeyframe();
                            Log.Write("h264 resume after still");
                        }
                    }
                    // 静止检查每轮都做；PNG 编码放后台，视频线程只做快照和轮询。
                    if (!stillMode && !stillEncoding &&
                        Interlocked.CompareExchange(ref stillSend.Sending, 0, 0) == 0 && stillSend.Done == 0 &&
                        DateTime.UtcNow >= stillFailUntil &&
                        (DateTime.UtcNow - lastChange).TotalMilliseconds > stillThresholdMs)
                    {
                        Log.Write("h264 still due changed=" + changed + " rc=" + rc +
                            " " + DxgiCapture.EncoderInfo() + " " +
                            DxgiCapture.EncoderTiming());
                        if (rc == 0 && len > 0)
                        {
                            if (!l.SendVideoPacket(buf, len, w, h,
                                2 | (key != 0 ? 1 : 0)))
                            {
                                Log.Write("h264 tail head send failed");
                                break;
                            }
                            sentThisLoop = true;
                        }
                        if (stopping) break;
                        int tl, tw, th, tk, tr;
                        lock (CaptureLock)
                            tr = DxgiCapture.FlushH264(tail, tail.Length,
                                out tl, out tw, out th, out tk);
                        if (tr == 0 && tl > 0)
                        {
                            if (!l.SendVideoPacket(tail, tl, tw, th,
                                2 | (tk != 0 ? 1 : 0)))
                            {
                                Log.Write("h264 tail flush send failed");
                                break;
                            }
                            Log.Write("h264 tail flushed " + tw + "x" + th +
                                " bytes=" + tl + " " + DxgiCapture.EncoderTiming());
                        }
                        if (stopping) break;
                        int ss;
                        lock (CaptureLock) ss = DxgiCapture.StillStart();
                        if (ss == 0)
                        {
                            stillEncoding = true;
                            stillCanceled = false;
                            Log.Write("h264 still start (async)");
                        }
                        else if (ss == 1)
                        {
                            stillEncoding = true;
                            stillCanceled = true;
                        }
                        else
                        {
                            stillFailUntil = DateTime.UtcNow.AddSeconds(3);
                            Log.Write("h264 still start failed rc=" + ss +
                                ", cooldown 3s");
                        }
                    }
                    if (stillEncoding)
                    {
                        int sl, sw, sh, pr;
                        lock (CaptureLock)
                            pr = DxgiCapture.StillPoll(still, still.Length,
                                out sl, out sw, out sh);
                        if (pr == 0)
                        {
                            stillEncoding = false;
                            bool canSend = !stillCanceled && sl > 0 &&
                                Interlocked.CompareExchange(ref stillSend.Sending, 0, 0) == 0 && stillSend.Done == 0;
                            if (canSend)
                            {
                                byte[] dst = sl <= stillSend.Buffer.Length
                                    ? stillSend.Buffer : new byte[sl];
                                Buffer.BlockCopy(still, 0, dst, 0, sl);
                                stillSend.Ok = 0;
                                stillSend.Canceled = 0;
                                if (Interlocked.CompareExchange(
                                    ref stillSend.Sending, 1, 0) == 0)
                                {
                                    stillMode = true;
                                    Log.Write("h264 still ready " + sw + "x" + sh +
                                        " bytes=" + sl + ", async send");
                                    DisplayLink sendLink = l;
                                    int sendLen = sl, sendW = sw, sendH = sh;
                                    bool chunked = l.PeerStillChunk;
                                    long sendT0 = System.Diagnostics.Stopwatch.GetTimestamp();
                                    ThreadPool.QueueUserWorkItem(delegate
                                    {
                                        bool ok = false;
                                        bool skipped = stillSend.Canceled != 0;
                                        try
                                        {
                                            if (!skipped)
                                            {
                                                ok = chunked
                                                    ? SendStillChunks(sendLink, dst, sendLen,
                                                        sendW, sendH, stillSend)
                                                    : sendLink.SendVideoPacket(dst, sendLen,
                                                        sendW, sendH, 4);
                                            }
                                            else ok = true;
                                        }
                                        catch (Exception e)
                                        {
                                            Log.Write("h264 still send: " + e.Message);
                                        }
                                        finally
                                        {
                                            long ms = (System.Diagnostics.Stopwatch.GetTimestamp() -
                                                sendT0) * 1000 /
                                                System.Diagnostics.Stopwatch.Frequency;
                                            stillSend.Ok = ok ? 1 : 0;
                                            stillSend.Done = 1;
                                            Interlocked.Exchange(ref stillSend.Sending, 0);
                                            Log.Write("h264 still sent async ok=" + ok +
                                                " skipped=" + skipped + " bytes=" + sendLen +
                                                " ms=" + ms);
                                        }
                                    });
                                }
                            }
                            else if (stillCanceled)
                            {
                                Log.Write("h264 still discarded (changed)");
                            }
                            else
                            {
                                Log.Write("h264 still discarded (send busy)");
                            }
                            stillCanceled = false;
                        }
                        else if (pr != 1)
                        {
                            bool canceled = stillCanceled;
                            stillEncoding = false;
                            stillCanceled = false;
                            if (pr == -2 && !canceled)
                            {
                                stillFailUntil = DateTime.UtcNow.AddSeconds(3);
                                Log.Write("h264 still failed rc=" + pr +
                                    ", cooldown 3s");
                            }
                            else Log.Write("h264 still done rc=" + pr);
                        }
                    }
                    if (Interlocked.CompareExchange(ref stillSend.Sending, 0, 0) == 0 && stillSend.Done != 0)
                    {
                        int sendOk = stillSend.Ok;
                        int sendCanceled = stillSend.Canceled;
                        stillSend.Done = 0;
                        stillSend.Ok = 0;
                        stillSend.Canceled = 0;
                        if (sendOk == 0 || sendCanceled != 0)
                        {
                            stillMode = false;
                            Log.Write("h264 still async " +
                                (sendOk == 0 ? "failed" : "canceled"));
                        }
                    }
                    if (rc == 1) continue;
                    if (rc == 3) { Thread.Sleep(4); continue; }
                    if (rc == -2 || rc == -4)
                    {
                        // DN-07 + DN-11: 模式切换或宿主弹 UAC 安全桌面导致 E_ACCESSDENIED (rc=5) 时持续退避重试，
                        // 并同步更新 CursorLoop 坐标区域；彻底失败时触发 Stop() + Lost 拔屏。
                        Log.Write("dxgi h264 capture lost rc=" + rc + ", restart");
                        if (stillEncoding)
                        {
                            lock (CaptureLock) DxgiCapture.StillCancel();
                            stillEncoding = false;
                            stillCanceled = false;
                        }
                        if (Interlocked.CompareExchange(ref stillSend.Sending, 0, 0) != 0)
                        {
                            stillSend.Canceled = 1;
                            Log.Write("h264 still send cancel pending (restart)");
                        }
                        lock (CaptureLock) DxgiCapture.Stop();

                        int sr = -1;
                        System.Drawing.Rectangle? v = null;
                        double cs = 1.0;
                        DateTime retryUntil = DateTime.UtcNow.AddSeconds(30);
                        while (!stopping && l.Connected && DateTime.UtcNow < retryUntil)
                        {
                            Thread.Sleep(500);
                            if (stopping || !l.Connected) break;
                            v = VddController.GetVddBounds();
                            if (v == null) { Log.Write("dxgi h264 restart: no vdd"); break; }
                            cs = (l.PeerDpi / 100.0) * v.Value.Width / Math.Max(1, l.PeerWidth);
                            lock (CaptureLock)
                                sr = DxgiCapture.StartH264(v.Value.Left, v.Value.Top,
                                    v.Value.Width, v.Value.Height, 24000000, cs);
                            Log.Write("dxgi h264 restart rc=" + sr);
                            if (sr == 0) break;
                            // rc == 5 (E_ACCESSDENIED, UAC/锁屏安全桌面) 或暂时不可用时继续退避重试
                            if (sr != 5 && sr != 2) break;
                        }
                        if (sr == 0 && v != null)
                        {
                            lock (cursorGeomLock) { cursorRegion = v.Value; cursorScaleLive = cs; }
                            Log.Write("h264 encoder " + DxgiCapture.EncoderInfo());
                        }
                        if (sr != 0) break;
                        if (stopping)
                        {
                            lock (CaptureLock) DxgiCapture.Stop();
                            break;
                        }
                        stillMode = false;
                        resumeDiscard = 0;
                        lastChange = DateTime.UtcNow;
                        continue;
                    }
                    if (rc != 0) { Log.Write("dxgi h264 frame rc=" + rc); break; }
                    if (sentThisLoop) continue;
                    if (stillMode ||
                        (!l.PeerStillChunk && Interlocked.CompareExchange(ref stillSend.Sending, 0, 0) != 0)) continue;
                    if (resumeDiscard > 0)
                    {
                        resumeDiscard--;
                        if (key == 0) continue;
                    }
                    if (!l.SendVideoPacket(buf, len, w, h, 2 | (key != 0 ? 1 : 0)))
                    {
                        Log.Write("h264 send failed, stop loop");
                        break;
                    }
                }
            }
            catch (Exception e) { Log.Write("dxgi h264 loop: " + e.Message); }
            Log.Write("dxgi h264 loop exit " + DxgiCapture.EncoderInfo() + " " +
                DxgiCapture.EncoderTiming());
            // DN-07: 非主动停止退出时（如 UAC 彻底超时或采集失败）主动触发 Stop() + Lost 清理虚拟屏
            if (!stopping) TriggerUnexpectedStop("扩展屏画面采集已中断");
        }

        bool SendStill(DisplayLink l, byte[] buf)
        {
            int len, w, h;
            int sr;
            lock (CaptureLock)
                sr = DxgiCapture.Still(buf, buf.Length, out len, out w, out h);
            if (sr == 0 && len > 0)
            {
                l.SendVideoPacket(buf, len, w, h, 4);
                Log.Write("h264 still sent " + w + "x" + h + " bytes=" + len);
                return true;
            }
            Log.Write("h264 still failed rc=" + sr + " len=" + len);
            return false;
        }

        public void Stop()
        {
            if (Interlocked.Exchange(ref stopFlag, 1) != 0) return;
            stopping = true;
            Active = false;
            cursorRun = false;

            // DN-01: 必须先关闭 link / engineTcp 打断任何阻塞的 SendVideoPacket（15s 写超时），
            // 再 Join videoThread / cursorThread，最后才调 DxgiCapture.Stop() 释放原生 C++ 指针！
            DisplayLink l = link; link = null;
            try { if (l != null) l.Close(); } catch (Exception) { }
            TcpClient et = engineTcp; engineTcp = null;
            try { if (et != null) et.Close(); } catch (Exception) { }

            Thread vt = videoThread; videoThread = null;
            try { if (vt != null && vt != Thread.CurrentThread) vt.Join(3000); } catch (Exception) { }
            Thread ct = cursorThread; cursorThread = null;
            try { if (ct != null && ct != Thread.CurrentThread) ct.Join(1000); } catch (Exception) { }

            NativeMediaLock.Slot slot = captureSlot; captureSlot = null;
            if (slot != null)
            {
                // VS-03 / CA-07: 仅当本会话真正持有 captureSlot 时才停止 DXGI 采集，绝不误杀协同/应用共享的采集会话。
                lock (CaptureLock)
                {
                    try { DxgiCapture.StillCancel(); } catch (Exception) { }
                    try { DxgiCapture.Stop(); } catch (Exception) { }
                }
                try { slot.Dispose(); } catch (Exception) { }
            }

            HostEngine eng = engine; engine = null;
            try { if (eng != null) eng.Stop(); } catch (Exception) { }
            if (eng != null) { try { System.Threading.Thread.Sleep(300); } catch (Exception) { } }

            VddLease lease = vddLease; vddLease = null;
            bool ownsVdd = vddOwned && lease != null;
            vddOwned = false;
            bool disabled = true;
            if (ownsVdd)
            {
                // VS-03: 仅当本会话持有 VddLease 且确实启用过 VDD 时才禁用虚拟屏，否则会强拆其他活跃会话的虚拟屏。
                disabled = false;
                try { disabled = VddController.DisableDisplay(); } catch (Exception) { }
            }
            if (disabled)
            {
                try { if (watchdog != null) watchdog.Kill(); } catch (Exception) { }
            }
            else if (watchdog != null)
            {
                Log.Write("extension display disable failed; watchdog left running");
            }
            if (watchdog != null) { try { watchdog.Dispose(); } catch (Exception) { } watchdog = null; }
            if (lease != null) { try { lease.Dispose(); } catch (Exception) { } }
            Log.Write("extension stopped");
        }

        public void Dispose() { Stop(); }
    }
}
