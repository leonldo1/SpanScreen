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
        Thread videoThread;
        Thread cursorThread;
        volatile bool cursorRun;
        bool stopping;
        readonly object captureLock = new object();
        volatile int stillThresholdMs = 800;

        /// <summary>5.6.8：PNG 网络发送的后台状态；同一时刻只允许一张在途。</summary>
        sealed class StillSendState
        {
            public readonly byte[] Buffer = new byte[12 * 1024 * 1024];
            public volatile int Sending;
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
            bool ok = false;
            // 只有本次确实动过虚拟屏（排屏/改分辨率）才允许在失败时 DisableDisplay；
            // 对方还没授权就失败时，不能把本机原本已启用的虚拟屏关掉（S7）。
            bool vddTouched = false;
            try
            {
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

                // 先把看门狗挂上：之后任何一步失败/控制端崩溃，都能把虚拟屏关掉。
                try
                {
                    int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
                    string self = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
                    wd = NativeProcess.Start(self, "--vdd-watchdog " + pid);
                }
                catch (Exception ex) { Log.Write("extension watchdog: " + ex.Message); }

                // 5A/5B：B 支持 HELLO 2 时优先走单屏 DXGI 视频，不再启动本机 TightVNC 引擎。
                if (l.PeerVideo)
                {
                    System.Drawing.Rectangle? vddWin = VddController.GetVddBounds();
                    if (vddWin == null) { error = "找不到虚拟屏显示区域"; return false; }
                    // VDD 刚经历 DPI/模式切换，DXGI duplication 需要等显示栈稳定；
                    // 立即 AcquireNextFrame 会拿到 DXGI_ERROR_ACCESS_LOST（实测 rc=-2）。
                    Thread.Sleep(1000);
                    link = l;
                    watchdog = wd;
                    l.Disconnected += delegate
                    {
                        if (stopping) return;
                        string reason = "扩展屏连接已断开";
                        try { Stop(); } catch (Exception) { }
                        Action<string> h = Lost;
                        if (h != null) { try { h(reason); } catch (Exception) { } }
                    };
                    ManualResetEvent ready = new ManualResetEvent(false);
                    int vrc = -1;
                    string verr = "";
                    videoThread = new Thread(delegate()
                    {
                        try
                        {
                            // DXGI/D3D11 对象必须在同一个线程 Start/Frame；
                            // 跨线程 AcquireNextFrame 会返回 -2（实测）。
                            // 光标按“帧宽相对笔记本物理宽”的比例烘焙：原生 2160 帧 2×，
                            // 1080 回退帧 1×（接收端再 2× 放大），不会变成 4× 巨鼠。
                            double cursorScale = (l.PeerDpi / 100.0) * vddWin.Value.Width /
                                Math.Max(1, l.PeerWidth);
                            bool h264 = l.PeerH264;
                            int rc = -1;
                            // 同一进程可能先后连新旧 B；先恢复“烘焙光标”，
                            // 只有对端支持独立光标时才关闭。
                            DxgiCapture.SetCursorCompose(true);
                            lock (captureLock)
                            {
                                if (h264)
                                {
                                    // 5B：Intel QSV H.264（24Mbps，30fps，GOP=60 低延迟）。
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
                            // 原生采集器用 2 表示“找不到输出”。不能把这个值直接当 vrc：
                            // 外层用 vrc==2 表示 H.264 启动成功，两者会撞车（S8）。
                            if (rc != 0) { verr = "DXGI 采集启动失败 rc=" + rc; vrc = -4; return; }
                            string err;
                            if (!l.StartVideo(vddWin.Value.Width, vddWin.Value.Height,
                                h264 ? 2 : 1, out err))
                            {
                                verr = err;
                                vrc = -2;
                                DxgiCapture.Stop();
                                return;
                            }
                            vrc = h264 ? 2 : 0;
                            if (h264)
                                Log.Write("h264 encoder " + DxgiCapture.EncoderInfo());
                            // 5.7.0：B 支持独立光标时，采集帧不再烘焙光标；
                            // 光标由 60fps 小包单独发送，静止 PNG 期间也能移动。
                            if (l.PeerCursor)
                            {
                                if (DxgiCapture.SetCursorCompose(false))
                                {
                                    cursorRun = true;
                                    cursorThread = new Thread(delegate()
                                    {
                                        CursorLoop(vddWin.Value, cursorScale);
                                    });
                                    cursorThread.IsBackground = true;
                                    cursorThread.Start();
                                }
                                else Log.Write("cursor overlay: compose disable failed");
                            }
                        }
                        catch (Exception ex) { verr = ex.Message; vrc = -3; }
                        finally { ready.Set(); }
                        if (vrc == 2) VideoLoopH264();
                        else if (vrc == 0) VideoLoop();
                    });
                    videoThread.IsBackground = true;
                    videoThread.Start();
                    ready.WaitOne(10000);
                    if (vrc == 0 || vrc == 2)
                    {
                        Active = true;
                        ok = true;
                        Log.Write(string.Format(
                            "extension video active codec={0} peer={1} region={2},{3} {4}x{5}",
                            vrc == 2 ? "h264" : "jpeg", PeerText, vddWin.Value.X,
                            vddWin.Value.Y, vddWin.Value.Width, vddWin.Value.Height));
                        return true;
                    }
                    if (vrc == -2)
                    {
                        error = "视频模式启动失败：" + verr;
                        return false;
                    }
                    Log.Write("dxgi video start failed rc=" + vrc + " " + verr + ", fallback engine");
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
                    try { lock (captureLock) DxgiCapture.Stop(); } catch (Exception) { }
                    try { l.Close(); } catch (Exception) { }
                    try { if (wd != null) wd.Kill(); } catch (Exception) { }
                    if (wd != null) { try { wd.Dispose(); } catch (Exception) { } }
                    try { System.Threading.Thread.Sleep(250); } catch (Exception) { }
                    if (vddTouched) { try { VddController.DisableDisplay(); } catch (Exception) { } }
                    Log.Write("extension start failed, cleaned: " + error);
                }
            }
        }

        /// <summary>5.7.0：60fps 光标小包；位置/形状变化才发，不占视频背压许可。</summary>
        void CursorLoop(System.Drawing.Rectangle region, double scale)
        {
            DisplayCursorSampler sampler = new DisplayCursorSampler();
            Log.Write("cursor overlay start scale=" + scale.ToString("0.##"));
            int packets = 0, shapes = 0;
            long lastSend = 0;
            try
            {
                while (cursorRun && !stopping)
                {
                    DisplayLink l = link;
                    if (l == null || !l.Connected) break;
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
                    lock (captureLock)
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
                    lock (captureLock)
                        rc = DxgiCapture.FrameH264(buf, buf.Length, out len, out w, out h,
                            15, out key, out hash, out changed);
                    if (changed != 0)
                    {
                        lastChange = DateTime.UtcNow;
                        if (stillEncoding)
                        {
                            DxgiCapture.StillCancel();
                            stillCanceled = true;
                            Log.Write("h264 still cancel (screen changed)");
                        }
                        if (stillSend.Sending != 0)
                        {
                            // 网络写已经发出，无法撤回；标记作废，等它写完再恢复 H.264。
                            stillSend.Canceled = 1;
                            Log.Write("h264 still send cancel pending");
                        }
                        if (stillMode)
                        {
                            stillMode = false;
                            resumeDiscard = 1;
                            lock (captureLock) DxgiCapture.ForceKeyframe();
                            Log.Write("h264 resume after still");
                        }
                    }
                    // 静止检查每轮都做；PNG 编码放后台，视频线程只做快照和轮询。
                    if (!stillMode && !stillEncoding &&
                        stillSend.Sending == 0 && stillSend.Done == 0 &&
                        DateTime.UtcNow >= stillFailUntil &&
                        (DateTime.UtcNow - lastChange).TotalMilliseconds > stillThresholdMs)
                    {
                        Log.Write("h264 still due changed=" + changed + " rc=" + rc +
                            " " + DxgiCapture.EncoderInfo() + " " +
                            DxgiCapture.EncoderTiming());
                        // 先把本轮已取到的包发掉，再补喂一帧重复帧把编码器尾帧挤出来；
                        // 否则最后一个字要等 800ms 后的 PNG 才出现。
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
                        int tl, tw, th, tk;
                        int tr = DxgiCapture.FlushH264(tail, tail.Length,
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
                        int ss = DxgiCapture.StillStart();
                        if (ss == 0)
                        {
                            stillEncoding = true;
                            stillCanceled = false;
                            Log.Write("h264 still start (async)");
                        }
                        else if (ss == 1)
                        {
                            // 上一张已取消但后台仍在收尾：继续轮询，别卡住状态。
                            stillEncoding = true;
                            stillCanceled = true;
                        }
                        else
                        {
                            // 缓冲不足/WIC 异常不能 30fps 重试；冷却 3 秒再试。
                            stillFailUntil = DateTime.UtcNow.AddSeconds(3);
                            Log.Write("h264 still start failed rc=" + ss +
                                ", cooldown 3s");
                        }
                    }
                    if (stillEncoding)
                    {
                        int sl, sw, sh;
                        int pr = DxgiCapture.StillPoll(still, still.Length,
                            out sl, out sw, out sh);
                        if (pr == 0)
                        {
                            stillEncoding = false;
                            bool canSend = !stillCanceled && sl > 0 &&
                                stillSend.Sending == 0 && stillSend.Done == 0;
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
                                            // 排队后、真正写 SSL 前若画面已变，直接作废。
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
                                            stillSend.Sending = 0;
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
                    if (stillSend.Sending == 0 && stillSend.Done != 0)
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
                        // 模式切换/驱动重置会让 duplication 失效；重建采集并继续同一显示通道。
                        // 新编码器首帧是 IDR，B 端解码器可直接接上新码流。
                        Log.Write("dxgi h264 capture lost rc=" + rc + ", restart");
                        if (stillEncoding)
                        {
                            DxgiCapture.StillCancel();
                            stillEncoding = false;
                            stillCanceled = false;
                        }
                        if (stillSend.Sending != 0)
                        {
                            stillSend.Canceled = 1;
                            Log.Write("h264 still send cancel pending (restart)");
                        }
                        lock (captureLock) DxgiCapture.Stop();
                        Thread.Sleep(500);
                        if (stopping) break;
                        System.Drawing.Rectangle? v = VddController.GetVddBounds();
                        if (v == null) { Log.Write("dxgi h264 restart: no vdd"); break; }
                        double cs = (l.PeerDpi / 100.0) * v.Value.Width /
                            Math.Max(1, l.PeerWidth);
                        int sr;
                        lock (captureLock)
                            sr = DxgiCapture.StartH264(v.Value.Left, v.Value.Top,
                                v.Value.Width, v.Value.Height, 24000000, cs);
                        Log.Write("dxgi h264 restart rc=" + sr);
                        if (sr == 0)
                            Log.Write("h264 encoder " + DxgiCapture.EncoderInfo());
                        if (sr != 0) break;
                        if (stopping)
                        {
                            lock (captureLock) DxgiCapture.Stop();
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
                        (!l.PeerStillChunk && stillSend.Sending != 0)) continue;
                    if (resumeDiscard > 0)
                    {
                        resumeDiscard--;
                        // 只丢管道里滞留的旧 P 帧；如果第一包已经是新 IDR，必须发出去。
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
        }

        bool SendStill(DisplayLink l, byte[] buf)
        {
            int len, w, h;
            int sr;
            lock (captureLock)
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
            if (stopping) return;
            stopping = true;
            Active = false;
            try { if (videoThread != null) videoThread.Join(2000); } catch (Exception) { }
            videoThread = null;
            cursorRun = false;
            try { if (cursorThread != null) cursorThread.Join(500); } catch (Exception) { }
            cursorThread = null;
            try { lock (captureLock) DxgiCapture.Stop(); } catch (Exception) { }
            try { if (link != null) link.Close(); } catch (Exception) { }
            link = null;
            try { if (engineTcp != null) engineTcp.Close(); } catch (Exception) { }
            engineTcp = null;
            try { if (engine != null) engine.Stop(); } catch (Exception) { }
            engine = null;
            // 引擎退出会卸载 screenhooks 全局钩子；等它卸完再做显示变更，
            // 避免 Chromium/Electron 的 GPU 进程在“钩子卸载 + 拔屏”同瞬间挂起。
            try { System.Threading.Thread.Sleep(300); } catch (Exception) { }
            bool disabled = false;
            try { disabled = VddController.DisableDisplay(); } catch (Exception) { }
            if (disabled)
            {
                try { if (watchdog != null) watchdog.Kill(); } catch (Exception) { }
            }
            else if (watchdog != null)
            {
                // 保留看门狗：控制端退出后它还会再尝试禁用虚拟屏，避免窗口掉进黑洞。
                Log.Write("extension display disable failed; watchdog left running");
            }
            if (watchdog != null) { watchdog.Dispose(); watchdog = null; }
            Log.Write("extension stopped");
        }

        public void Dispose() { Stop(); }
    }
}
