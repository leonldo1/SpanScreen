using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace NewLanVnc
{
    /// <summary>
    /// 受控端扩展屏通道：主机 A 先查询本机分辨率/授权，再发 START；
    /// 本机在用户会话内用独立 STA 线程启动全屏接收窗，把 TLS 流和本地 RFB 连接对接。
    /// 不启动子进程、不拼接命令行，避免参数注入。
    /// </summary>
    internal sealed class DisplayHub
    {
        readonly object lk = new object();
        Stream currentStream;
        TcpClient currentReceiver;
        TcpClient currentCandidate;
        TcpListener currentListener;
        DisplayReceiverHost currentHost;

        static int h264ProbeState; // 0=未探测 1=支持 -1=不支持

        /// <summary>
        /// DN-05: 宣告 video=2 前预检 x64 架构与 Media Foundation H.264 解码器可用性，
        /// 在 x86 / ARM64 / Windows N 上自动降级为纯托管 JPEG（video=1），绝不盲报导致断连。
        /// </summary>
        static bool CanDecodeH264()
        {
            int cur = Interlocked.CompareExchange(ref h264ProbeState, 0, 0);
            if (cur < 0) return false;
            if (cur > 0) return !NewLanVncViewer.NativeMediaLock.IsDecoderBusy;
            bool ok = false;
            try
            {
                string arch = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "";
                if (IntPtr.Size == 8 && !arch.Equals("ARM64", StringComparison.OrdinalIgnoreCase))
                {
                    string busy;
                    using (NewLanVncViewer.NativeMediaLock.Slot slot =
                        NewLanVncViewer.NativeMediaLock.TryAcquireDecoder("H264预检", out busy))
                    {
                        if (slot != null)
                        {
                            lock (NewLanVncViewer.NativeMediaLock.DecoderCallLock)
                            {
                                if (NativeDecoder.Ensure())
                                {
                                    int rc = DisplayVideoDecoder.Start(640, 480);
                                    if (rc == 0)
                                    {
                                        ok = true;
                                        DisplayVideoDecoder.Stop();
                                    }
                                }
                            }
                        }
                        else
                        {
                            // 解码器当前正被占用时，说明组件本身可用但忙碌；降级 JPEG 或保持不缓存失败。
                            return false;
                        }
                    }
                }
            }
            catch (Exception) { ok = false; }
            Interlocked.Exchange(ref h264ProbeState, ok ? 1 : -1);
            Log.Info("display h264 preflight=" + ok);
            return ok;
        }

        static int ReadLivePrimaryDpiPct()
        {
            // DN-12: 避免登录期静态 GetDpiForSystem()，切到 PerMonitorV2 实时读主屏有效 DPI
            IntPtr old = IntPtr.Zero;
            try { old = SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch (Exception) { }
            try
            {
                POINT pt; pt.X = 0; pt.Y = 0;
                IntPtr mon = MonitorFromPoint(pt, 1);
                uint dx, dy;
                if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0, out dx, out dy) == 0 && dx >= 96)
                    return (int)Math.Round(dx * 100.0 / 96.0);
            }
            catch (Exception) { }
            finally
            {
                if (old != IntPtr.Zero) { try { SetThreadDpiAwarenessContext(old); } catch (Exception) { } }
            }
            try { return (int)Math.Round(GetDpiForSystem() * 100.0 / 96.0); }
            catch (Exception) { return 100; }
        }

        public bool Busy
        {
            get { lock (lk) return currentStream != null; }
        }

        public void Handle(Stream ssl)
        {
            lock (lk)
            {
                if (currentStream != null) { WriteLine(ssl, "ERROR busy"); return; }
                currentStream = ssl;
            }
            TcpClient receiver = null;
            TcpListener listener = null;
            DisplayReceiverHost host = null;
            bool watchRun = true;
            try
            {
                ssl.ReadTimeout = 15000;
                ssl.WriteTimeout = 15000;
                string hello = ReadLine(ssl);
                bool videoHello = hello != null &&
                    hello.StartsWith("HELLO 2", StringComparison.Ordinal);
                if (hello == null || (!videoHello &&
                    !hello.StartsWith("HELLO 1", StringComparison.Ordinal)))
                {
                    WriteLine(ssl, "ERROR protocol");
                    return;
                }

                if (!DisplayConsent.Allow)
                {
                    WriteLine(ssl, "INFO allow=0 reason=not_allowed");
                    return;
                }
                Rectangle bounds = Screen.PrimaryScreen.Bounds;
                int dpiPct = ReadLivePrimaryDpiPct();
                string videoCap = "";
                if (videoHello) videoCap = CanDecodeH264() ? " video=2" : " video=1";
                WriteLine(ssl, string.Format(
                    "INFO allow=1 w={0} h={1} dpi={2}{3} cursor=1 stillchunk=1",
                    bounds.Width, bounds.Height, dpiPct, videoCap));
                // A 端可能要先安装驱动/排屏，可能超过 15 秒；查询后不能再用短读超时。
                ssl.ReadTimeout = Timeout.Infinite;

                string start = ReadLine(ssl);
                if (start == null || !start.StartsWith("START ", StringComparison.Ordinal))
                {
                    WriteLine(ssl, "ERROR protocol");
                    return;
                }
                int x = 0, y = 0, w = 0, h = 0;
                string pw = "";
                bool video = false;
                int codec = 1;
                bool videoAck = false;
                if (videoHello && start.IndexOf("video=2", StringComparison.Ordinal) >= 0)
                {
                    video = true;
                    codec = 2;
                    videoAck = start.IndexOf("ack=1", StringComparison.Ordinal) >= 0;
                    ParseVideoStart(start, out w, out h);
                    if (w <= 0 || h <= 0) { w = bounds.Width; h = bounds.Height; }
                }
                else if (videoHello && start.IndexOf("video=1", StringComparison.Ordinal) >= 0)
                {
                    video = true;
                    codec = 1;
                    ParseVideoStart(start, out w, out h);
                    if (w <= 0 || h <= 0) { w = bounds.Width; h = bounds.Height; }
                }
                else if (!ParseStart(start, out x, out y, out w, out h, out pw))
                {
                    WriteLine(ssl, "ERROR bad_start");
                    return;
                }
                if (!DisplayConsent.Allow)
                {
                    WriteLine(ssl, "ERROR not_allowed");
                    return;
                }
                if (w <= 0 || h <= 0 || w > 8192 || h > 8192)
                {
                    WriteLine(ssl, "ERROR bad_start");
                    return;
                }
                if (!video && (pw.Length == 0 || pw.Length > 64 ||
                    pw.IndexOf('\r') >= 0 || pw.IndexOf('\n') >= 0))
                {
                    WriteLine(ssl, "ERROR bad_start");
                    return;
                }

                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.ExclusiveAddressUse = true;
                listener.Start(4);
                // DN-13: 登记 currentListener，停服时可立即打断 BeginAcceptTcpClient 不卡等 20s
                lock (lk) currentListener = listener;
                int localPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                // P2-38: 无论视频模式还是非视频 RFB 回退，均生成每会话一次性 32 字节加密令牌，
                // 防止同机低权进程抢先连接本地回环中继阻断或劫持扩展屏。
                byte[] localToken = new byte[32];
                using (System.Security.Cryptography.RNGCryptoServiceProvider rng =
                    new System.Security.Cryptography.RNGCryptoServiceProvider())
                    rng.GetBytes(localToken);
                host = video
                    ? DisplayReceiverHost.StartVideo(localPort, w, h, codec, videoAck, localToken)
                    : DisplayReceiverHost.Start("127.0.0.1", localPort, pw, x, y, w, h, localToken);
                lock (lk) currentHost = host;

                WriteLine(ssl, video && videoAck ? "READY ack=1" : "READY");
                ssl.ReadTimeout = Timeout.Infinite;
                ssl.WriteTimeout = Timeout.Infinite;

                Thread watch = new Thread(delegate()
                {
                    try
                    {
                        while (watchRun)
                        {
                            if (!DisplayConsent.Allow ||
                                LogonChatLauncher.IsSecureDesktopSession(
                                    Process.GetCurrentProcess().SessionId))
                            {
                                try { ssl.Close(); } catch (Exception) { }
                                return;
                            }
                            Thread.Sleep(1000);
                        }
                    }
                    catch (Exception) { }
                });
                watch.IsBackground = true;
                watch.Start();

                Stopwatch acceptSw = Stopwatch.StartNew();
                while (receiver == null)
                {
                    int remainMs = 20000 - (int)acceptSw.ElapsedMilliseconds;
                    if (remainMs <= 0)
                    {
                        WriteLine(ssl, "ERROR receiver_timeout");
                        return;
                    }
                    IAsyncResult ar = listener.BeginAcceptTcpClient(null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(remainMs))
                    {
                        WriteLine(ssl, "ERROR receiver_timeout");
                        return;
                    }
                    TcpClient cand = listener.EndAcceptTcpClient(ar);
                    lock (lk) currentCandidate = cand;
                    bool tokenOk = false;
                    try
                    {
                        // N06-1: 给整个 32 字节令牌读取施加 2 秒绝对总截止时间，防慢滴连接无限占死 accept 循环
                        Stopwatch tokSw = Stopwatch.StartNew();
                        NetworkStream cns = cand.GetStream();
                        byte[] got = new byte[localToken.Length];
                        int off = 0;
                        while (off < got.Length)
                        {
                            int leftMs = 2000 - (int)tokSw.ElapsedMilliseconds;
                            if (leftMs <= 0) break;
                            cand.ReceiveTimeout = leftMs;
                            int n = cns.Read(got, off, got.Length - off);
                            if (n <= 0) break;
                            off += n;
                        }
                        if (off == got.Length)
                        {
                            int diff = 0;
                            for (int bi = 0; bi < got.Length; bi++) diff |= (got[bi] ^ localToken[bi]);
                            tokenOk = (diff == 0);
                        }
                    }
                    catch (Exception) { tokenOk = false; }
                    finally
                    {
                        lock (lk) { if (currentCandidate == cand) currentCandidate = null; }
                    }
                    if (!tokenOk)
                    {
                        Log.Audit("display_local_hijack_blocked", "port", localPort);
                        try { cand.Close(); } catch (Exception) { }
                        continue;
                    }
                    receiver = cand;
                }
                receiver.NoDelay = true;
                receiver.ReceiveTimeout = Timeout.Infinite;
                receiver.SendTimeout = Timeout.Infinite;
                lock (lk) currentReceiver = receiver;

                Log.Info(string.Format(
                    "display channel start view={0},{1} {2}x{3} localPort={4} video={5} ack={6}",
                    x, y, w, h, localPort, video, videoAck));
                if (video) PumpVideo(ssl, receiver.GetStream(), videoAck);
                else TunnelPump.TwoWay(ssl, receiver.GetStream());
            }
            catch (Exception e)
            {
                Log.Info("display channel: " + e.Message);
                try { WriteLine(ssl, "ERROR " + e.Message.Replace('\n', ' ').Replace('\r', ' ')); }
                catch (Exception) { }
            }
            finally
            {
                watchRun = false;
                if (host != null) host.Stop();
                try { if (receiver != null) receiver.Close(); } catch (Exception) { }
                try { if (listener != null) listener.Stop(); } catch (Exception) { }
                try { ssl.Close(); } catch (Exception) { }
                lock (lk)
                {
                    if (currentStream == ssl) currentStream = null;
                    if (currentReceiver == receiver) currentReceiver = null;
                    if (currentListener == listener) currentListener = null;
                    if (currentHost == host) currentHost = null;
                }
            }
        }

        /// <summary>停止协助/注销时主动关闭当前扩展屏。</summary>
        public void StopAll()
        {
            Stream stream;
            TcpClient receiver;
            TcpClient candidate;
            TcpListener listener;
            DisplayReceiverHost host;
            lock (lk)
            {
                stream = currentStream;
                receiver = currentReceiver;
                candidate = currentCandidate;
                listener = currentListener;
                host = currentHost;
            }
            try { if (stream != null) stream.Close(); } catch (Exception) { }
            try { if (receiver != null) receiver.Close(); } catch (Exception) { }
            try { if (candidate != null) candidate.Close(); } catch (Exception) { }
            try { if (listener != null) listener.Stop(); } catch (Exception) { }
            if (host != null) host.Stop();
        }

        /// <summary>视频模式下行：TLS 帧包原样灌给本机接收窗的 TCP；无论是否开启 ack，接收窗按 Esc 关流时立即关 ssl 释放 DisplayHub.Busy（DN-07）。</summary>
        static void PumpVideo(Stream ssl, Stream video, bool ack)
        {
            Thread watchPeer = new Thread(delegate()
            {
                byte[] b = new byte[32];
                try
                {
                    while (true)
                    {
                        int n = video.Read(b, 0, b.Length);
                        if (n <= 0) break;
                        if (ack)
                        {
                            ssl.Write(b, 0, n);
                            ssl.Flush();
                        }
                    }
                }
                catch (Exception) { }
                finally
                {
                    // DN-07: B 端按 Esc 关闭接收窗导致 video EOF 时，立即关闭外层 ssl 唤醒主线程，防永久占死 Busy
                    try { ssl.Close(); } catch (Exception) { }
                }
            });
            watchPeer.IsBackground = true;
            watchPeer.Start();
            if (ack) Log.Info("display ack pump on");

            byte[] buf = new byte[64 * 1024];
            while (true)
            {
                int n = ssl.Read(buf, 0, buf.Length);
                if (n <= 0) return;
                video.Write(buf, 0, n);
                video.Flush();
            }
        }

        static void ParseVideoStart(string line, out int w, out int h)
        {
            w = h = 0;
            string[] parts = line.Split(' ');
            for (int i = 1; i < parts.Length; i++)
            {
                int eq = parts[i].IndexOf('=');
                if (eq <= 0) continue;
                string k = parts[i].Substring(0, eq);
                int v;
                if (!int.TryParse(parts[i].Substring(eq + 1), out v)) continue;
                if (k == "w") w = v;
                else if (k == "h") h = v;
            }
        }

        static bool ParseStart(string line, out int x, out int y, out int w, out int h, out string pw)
        {
            x = y = w = h = 0;
            pw = "";
            string[] parts = line.Split(' ');
            for (int i = 1; i < parts.Length; i++)
            {
                int eq = parts[i].IndexOf('=');
                if (eq <= 0) continue;
                string k = parts[i].Substring(0, eq);
                string v = parts[i].Substring(eq + 1);
                if (k == "x") int.TryParse(v, out x);
                else if (k == "y") int.TryParse(v, out y);
                else if (k == "w") int.TryParse(v, out w);
                else if (k == "h") int.TryParse(v, out h);
                else if (k == "pw") pw = v;
            }
            return w > 0 && h > 0 && pw.Length > 0;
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

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; }

        [DllImport("user32.dll")]
        static extern uint GetDpiForSystem();

        [DllImport("user32.dll")]
        static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

        [DllImport("shcore.dll")]
        static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("user32.dll")]
        static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    }
}
