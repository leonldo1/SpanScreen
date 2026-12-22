using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace NewLanVncViewer
{
    /// <summary>
    /// A 端到 B 端的扩展屏控制/传输通道（TLS SNI nlv2-display.local）。
    /// 先查询 B 的授权和物理分辨率，再发 START；之后原始 RFB 由 RfbRegionRelay 中继。
    /// </summary>
    internal sealed class DisplayLink : IDisposable
    {
        TlsConnection conn;
        RfbRegionRelay relay;
        public event Action Disconnected;
        public int PeerWidth { get; private set; }
        public int PeerHeight { get; private set; }
        public int PeerDpi { get; private set; }
        public bool PeerVideo { get; private set; }
        public bool PeerH264 { get; private set; }
        public bool PeerCursor { get; private set; }
        public bool PeerStillChunk { get; private set; }
        int videoSeq;
        readonly object sendLock = new object();
        SemaphoreSlim ackSlots;
        Thread ackThread;
        volatile bool ackRun;
        volatile bool ackDisabled;
        int ackTimeouts;
        volatile bool ackDead;
        volatile bool closing;
        DateTime ackGraceUntil;
        public int RegionX { get; private set; }
        public int RegionY { get; private set; }
        public int RegionW { get; private set; }
        public int RegionH { get; private set; }
        public bool Connected { get { return conn != null && !ackDead; } }

        public bool Query(string host, int port, string password, out string error)
        {
            return QueryCore(host, port, password, false, out error);
        }

        /// <summary>先按 HELLO 2 查询；B 支持视频时 PeerVideo=true。</summary>
        public bool QueryVideo(string host, int port, string password, out string error)
        {
            return QueryCore(host, port, password, true, out error);
        }

        bool QueryCore(string host, int port, string password, bool video, out string error)
        {
            error = "";
            PeerVideo = false;
            PeerH264 = false;
            PeerCursor = false;
            PeerStillChunk = false;
            try
            {
                conn = TlsConnection.ConnectDisplay(host, port);
                try
                {
                    // 扩展屏只有 A→B 视频：收窄发送缓冲，避免解码慢时在 TCP 里囤 5–15 帧旧画面。
                    conn.Tcp.NoDelay = true;
                    conn.Tcp.SendBufferSize = 128 * 1024;
                }
                catch (Exception) { }
                Stream s = conn.Stream;
                s.ReadTimeout = 15000;
                s.WriteTimeout = 15000;
                // 与聊天/剪贴板通道相同：TLS 内先做 VNC challenge-response。
                byte[] challenge = new byte[16];
                ReadExact(s, challenge, 0, challenge.Length);
                byte[] response = VncAuth.Response(password, challenge);
                s.Write(response, 0, response.Length);
                s.Flush();
                int auth = s.ReadByte();
                if (auth != 0)
                {
                    error = "扩展屏通道认证失败（密码错误或对端未升级）";
                    Close();
                    return false;
                }
                WriteLine(s, video ? "HELLO 2" : "HELLO 1");
                string info = ReadLine(s);
                if (info == null) { error = "扩展屏通道无响应"; Close(); return false; }
                if (info.StartsWith("ERROR", StringComparison.Ordinal))
                {
                    error = "扩展屏通道失败：" + info;
                    Close();
                    return false;
                }
                if (!info.StartsWith("INFO ", StringComparison.Ordinal))
                {
                    error = "扩展屏通道协议不匹配";
                    Close();
                    return false;
                }
                int allow = 0;
                foreach (string part in info.Substring(5).Split(' '))
                {
                    int eq = part.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = part.Substring(0, eq);
                    string v = part.Substring(eq + 1);
                    int n;
                    if (k == "allow") int.TryParse(v, out allow);
                    else if (k == "w") { if (int.TryParse(v, out n)) PeerWidth = n; }
                    else if (k == "h") { if (int.TryParse(v, out n)) PeerHeight = n; }
                    else if (k == "dpi") { if (int.TryParse(v, out n)) PeerDpi = n; }
                    else if (k == "video")
                    {
                        if (v == "1" || v == "2") PeerVideo = true;
                        if (v == "2") PeerH264 = true;
                    }
                    else if (k == "cursor" && v == "1") PeerCursor = true;
                    else if (k == "stillchunk" && v == "1") PeerStillChunk = true;
                }
                if (allow != 1)
                {
                    error = "对方未允许作为扩展屏（请让对方勾选“允许作为扩展屏”）";
                    Close();
                    return false;
                }
                if (PeerWidth < 320 || PeerHeight < 200 || PeerWidth > 8192 || PeerHeight > 8192)
                {
                    error = "对方屏幕尺寸异常：" + PeerWidth + "x" + PeerHeight;
                    Close();
                    return false;
                }
                if (PeerDpi <= 0) PeerDpi = 100;
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                Close();
                return false;
            }
        }

        /// <summary>视频模式启动：codec=1 JPEG（5A），codec=2 H.264（5B）。</summary>
        public bool StartVideo(int w, int h, int codec, out string error)
        {
            error = "";
            if (conn == null) { error = "显示通道未连接"; return false; }
            try
            {
                WriteLine(conn.Stream, "START video=" + (codec == 2 ? 2 : 1) +
                    (codec == 2 ? " ack=1" : "") + " w=" + w + " h=" + h);
                string ready = ReadLine(conn.Stream);
                if (ready == null || !ready.StartsWith("READY", StringComparison.Ordinal))
                {
                    error = "视频模式启动失败：" + (ready ?? "无响应");
                    return false;
                }
                if (codec == 2 && ready.IndexOf("ack=1", StringComparison.Ordinal) >= 0)
                    StartAck();
                return true;
            }
            catch (Exception e) { error = e.Message; return false; }
        }

        /// <summary>H.264 背压：B 每显示一包回 1 字节，在途最多 2 帧。</summary>
        void StartAck()
        {
            ackSlots = new SemaphoreSlim(2, 2);
            ackGraceUntil = DateTime.UtcNow.AddSeconds(5);
            ackRun = true;
            try { conn.Stream.ReadTimeout = Timeout.Infinite; } catch (Exception) { }
            ackThread = new Thread(AckLoop);
            ackThread.IsBackground = true;
            ackThread.Start();
            Log.Write("display ack enabled max=2");
        }

        void AckLoop()
        {
            byte[] b = new byte[32];
            try
            {
                while (ackRun)
                {
                    int n = conn.Stream.Read(b, 0, b.Length);
                    if (n <= 0) { Log.Write("display ack loop eof"); break; }
                    // DN-13: 收到有效 ACK 立刻恢复背压，不再因单次 300ms 抖动永久废除背压
                    Interlocked.Exchange(ref ackTimeouts, 0);
                    ackDisabled = false;
                    if (ackSlots == null) continue;
                    for (int i = 0; i < n; i++)
                    {
                        try { ackSlots.Release(); }
                        catch (SemaphoreFullException) { }
                    }
                }
            }
            catch (Exception e) { Log.Write("display ack loop: " + e.GetType().Name + " " + e.Message); }
            finally
            {
                ackDead = true;
                // 回执通道是 H.264 显示通道的独立生命线：它先断了，视频循环会静默退出，
                // 但上层收不到 Lost，虚拟屏/暂停的普通画面就恢复不了（S9）。
                if (!closing)
                {
                    Action h = Disconnected;
                    if (h != null) { try { h(); } catch (Exception) { } }
                }
            }
        }

        /// <summary>发送一帧 JPEG（24 字节头 + 数据），仅由采集线程调用。</summary>
        public bool SendVideoFrame(byte[] jpeg, int len, int w, int h)
        {
            return SendVideoPacket(jpeg, len, w, h, 0);
        }

        /// <summary>
        /// 发送视频包。flags：bit0=关键帧，bit1=H.264，bit2=PNG 静止无损帧。
        /// 5.6.8：PNG 可由后台线程发送；sendLock 保证包头/数据不会与 H.264 交错。
        /// </summary>
        public bool SendVideoPacket(byte[] data, int len, int w, int h, int flags)
        {
            if (conn == null || data == null || len <= 0) return false;
            bool backpressure = ackSlots != null && !ackDisabled && (flags & 6) != 0;
            bool slotHeld = false;
            if (backpressure && DateTime.UtcNow >= ackGraceUntil)
            {
                // 先在锁外等 ACK 许可，避免视频背压时把 60fps 光标包一起堵住。
                if (ackSlots.Wait(300))
                {
                    slotHeld = true;
                    Interlocked.Exchange(ref ackTimeouts, 0);
                }
                else
                {
                    // DN-13: 单次 300ms 网络抖动仅跳过本次等待，连续多次超时才暂退背压（收到下个 ACK 即自动恢复）
                    int miss = Interlocked.Increment(ref ackTimeouts);
                    if (miss >= 6)
                    {
                        ackDisabled = true;
                        Log.Write("display ack consecutive timeouts=" + miss + ", temporary backoff until next ack");
                    }
                    backpressure = false;
                }
            }
            try
            {
                lock (sendLock)
                {
                    if (conn == null)
                    {
                        if (slotHeld) { try { ackSlots.Release(); } catch (Exception) { } }
                        return false;
                    }
                    byte[] hdr = new byte[24];
                    hdr[0] = (byte)'N'; hdr[1] = (byte)'L'; hdr[2] = (byte)'V'; hdr[3] = (byte)'V';
                    Buffer.BlockCopy(BitConverter.GetBytes(w), 0, hdr, 4, 4);
                    Buffer.BlockCopy(BitConverter.GetBytes(h), 0, hdr, 8, 4);
                    Buffer.BlockCopy(BitConverter.GetBytes(len), 0, hdr, 12, 4);
                    Buffer.BlockCopy(BitConverter.GetBytes(++videoSeq), 0, hdr, 16, 4);
                    Buffer.BlockCopy(BitConverter.GetBytes(flags), 0, hdr, 20, 4);
                    Stream s = conn.Stream;
                    s.Write(hdr, 0, hdr.Length);
                    s.Write(data, 0, len);
                    s.Flush();
                    return true;
                }
            }
            catch (Exception e)
            {
                if (!closing)
                    Log.Write("display send failed flags=" + flags + " len=" + len +
                        ": " + e.GetType().Name + " " + e.Message);
                // 只释放真正持有的许可；宽限期内没 Wait 成功时不能凭空 Release，
                // 否则会把 SemaphoreSlim(2,2) 的上限越抬越高。
                if (slotHeld)
                {
                    try { ackSlots.Release(); } catch (Exception) { }
                }
                return false;
            }
        }

        /// <summary>告诉 B 端开始接收 A 的虚拟屏区域；enginePassword 只用于本地回环引擎。</summary>
        public bool Start(int x, int y, int w, int h, string enginePassword, out string error)
        {
            error = "";
            if (conn == null) { error = "扩展屏通道未连接"; return false; }
            try
            {
                RegionX = x;
                RegionY = y;
                RegionW = w;
                RegionH = h;
                string line = string.Format(CultureInfo.InvariantCulture,
                    "START x={0} y={1} w={2} h={3} pw={4}", x, y, w, h, enginePassword);
                WriteLine(conn.Stream, line);
                string ready = ReadLine(conn.Stream);
                if (ready == null) { error = "对方接收端未响应"; Close(); return false; }
                if (ready.StartsWith("ERROR", StringComparison.Ordinal))
                {
                    error = "对方接收端失败：" + ready;
                    Close();
                    return false;
                }
                if (!ready.StartsWith("READY", StringComparison.Ordinal))
                {
                    error = "对方接收端协议不匹配";
                    Close();
                    return false;
                }
                conn.Stream.ReadTimeout = Timeout.Infinite;
                conn.Stream.WriteTimeout = Timeout.Infinite;
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                Close();
                return false;
            }
        }

        /// <summary>把本地引擎 TCP 流接到已 READY 的显示通道；中继会夹紧区域并丢弃输入。</summary>
        public void AttachEngine(Stream engine)
        {
            if (conn == null) throw new InvalidOperationException("扩展屏通道未连接");
            relay = new RfbRegionRelay(engine, conn.Stream, RegionX, RegionY, RegionW, RegionH,
                delegate { return VddController.GetVddRfbBounds(); });
            relay.Closed += delegate
            {
                Action h = Disconnected;
                if (h != null) { try { h(); } catch (Exception) { } }
            };
            relay.Start();
        }

        public void Close()
        {
            ackRun = false;
            closing = true;
            try { if (relay != null) relay.Dispose(); } catch (Exception) { }
            relay = null;
            // 正常情况与发送共用 sendLock：置空前不会再有新包进入。
            // 若 5MB 写被 B 卡住超过 500ms，则强制原子置空并 Dispose 旧流，
            // 既避免“写已释放流”，也避免 Stop 永久卡死。
            TlsConnection old = null;
            bool locked = false;
            try
            {
                locked = Monitor.TryEnter(sendLock, 500);
                if (locked)
                {
                    old = conn;
                    conn = null;
                }
            }
            finally
            {
                if (locked) Monitor.Exit(sendLock);
            }
            if (!locked) old = Interlocked.Exchange(ref conn, null);
            try { if (old != null) old.Dispose(); } catch (Exception) { }
            try { if (ackThread != null) ackThread.Join(300); } catch (Exception) { }
            ackThread = null;
        }

        public void Dispose() { Close(); }

        static void ReadExact(Stream s, byte[] buf, int off, int len)
        {
            while (len > 0)
            {
                int n = s.Read(buf, off, len);
                if (n <= 0) throw new IOException("连接提前关闭");
                off += n;
                len -= n;
            }
        }

        static string ReadLine(Stream s)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < 2048; i++)
            {
                int b = s.ReadByte();
                if (b < 0) return sb.Length > 0 ? sb.ToString() : null;
                if (b == '\n') return sb.ToString().TrimEnd('\r');
                sb.Append((char)b);
            }
            return null;
        }

        static void WriteLine(Stream s, string text)
        {
            byte[] b = Encoding.UTF8.GetBytes(text + "\n");
            s.Write(b, 0, b.Length);
            s.Flush();
        }
    }
}
