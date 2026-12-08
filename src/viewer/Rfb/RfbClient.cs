using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace NewLanVncViewer
{
    internal sealed class RfbClient : IDisposable, ITightSource
    {
        public string Host { get; private set; }
        public int Port { get; private set; }
        public string Password { get { return password; } }
        public int Width { get; private set; }
        public int Height { get; private set; }
        /// <summary>当前只请求的桌面矩形（副屏只读模式）。默认等于整屏。</summary>
        public int ViewX { get; private set; }
        public int ViewY { get; private set; }
        public int ViewW { get; private set; }
        public int ViewH { get; private set; }
        /// <summary>最近一次 PointerPos(-232) 的桌面坐标；没有收到过时为 false。</summary>
        public bool RemotePointerValid { get; private set; }
        public int RemotePointerX { get; private set; }
        public int RemotePointerY { get; private set; }
        /// <summary>桌面尺寸每变化一次 +1；UI 用它判断"新尺寸的首帧是否已经画过"。</summary>
        public int SizeSeq { get { return sizeSeq; } }
        public string DesktopName { get; private set; }
        public CursorInfo Cursor { get; private set; }
        public int TightRects { get; private set; }
        public int HextileRects { get; private set; }
        public int RawRects { get; private set; }
        public int CopyRects { get; private set; }
        public int ZrleRects { get; private set; }
        public string EncodingSummary
        {
            get
            {
                if (TightRects > 0) return "Tight";
                if (ZrleRects > 0) return "ZRLE";
                if (HextileRects > 0) return "Hextile";
                if (RawRects > 0) return "Raw";
                return "—";
            }
        }
        public string TlsFingerprint { get; private set; }
        public bool TlsFirstUse { get; private set; }
        /// <summary>首次连接时核对指纹：参数 (host:port, fingerprint)，返回 true 才继续认证。</summary>
        public Func<string, string, bool> FirstUseConfirm;
        public Framebuffer Framebuffer { get; private set; }
        public bool IsConnected { get { return connected; } }
        public long BytesReceived { get { return Interlocked.Read(ref bytesReceived); } }

        public event Action FrameUpdated;
        public event Action<int, int> DesktopSizeChanged;
        public event Action<string> ClipboardReceived;
        public event Action<string> Disconnected;
        public event Action<string> Status;
        public event Action CursorChanged;
        /// <summary>远端主机鼠标位置（PointerPos -232），坐标为整块桌面，不是裁剪区域。</summary>
        public event Action<int, int> PointerPosChanged;
        /// <summary>手动/自动全量刷新后，收到"实质像素更新"时触发（不是光标或 1×1 心跳）。</summary>
        public event Action RefreshCompleted;

        volatile bool refreshPending;
        readonly Stopwatch decodeWatch = new Stopwatch();
        // 请求→帧到达的间隔采样（只观察，不改变请求策略）。
        // 注意：服务端在没有画面变化时会挂起更新请求，所以样本包含"等待变化"的时间，
        // 不能直接当成 RTT；它的用途是判断"提前请求"值不值得做。
        long requestSentTicks;
        long latSumMs;
        int latCount;
        int latMaxMs;
        /// <summary>上一个 FramebufferUpdate 的读取+解码耗时（毫秒）。</summary>
        public double LastDecodeMs { get; private set; }

        /// <summary>
        /// 取走并清零"请求发出→帧到达"的采样；没有样本返回 null。
        /// 该值包含服务端等待画面变化的时间，只用于判断"提前请求"是否有优化空间。
        /// </summary>
        public string TakeLatencyStats()
        {
            int n = Interlocked.Exchange(ref latCount, 0);
            long sum = Interlocked.Exchange(ref latSumMs, 0);
            int max = Interlocked.Exchange(ref latMaxMs, 0);
            if (n <= 0) return null;
            return string.Format("reqframe avg={0:F0}ms max={1}ms n={2}", sum / (double)n, max, n);
        }
        /// <summary>最近一帧到达的时刻（Stopwatch 时间戳），UI 用它估算"帧到了多久才画出来"。</summary>
        public long LastFrameTimestamp { get; private set; }

        readonly string password;
        /// <summary>标准明文 VNC（用于 RealVNC Server 配成 VNC Password 的场景）；默认走 TLS。</summary>
        public bool Plain { get; set; }
        /// <summary>
        /// 1 帧请求流水线：只给固定区域、不会中途改分辨率的接收端启用。
        /// 普通查看器保持关闭，避免 DesktopSize/切区域时的请求顺序问题。
        /// </summary>
        public bool PipelineEnabled { get; set; }
        volatile int qualityOverride = int.MinValue;
        /// <summary>流畅档的动态画质：大面积变化切 JPEG，停手 1s 回无损并整屏补清。</summary>
        public bool AutoQuality { get; set; }
        readonly object autoLk = new object();
        bool autoSmoothActive;
        DateTime autoLastHeavyUtc;
        TcpClient plainTcp;
        TlsConnection tls;
        Stream stream;
        Thread reader;
        Thread writer;
        Thread watchdog;
        long lastReceive;
        volatile bool firstFrameDecoded;   // 收到过第一帧实质像素
        BlockingCollection<byte[]> sendQueue;
        readonly ConcurrentQueue<byte[]> urgentQueue = new ConcurrentQueue<byte[]>();
        // 写线程的唤醒信号：urgent 入队后立刻唤醒，别再靠 TryTake(20) 的轮询，
        // 否则键鼠事件在静止画面下平均要凭空多等 10ms。
        readonly AutoResetEvent dataReady = new AutoResetEvent(false);
        volatile bool connected;
        int failFlag;
        long bytesReceived;
        byte[] rawScratch = new byte[0];
        byte[] zrleCompressed = new byte[0];
        internal ZlibDecoder Zlib;
        readonly TightDecoder Tight = new TightDecoder();
        readonly object pointerLock = new object();
        readonly AutoResetEvent pointerEvent = new AutoResetEvent(false);
        Thread pointerThread;
        byte pointerMask;
        int pointerX;
        int pointerY;
        bool pointerDirty;
        volatile bool paused;
        readonly byte[] oneByte = new byte[1];
        // 读缓冲：ReaderLoop 线程独占（解码器也在该线程），写线程只写 stream，不共享。
        readonly byte[] netBuf = new byte[64 * 1024];
        int netPos;
        int netLen;
        int sizeSeq;
        // 尺寸变化后、新尺寸的第一批真实像素到达前为 true：
        // 此时 Framebuffer 全是 0（黑屏），不能据此宣告"画面已就绪"并解封输入（S5）。
        volatile bool sizePixelsPending;
        public bool SizePixelsPending { get { return sizePixelsPending; } }
        int pendingViewX, pendingViewY, pendingViewW, pendingViewH;

        public RfbClient(string host, int port, string password)
        {
            Host = host;
            Port = port;
            this.password = password ?? "";
        }

        public void Connect()
        {
            try
            {
                if (Plain)
                {
                    // 标准 RFB：不套 TLS，直接读服务器发来的 "RFB xxx.yyy"。
                    plainTcp = new TcpClient();
                    plainTcp.NoDelay = true;
                    plainTcp.ReceiveTimeout = 15000;
                    IAsyncResult ar = plainTcp.BeginConnect(Host, Port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(5000) || !plainTcp.Connected)
                        throw new Exception("连接超时：" + Host + ":" + Port);
                    plainTcp.EndConnect(ar);
                    stream = plainTcp.GetStream();
                    TlsFingerprint = "";
                    TlsFirstUse = false;
                }
                else
                {
                    tls = TlsConnection.Connect(Host, Port);
                    stream = tls.Stream;
                    TlsFingerprint = tls.Fingerprint;
                    TlsFirstUse = tls.FirstUse;

                    // 首次连接：默认静默记录指纹（TOFU），不再弹核对窗。
                    // 只保留"调用方显式挂了 FirstUseConfirm 就按它判断"的能力，供无头自检用；
                    // 指纹变化（Mismatch）仍然在 TLS 回调里直接拒绝，防中途换证书。
                    if (TlsFirstUse)
                    {
                        Func<string, string, bool> confirm = FirstUseConfirm;
                        if (confirm != null && !confirm(Host + ":" + Port, TlsFingerprint))
                            throw new CertNotTrustedException("已取消：未信任该被控端证书");
                        CertPinStore.Trust(Host, Port, TlsFingerprint);
                    }
                }

                byte[] ver = new byte[12];
                ReadExact(ver, 0, 12);
                string version = Encoding.ASCII.GetString(ver).Trim();
                // 按 RFB 规范协商：解析服务端主/次版本，回 min(服务端, 3.8)。
                // RealVNC/TigerVNC 可能发 5.0 或 3.889，只要 >= 3.8 就回 3.8 继续。
                int major, minor;
                if (!TryParseRfbVersion(version, out major, out minor))
                    throw new Exception("服务端 RFB 版本无法识别：" + version);
                if (major < 3 || (major == 3 && minor < 8))
                    throw new Exception("服务端 RFB 版本过低（需要 3.8 及以上）：" + version);
                WriteDirect(Encoding.ASCII.GetBytes("RFB 003.008\n"));

                int count = ReadByte();
                if (count == 0)
                {
                    int len = (int)ReadU32();
                    string reason = ReadString(len);
                    throw new Exception("服务端拒绝连接：" + reason);
                }
                byte[] types = new byte[count];
                ReadExact(types, 0, count);
                bool hasVnc = false;
                for (int i = 0; i < types.Length; i++) if (types[i] == 2) hasVnc = true;
                if (!hasVnc)
                {
                    string list = "";
                    for (int i = 0; i < types.Length; i++)
                        list += (i > 0 ? "," : "") + types[i];
                    throw new Exception(
                        "服务端未提供 VNC 密码认证（支持的类型：" + list + "）。\r\n" +
                        "若对方是 RealVNC Server：请在其设置里把认证改为 VNC Password，" +
                        "并允许未加密连接后再试。");
                }

                WriteDirect(new byte[] { 2 });
                byte[] challenge = new byte[16];
                ReadExact(challenge, 0, 16);
                WriteDirect(VncAuth.Response(password, challenge));
                uint result = ReadU32();
                if (result != 0) throw new Exception("密码错误");

                WriteDirect(new byte[] { 1 }); // shared
                Width = ReadU16();
                Height = ReadU16();
                byte[] pf = new byte[16];
                ReadExact(pf, 0, 16);
                int nameLen = (int)ReadU32();
                DesktopName = ReadString(nameLen);

                ValidateDesktopSize(Width, Height);
                ViewX = 0;
                ViewY = 0;
                ViewW = Width;
                ViewH = Height;
                if (pendingViewW > 0 && pendingViewH > 0)
                {
                    // 接收端在 Connect 前就知道要请求的区域（副屏），
                    // 这样首个 FramebufferUpdateRequest 不会先拉整屏。
                    int px = Math.Max(0, Math.Min(pendingViewX, Width - 1));
                    int py = Math.Max(0, Math.Min(pendingViewY, Height - 1));
                    int pw = Math.Min(pendingViewW, Width - px);
                    int ph = Math.Min(pendingViewH, Height - py);
                    if (pw > 0 && ph > 0)
                    {
                        ViewX = px;
                        ViewY = py;
                        ViewW = pw;
                        ViewH = ph;
                    }
                    pendingViewW = 0;
                    pendingViewH = 0;
                }
                Framebuffer = new Framebuffer(Width, Height);
                // 暂存区按需扩容：连上就分配整屏会让 4K 白白多占 32MB。
                rawScratch = new byte[0];
                Zlib = new ZlibDecoder();

                WriteDirect(BuildSetPixelFormat());
                WriteDirect(BuildSetEncodings());

                sendQueue = new BlockingCollection<byte[]>(512);
                writer = new Thread(WriterLoop);
                writer.IsBackground = true;
                // 先置 connected 再启动写线程：否则写线程可能抢在置位前检查
                // while(connected) 直接空退，之后所有发送都无声消失。
                connected = true;
                writer.Start();
                pointerThread = new Thread(PointerLoop);
                pointerThread.IsBackground = true;
                pointerThread.Start();
                lastReceive = DateTime.UtcNow.Ticks;
                Enqueue(BuildUpdateRequest(false));
                reader = new Thread(ReaderLoop);
                reader.IsBackground = true;
                reader.Start();
                watchdog = new Thread(WatchdogLoop);
                watchdog.IsBackground = true;
                watchdog.Start();

                Log.Write(string.Format("rfb connected {0}:{1} {2}x{3} {4}", Host, Port, Width, Height, DesktopName));
                RaiseStatus("已连接（TLS）");
            }
            catch (Exception)
            {
                Dispose();
                throw;
            }
        }

        void ReaderLoop()
        {
            try
            {
                while (connected)
                {
                    int type = ReadByte();
                    switch (type)
                    {
                        case 0: ReadFramebufferUpdate(); break;
                        case 1: ReadColorMap(); break;
                        case 2: break;
                        case 3: ReadServerCutText(); break;
                        default: throw new Exception("未知的 RFB 消息类型：" + type);
                    }
                }
            }
            catch (Exception e)
            {
#if DEBUG
                Log.Write("rfb fail detail: " + e);
#endif
                try { if (Framebuffer != null) Framebuffer.AbortFrame(); } catch (Exception) { }
                Fail("连接已断开：" + e.Message);
            }
        }

        void WatchdogLoop()
        {
            while (connected)
            {
                Thread.Sleep(10000);
                if (!connected) return;
                if (paused) continue;
                // 心跳 10s 一次，两次都收不到就判死：20s 出结果，比原来的 30s 更快进重连。
                // 但首帧例外：4K + 无损时服务端可能要编码几十秒才开始发数据，
                // 20 秒就判死会造成"刚连上就断、重连好几次"（2026-12-07 实测 11:11）。
                long idle = DateTime.UtcNow.Ticks - Interlocked.Read(ref lastReceive);
                double limitSec = firstFrameDecoded ? 20.0 : 60.0;
                if (idle > TimeSpan.FromSeconds(limitSec).Ticks)
                {
                    Fail(string.Format("连接超时（{0:F0} 秒无数据）", limitSec));
                    return;
                }
                // 有画面流动时不需要心跳；静止 8 秒以上才发，避免和帧请求被服务端合并。
                if (idle > TimeSpan.FromSeconds(8).Ticks)
                    Enqueue(BuildHeartbeatRequest());
            }
        }

        byte[] BuildHeartbeatRequest()
        {
            byte[] b = new byte[10];
            b[0] = 3;
            b[1] = 0;
            PutU16(b, 6, 1);
            PutU16(b, 8, 1);
            return b;
        }

        void WriterLoop()
        {
            try
            {
                while (connected)
                {
                    // 先清空不可丢的队列（按键/指针/剪贴板），再发可丢的（更新请求/心跳）。
                    // 空转时等信号而不是固定 20ms 轮询，键鼠入队即可发送。
                    byte[] buf;
                    bool wrote = false;
                    while (urgentQueue.TryDequeue(out buf))
                    {
                        stream.Write(buf, 0, buf.Length);
                        stream.Flush();
                        wrote = true;
                    }
                    if (sendQueue.TryTake(out buf, 0))
                    {
                        stream.Write(buf, 0, buf.Length);
                        stream.Flush();
                        wrote = true;
                    }
                    if (!wrote) dataReady.WaitOne(20);   // 20ms 只是兜底
                }
            }
            catch (Exception e)
            {
                Fail("发送失败：" + e.Message);
            }
        }

        void Fail(string message)
        {
            if (Interlocked.Exchange(ref failFlag, 1) != 0) return;
            connected = false;
            Log.Write("rfb fail: " + message);
            try { if (stream != null) stream.Close(); } catch (Exception) { }
            Action<string> h = Disconnected;
            if (h != null) h(message);
        }

        void ReadFramebufferUpdate()
        {
            bool wasRefresh = refreshPending;
            bool pipelined = false;
            if (PipelineEnabled && connected && !paused && !refreshPending)
            {
                // TightVNC 服务端会把多个请求合并成一帧（extractReqRegions 一次清空），
                // 所以不能用“一请求一帧”的计数判断；每次收到帧头只补发一个，
                // 保证在途请求恒为 1，零漂移、零死锁。
                Enqueue(BuildUpdateRequest(true));
                pipelined = true;
            }
            decodeWatch.Restart();
            ReadByte(); // padding
            int rects = ReadU16();
            bool sizeChanged = false;
            long pixelArea = 0;
            long pixelsAfterResize = 0;
            Framebuffer.BeginFrame();

            for (int i = 0; i < rects; i++)
            {
                int x = ReadU16();
                int y = ReadU16();
                int w = ReadU16();
                int h = ReadU16();
                int encoding = ReadS32();
                if (encoding >= 0 && w > 0 && h > 0)
                {
                    pixelArea += (long)w * h;
                    if (sizeChanged) pixelsAfterResize += (long)w * h;
                }

                switch (encoding)
                {
                    case 0:
                        {
                            RawRects++;
                            CheckRect(x, y, w, h);
                            int need = w * h * 4;
                            if (rawScratch.Length < need) rawScratch = new byte[need];
                            ReadExact(rawScratch, 0, need);
                            Framebuffer.WriteRaw(x, y, w, h, rawScratch);
                            break;
                        }
                    case 1:
                        {
                            CopyRects++;
                            int sx = ReadU16();
                            int sy = ReadU16();
                            CheckRect(x, y, w, h);
                            CheckRect(sx, sy, w, h);
                            Framebuffer.CopyRect(x, y, w, h, sx, sy);
                            break;
                        }
                    case 5:
                        CheckRect(x, y, w, h);
                        HextileRects++;
                        Hextile.Decode(this, Framebuffer, x, y, w, h);
                        break;
                    case 7:
                        // 目前不通告 Tight（SetEncodings 里没有 7），走不到这里；
                        // 解码器已就绪，等自检与真机确认后再打开通告。
                        CheckRect(x, y, w, h);
                        TightRects++;
                        Tight.Decode(this, Framebuffer, x, y, w, h);
                        break;
                    case 16:
                        CheckRect(x, y, w, h);
                        ZrleRects++;
                        Zrle.Decode(this, Framebuffer, x, y, w, h);
                        break;
                    case -223:
                        ValidateDesktopSize(w, h);
                        // 锁屏/安全桌面切换时，引擎 DXGI 失效会发一个“尺寸没变”的 -223。
                        // 宽高没变就不能触发 ViewerWindow 的输入阻断；只请求一次全量刷新。
                        if (w != Width || h != Height)
                        {
                            bool wasFull = ViewW <= 0 ||
                                (ViewX == 0 && ViewY == 0 && ViewW == Width && ViewH == Height);
                            Framebuffer.Resize(w, h);
                            Width = w;
                            Height = h;
                            if (wasFull)
                            {
                                ViewX = 0;
                                ViewY = 0;
                                ViewW = w;
                                ViewH = h;
                            }
                            else
                            {
                                // 副屏只读区域按新桌面夹紧；虚拟屏被关掉时也不会请求到桌面外。
                                if (ViewW > w) ViewW = w;
                                if (ViewH > h) ViewH = h;
                                if (ViewX + ViewW > w) ViewX = Math.Max(0, w - ViewW);
                                if (ViewY + ViewH > h) ViewY = Math.Max(0, h - ViewH);
                            }
                            Interlocked.Increment(ref sizeSeq);
                            sizePixelsPending = true;
                            sizeChanged = true;
                        }
                        else if (!refreshPending)
                        {
                            RequestFullRefresh();
                        }
                        break;
                    case -239:
                        {
                            if (w > 1024 || h > 1024)
                                throw new Exception("服务端发送了过大的光标");
                            if (w <= 0 || h <= 0)
                            {
                                Cursor = null;
                                Action none = CursorChanged;
                                if (none != null) none();
                                break;
                            }
                            byte[] pixels = new byte[w * h * 4];
                            ReadExact(pixels, 0, pixels.Length);
                            int maskStride = (w + 7) / 8;
                            byte[] mask = new byte[maskStride * h];
                            ReadExact(mask, 0, mask.Length);
                            byte[] bgra = new byte[w * h * 4];
                            int maskOpaque = 0;
                            for (int row = 0; row < h; row++)
                            {
                                for (int col = 0; col < w; col++)
                                {
                                    int off = (row * w + col) * 4;
                                    int mo = row * maskStride + (col / 8);
                                    bool opaque = (mask[mo] & (1 << (7 - (col % 8)))) != 0;
                                    bgra[off] = pixels[off];
                                    bgra[off + 1] = pixels[off + 1];
                                    bgra[off + 2] = pixels[off + 2];
                                    bgra[off + 3] = (byte)(opaque ? 255 : 0);
                                    if (opaque) maskOpaque++;
                                }
                            }
                            // TightVNC 的 XOR/color 光标可能出现整张 mask=0、但 RGB 仍有形状
                            // （I 字光标、部分主题光标）；全部按透明处理会让光标彻底隐身。
                            // 仅当整张 cursor 没有任何 mask 位时才用 RGB 兜底，避免普通光标出黑框。
                            if (maskOpaque == 0)
                            {
                                int colorPixels = 0;
                                for (int pi = 0; pi < w * h; pi++)
                                {
                                    int off = pi * 4;
                                    if ((bgra[off] | bgra[off + 1] | bgra[off + 2]) != 0)
                                    {
                                        bgra[off + 3] = 255;
                                        colorPixels++;
                                    }
                                }
                                if (colorPixels == 0)
                                {
                                    // 没有任何可画像素：回退本地系统光标，绝不隐身。
                                    Cursor = null;
                                    Action none = CursorChanged;
                                    if (none != null) none();
                                    Log.Write("cursor all-transparent, fallback local");
                                    break;
                                }
                                Log.Write("cursor mask=0, synthesized from rgb=" + colorPixels);
                            }
                            Cursor = new CursorInfo();
                            Cursor.Width = w;
                            Cursor.Height = h;
                            Cursor.HotspotX = x;
                            Cursor.HotspotY = y;
                            Cursor.Bgra = bgra;
                            Log.Write("cursor " + w + "x" + h + " hotspot=" + x + "," + y);
                            Action hnd = CursorChanged;
                            if (hnd != null) hnd();
                            break;
                        }
                    case -232:
                        // TightVNC PointerPos：x/y 是整块桌面坐标，w/h 固定为 0。
                        {
                            bool firstPos = !RemotePointerValid;
                            RemotePointerX = x;
                            RemotePointerY = y;
                            RemotePointerValid = true;
                            if (firstPos) Log.Write("pointer pos " + x + "," + y);
                            Action<int, int> pp = PointerPosChanged;
                            if (pp != null) pp(x, y);
                        }
                        break;
                    case -224:
                        i = rects;
                        break;
                    default:
                        throw new Exception("不支持的编码：" + encoding);
                }
            }
            Framebuffer.EndFrame();
            // 同一帧里如果已经带着新尺寸的真实像素，就不必再等下一帧。
            if (pixelsAfterResize > 0) sizePixelsPending = false;
            ConsiderAutoQuality(pixelArea, rects, wasRefresh);

            if (sizeChanged)
            {
                Action<int, int> h = DesktopSizeChanged;
                if (h != null) h(Width, Height);
            }

            // 全量刷新是否"真的看到像素"：至少覆盖 10% 请求区域面积才认，
            // 避免把光标更新 / 1×1 心跳当成刷新完成。副屏只读时按裁剪区域算，
            // 否则很小的虚拟屏永远达不到整屏的 10%。
            int viewW = ViewW > 0 ? ViewW : Width;
            int viewH = ViewH > 0 ? ViewH : Height;
            if (refreshPending && pixelArea >= (long)viewW * viewH / 10)
            {
                refreshPending = false;
                Action r = RefreshCompleted;
                if (r != null) r();
            }

            decodeWatch.Stop();
            LastDecodeMs = decodeWatch.Elapsed.TotalMilliseconds;
            LastFrameTimestamp = Stopwatch.GetTimestamp();

            long sentTicks = requestSentTicks;
            if (sentTicks > 0)
            {
                int ms = (int)((Stopwatch.GetTimestamp() - sentTicks) * 1000 / Stopwatch.Frequency);
                if (ms >= 0 && ms < 60000)
                {
                    Interlocked.Add(ref latSumMs, ms);
                    Interlocked.Increment(ref latCount);
                    int old;
                    do
                    {
                        old = latMaxMs;
                        if (ms <= old) break;
                    } while (Interlocked.CompareExchange(ref latMaxMs, ms, old) != old);
                }
            }

            // 只要收到过一帧（含光标/心跳引起的空更新也算"链路活着"），
            // 看门狗就回到严格的 20 秒。
            firstFrameDecoded = true;

            Action f = FrameUpdated;
            if (f != null) f();

            // 非流水线模式照旧在帧尾补请求；流水线模式已在帧头发过，不能重发。
            if (!pipelined && connected && !paused)
                Enqueue(BuildUpdateRequest(true));
        }

        /// <summary>
        /// 桌面尺寸/内存预算：单边 ≤ 8192（8K 宽 7680 可过）、总像素 ≤ 1700 万
        /// （双 4K 并排 7680×2160 ≈ 1660 万），三份缓冲合计约 200MB。
        /// 超出时给明确提示，而不是让进程 OOM。
        /// </summary>
        const int MaxDesktopSide = 8192;
        const long MaxDesktopPixels = 17L * 1000 * 1000;

        static void ValidateDesktopSize(int w, int h)
        {
            if (w <= 0 || h <= 0)
                throw new Exception("服务端发送了无效的桌面尺寸：" + w + "x" + h);
            if (w > MaxDesktopSide || h > MaxDesktopSide || (long)w * h > MaxDesktopPixels)
                throw new Exception(string.Format(
                    "远端桌面过大（{0}x{1}），超出支持范围（单边 ≤ {2}，总像素 ≤ {3} 万）",
                    w, h, MaxDesktopSide, MaxDesktopPixels / 10000));
        }

        void CheckRect(int x, int y, int w, int h)
        {
            if (w <= 0 || h <= 0 || x < 0 || y < 0 || x + w > Width || y + h > Height)
                throw new Exception("服务端发送了越界或无效的矩形");
        }

        void ReadColorMap()
        {
            ReadByte();
            ReadU16();
            int count = ReadU16();
            byte[] tmp = new byte[count * 6];
            ReadExact(tmp, 0, tmp.Length);
        }

        void ReadServerCutText()
        {
            ReadByte();
            ReadByte();
            ReadByte();
            int len = (int)ReadU32();
            if (len <= 0) return;
            if (len > 16 * 1024 * 1024) throw new Exception("剪贴板内容超出限制");
            byte[] data = new byte[len];
            ReadExact(data, 0, len);
            string text = Encoding.GetEncoding(28591).GetString(data);
            Action<string> h = ClipboardReceived;
            if (h != null) h(text);
        }

        /// <summary>合并鼠标移动：只保留最新位置，由独立线程按约 125Hz 发送。</summary>
        public void SendPointer(byte mask, int x, int y)
        {
            lock (pointerLock)
            {
                pointerMask = mask;
                pointerX = x;
                pointerY = y;
                pointerDirty = true;
            }
            pointerEvent.Set();
        }

        /// <summary>按键/滚轮用：立即发送，避免合并掉按下与抬起状态。</summary>
        public void SendPointerImmediate(byte mask, int x, int y)
        {
            lock (pointerLock)
            {
                pointerMask = mask;
                pointerX = x;
                pointerY = y;
                pointerDirty = true;
            }
            // 走可靠队列：按钮/滚轮是状态变化，不能被丢弃，也不能被键盘事件超车
            // （否则慢链路下会出现"点了输入框，前几个字符没进去"）。
            FlushPointer();
        }

        void PointerLoop()
        {
            while (connected)
            {
                pointerEvent.WaitOne(100);
                if (!connected) return;
                FlushPointer();
                Thread.Sleep(8);
            }
        }

        void FlushPointer()
        {
            // 快照与入队必须在同一把锁里：否则 PointerLoop 可能先取到旧快照、
            // 后被 UI 线程的"松手"插入，导致旧移动帧在抬起之后才入队。
            lock (pointerLock)
            {
                if (!pointerDirty) return;
                pointerDirty = false;
                byte mask = pointerMask;
                int x = pointerX;
                int y = pointerY;
                byte[] b = new byte[6];
                b[0] = 5;
                b[1] = mask;
                PutU16(b, 2, (ushort)x);
                PutU16(b, 4, (ushort)y);
                // 指针（含移动）必须和按键同走可靠 FIFO：
                // 一旦把移动留在可丢队列，拖拽松手时"抬起"会越过积压的旧移动帧，
                // 远端就会先收到抬起、再收到带按下位的旧移动 → 按钮在旧坐标重新按下。
                // 移动本身仍是"只留最新一帧"（pointerDirty 合并 + 8ms 节流），不会淹没队列。
                EnqueueUrgent(b);
            }
        }

        /// <summary>最小化时暂停请求与超时检测，恢复后立即请求增量更新。</summary>
        public void SetPaused(bool value)
        {
            if (paused == value) return;
            paused = value;
            if (!value)
            {
                Interlocked.Exchange(ref lastReceive, DateTime.UtcNow.Ticks);
                Enqueue(BuildUpdateRequest(true));
            }
        }

        public void SendKey(bool down, uint keysym)
        {
            byte[] b = new byte[8];
            b[0] = 4;
            b[1] = (byte)(down ? 1 : 0);
            PutU32(b, 4, keysym);
            EnqueueUrgent(b);
        }

        public void SendCutText(string text)
        {
            if (text == null) return;
            foreach (char ch in text)
            {
                if (ch > 0xFF)
                {
                    RaiseStatus("剪贴板包含中文/非拉丁字符，标准 VNC 通道不支持");
                    return;
                }
            }
            byte[] data = Encoding.GetEncoding(28591).GetBytes(text);
            byte[] b = new byte[8 + data.Length];
            b[0] = 6;
            PutU32(b, 4, (uint)data.Length);
            Buffer.BlockCopy(data, 0, b, 8, data.Length);
            EnqueueUrgent(b);
        }

        /// <summary>可丢失的消息（更新请求、心跳）：满了丢最旧，下一帧/下次心跳会补上。</summary>
        void Enqueue(byte[] buf)
        {
            if (!connected || sendQueue == null) return;
            if (buf != null && buf.Length >= 1 && buf[0] == 3)
                requestSentTicks = Stopwatch.GetTimestamp();
            try
            {
                if (sendQueue.TryAdd(buf)) { dataReady.Set(); return; }
                byte[] dropped;
                sendQueue.TryTake(out dropped);
                if (sendQueue.TryAdd(buf)) dataReady.Set();
            }
            catch (Exception) { }
        }

        /// <summary>不可丢失的消息（按键、指针含移动、剪贴板）：独立队列，保序且不受背压丢弃影响。</summary>
        void EnqueueUrgent(byte[] buf)
        {
            if (!connected) return;
            try
            {
                // 写线程已失效时兜底，避免无界增长。
                while (urgentQueue.Count > 4096)
                {
                    byte[] dropped;
                    if (!urgentQueue.TryDequeue(out dropped)) break;
                }
                urgentQueue.Enqueue(buf);
                dataReady.Set();
            }
            catch (Exception) { }
        }

        void RaiseStatus(string text)
        {
            Action<string> h = Status;
            if (h != null) h(text);
        }

        void WriteDirect(byte[] buf)
        {
            stream.Write(buf, 0, buf.Length);
            stream.Flush();
        }

        byte[] BuildSetPixelFormat()
        {
            byte[] b = new byte[20];
            b[0] = 0;
            b[4] = 32;
            b[5] = 24;
            b[6] = 0;
            b[7] = 1;
            PutU16(b, 8, 255);
            PutU16(b, 10, 255);
            PutU16(b, 12, 255);
            b[14] = 16;
            b[15] = 8;
            b[16] = 0;
            return b;
        }

        /// <summary>实时切换画质：-1 无损，0..9 有损 JPEG；已连接则立即下发 SetEncodings。</summary>
        public void SetQualityLevel(int level)
        {
            qualityOverride = level;
            lock (autoLk)
            {
                autoSmoothActive = AutoQuality && level >= 0;
                autoLastHeavyUtc = DateTime.UtcNow;
            }
            if (connected) Enqueue(BuildSetEncodings());
        }

        /// <summary>UI 定时器调用：流畅档停手 1 秒后回无损并整屏补清。</summary>
        public void PollAutoQuality()
        {
            if (!AutoQuality) return;
            bool restore = false;
            lock (autoLk)
            {
                if (!autoSmoothActive) return;
                if (DateTime.UtcNow - autoLastHeavyUtc < TimeSpan.FromSeconds(1)) return;
                autoSmoothActive = false;
                restore = true;
            }
            if (!restore) return;
            SetQualityLevel(-1);
            RequestFullRefresh();
            Log.Write("auto quality lossless + refresh");
        }

        /// <summary>大面积变化/多矩形（拖窗、滚动）时切到 JPEG；小光标/打字不触发。</summary>
        void ConsiderAutoQuality(long pixelArea, int rects, bool wasRefresh)
        {
            if (!AutoQuality || wasRefresh) return;
            int viewW = ViewW > 0 ? ViewW : Width;
            int viewH = ViewH > 0 ? ViewH : Height;
            bool heavy = (viewW > 0 && viewH > 0 &&
                pixelArea >= (long)viewW * viewH / 5) || rects >= 12;
            if (!heavy) return;
            bool switchSmooth = false;
            lock (autoLk)
            {
                autoLastHeavyUtc = DateTime.UtcNow;
                if (!autoSmoothActive)
                {
                    autoSmoothActive = true;
                    switchSmooth = true;
                }
            }
            if (switchSmooth)
            {
                SetQualityLevel(7);
                Log.Write("auto quality smooth (jpeg7)");
            }
        }

        byte[] BuildSetEncodings()
        {
            // -307(ExtendedDesktopSize) 以前通告了却没实现（case 里按 DesktopName 解析），
            // 对接 TigerVNC/RealVNC 时会在改分辨率时把屏幕数当字符串长度 → 直接断线。
            // 内置引擎只发 -223，这里就不再通告 -307；要支持多屏时再按规范实现。
            //
            // Tight(7)：默认使用无损 Tight + 低压缩级别，办公内容比 ZRLE 更快；
            //   如遇花屏，viewer.ini 写 tight=0 可退回 ZRLE。
            //   quality=high|medium|low 会强制启用 Tight 并附带 -32..-23 的质量级别。
            // 按主机记忆：总部无损、产线可能记住中画质，换机器不用每次手动切。
            // 键格式必须与 ViewerWindow 写入时一致（host:port）。
            int quality = qualityOverride != int.MinValue
                ? qualityOverride
                : ViewerSettings.JpegQualityLevelFor(Host + ":" + Port);   // -1 = 无损
            bool tight = ViewerSettings.TightEnabled || quality >= 0;
            int level = ViewerSettings.CompressLevel;                            // 0..9，默认 1
            if (tight)
                Log.Write("setencodings: tight enabled quality=" +
                    (quality < 0 ? "lossless" : quality.ToString()) + " level=" + level);

            List<int> enc = new List<int>();
            if (tight)
            {
                enc.Add(7);                                  // Tight
                // TightVNC COMPRESS_LEVEL_0(-256)..9(-247)：局域网用 1 级，编码快很多。
                enc.Add(-256 + Math.Max(0, Math.Min(9, level)));
            }
            if (quality >= 0) enc.Add(-32 + quality);        // PseudoEncDefs::QUALITY_LEVEL_0
            enc.Add(16);                                     // ZRLE
            enc.Add(5);                                      // Hextile
            // 不通告 CopyRect：TightVNC 2.8.88 的 sendCopyRect 对多个目标矩形
            // 复用了同一个源点（UpdateSender.cpp FIXME），拖窗会留下残影。
            // 服务端在 copyRectEnabled=false 时会把移动区域并回普通脏区。
            enc.Add(0);                                      // Raw
            enc.Add(-223); enc.Add(-239); enc.Add(-224);     // DesktopSize / Cursor / LastRect
            enc.Add(-232);                                    // PointerPos（副屏只读显示主机鼠标）

            byte[] b = new byte[4 + enc.Count * 4];
            b[0] = 2;
            PutU16(b, 2, (ushort)enc.Count);
            for (int i = 0; i < enc.Count; i++) PutS32(b, 4 + i * 4, enc[i]);
            return b;
        }

        internal byte[] ZrleCompressed(int need)
        {
            if (zrleCompressed.Length < need) zrleCompressed = new byte[need];
            return zrleCompressed;
        }

        /// <summary>
        /// 在 Connect 之前预设只请求区域；服务端 ServerInit 到达后按真实桌面夹紧，
        /// 第一个更新请求就只拉这块区域（副屏接收端用，避免先拉整屏）。
        /// </summary>
        public void SetConnectViewRect(int x, int y, int w, int h)
        {
            if (connected) { SetViewRect(x, y, w, h); return; }
            pendingViewX = x;
            pendingViewY = y;
            pendingViewW = w;
            pendingViewH = h;
        }

        /// <summary>
        /// 只请求桌面上的一个矩形（副屏只读）。传 0/0/0/0 恢复整屏。
        /// 后续 FramebufferUpdateRequest 都按这个区域发，服务端只编码该区域。
        /// </summary>
        public void SetViewRect(int x, int y, int w, int h)
        {
            if (Width <= 0 || Height <= 0) return;
            if (w <= 0 || h <= 0)
            {
                x = 0;
                y = 0;
                w = Width;
                h = Height;
            }
            if (x < 0) x = 0;
            if (y < 0) y = 0;
            if (x >= Width) x = Width - 1;
            if (y >= Height) y = Height - 1;
            if (w > Width - x) w = Width - x;
            if (h > Height - y) h = Height - y;
            if (w <= 0 || h <= 0) return;

            ViewX = x;
            ViewY = y;
            ViewW = w;
            ViewH = h;
            Log.Write(string.Format("view rect {0},{1} {2}x{3}", x, y, w, h));
            // 切换区域后本地旧像素/服务端旧请求都不再对应，主动要一次该区域的全量。
            if (connected) RequestFullRefresh();
        }

        /// <summary>恢复整屏请求（退出副屏只读）。</summary>
        public void ResetViewRect()
        {
            SetViewRect(0, 0, Width, Height);
        }

        /// <summary>
        /// 请求一次整屏非增量更新（incremental=0）：服务端会重发请求区域，
        /// 用来纠正本地残留。不清空本地帧缓冲，避免闪黑。
        /// </summary>
        public void RequestFullRefresh()
        {
            if (!connected) return;
            refreshPending = true;
            Enqueue(BuildUpdateRequest(false));
        }

        byte[] BuildUpdateRequest(bool incremental)
        {
            int x = ViewW > 0 ? ViewX : 0;
            int y = ViewH > 0 ? ViewY : 0;
            int w = ViewW > 0 ? ViewW : Width;
            int h = ViewH > 0 ? ViewH : Height;
            if (x + w > Width) w = Math.Max(1, Width - x);
            if (y + h > Height) h = Math.Max(1, Height - y);
            byte[] b = new byte[10];
            b[0] = 3;
            b[1] = (byte)(incremental ? 1 : 0);
            PutU16(b, 2, (ushort)x);
            PutU16(b, 4, (ushort)y);
            PutU16(b, 6, (ushort)w);
            PutU16(b, 8, (ushort)h);
            return b;
        }

        public byte ReadByte()
        {
            // 自带 64KB 读缓冲：协议头/调色板/索引大量走 ReadByte，
            // 每次都直接调 SslStream.Read(1) 会让 4K 场景多出几百万次方法调用。
            if (netPos >= netLen)
            {
                netLen = stream.Read(netBuf, 0, netBuf.Length);
                netPos = 0;
                if (netLen <= 0) throw new IOException("连接已关闭");
                Interlocked.Exchange(ref lastReceive, DateTime.UtcNow.Ticks);
                Interlocked.Add(ref bytesReceived, netLen);
            }
            return netBuf[netPos++];
        }

        public void ReadExact(byte[] buf, int off, int len)
        {
            // 先消费缓冲区里剩下的字节，再大块直读（像素数据仍走批量 Read）。
            if (netLen > netPos)
            {
                int take = Math.Min(netLen - netPos, len);
                Buffer.BlockCopy(netBuf, netPos, buf, off, take);
                netPos += take;
                off += take;
                len -= take;
            }
            while (len > 0)
            {
                int n = stream.Read(buf, off, len);
                if (n <= 0) throw new IOException("连接已关闭");
                Interlocked.Exchange(ref lastReceive, DateTime.UtcNow.Ticks);
                Interlocked.Add(ref bytesReceived, n);
                off += n;
                len -= n;
            }
        }

        public ushort ReadU16()
        {
            int a = ReadByte();
            int b = ReadByte();
            return (ushort)((a << 8) | b);
        }

        public uint ReadU32()
        {
            uint a = ReadByte();
            uint b = ReadByte();
            uint c = ReadByte();
            uint d = ReadByte();
            return (a << 24) | (b << 16) | (c << 8) | d;
        }

        public int ReadS32()
        {
            return (int)ReadU32();
        }

        public uint ReadPixel()
        {
            uint b0 = ReadByte();
            uint b1 = ReadByte();
            uint b2 = ReadByte();
            uint b3 = ReadByte();
            return b0 | (b1 << 8) | (b2 << 16) | (b3 << 24);
        }

        string ReadString(int len)
        {
            if (len <= 0) return "";
            if (len > 1024 * 1024) throw new Exception("服务端字段长度超出限制");
            byte[] b = new byte[len];
            ReadExact(b, 0, len);
            return Encoding.UTF8.GetString(b);
        }

        /// <summary>解析 "RFB 003.008" 的主/次版本；格式不对返回 false。</summary>
        static bool TryParseRfbVersion(string text, out int major, out int minor)
        {
            major = 0;
            minor = 0;
            if (string.IsNullOrEmpty(text) || !text.StartsWith("RFB ", StringComparison.Ordinal)) return false;
            string num = text.Substring(4).Trim();
            int dot = num.IndexOf('.');
            if (dot <= 0) return false;
            if (!int.TryParse(num.Substring(0, dot).Trim(), out major)) return false;
            if (!int.TryParse(num.Substring(dot + 1).Trim(), out minor)) return false;
            return major > 0;
        }

        static void PutU16(byte[] b, int off, ushort v)
        {
            b[off] = (byte)(v >> 8);
            b[off + 1] = (byte)(v & 0xFF);
        }

        static void PutU32(byte[] b, int off, uint v)
        {
            b[off] = (byte)(v >> 24);
            b[off + 1] = (byte)(v >> 16);
            b[off + 2] = (byte)(v >> 8);
            b[off + 3] = (byte)v;
        }

        static void PutS32(byte[] b, int off, int v)
        {
            PutU32(b, off, (uint)v);
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref failFlag, 1);
            connected = false;
            try { if (sendQueue != null) sendQueue.CompleteAdding(); } catch (Exception) { }
            try { dataReady.Set(); } catch (Exception) { }   // 唤醒可能还在 WaitOne 的写线程
            try { if (stream != null) stream.Close(); } catch (Exception) { }
            try { if (plainTcp != null) plainTcp.Close(); } catch (Exception) { }
            try { if (tls != null) tls.Dispose(); } catch (Exception) { }
            try { if (reader != null) reader.Join(1500); } catch (Exception) { }
            try { if (writer != null) writer.Join(500); } catch (Exception) { }
            try { pointerEvent.Set(); } catch (Exception) { }
            try { if (pointerThread != null) pointerThread.Join(500); } catch (Exception) { }
            try { pointerEvent.Dispose(); } catch (Exception) { }
            try { dataReady.Dispose(); } catch (Exception) { }
            try { if (Zlib != null) Zlib.Dispose(); } catch (Exception) { }
            try { Tight.Dispose(); } catch (Exception) { }
            Zlib = null;
        }
    }
}
