using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace NewLanVnc.Collab
{
    /// <summary>
    /// 被控端（接受端 B）的多屏协同接入枢纽：
    /// 在端口 16000 上通过 TLS SNI 承接 3 条流：
    /// - nlv2-collab-ctrl.local   （控制 + KVM + 窗口布局 + 剪贴板）
    /// - nlv2-collab-vid-ab.local （发起端 A 舞台 → 本机 B 代理窗）
    /// - nlv2-collab-vid-ba.local （本机 B 舞台 → 发起端 A 代理窗）
    /// 按 sessionId 配对后启动对称的 CollabSession。
    /// </summary>
    internal sealed class CollabHub
    {
        [DllImport("user32.dll")]
        static extern uint GetDpiForSystem();

        sealed class PendingSession
        {
            public readonly string SessionId;
            public readonly ManualResetEvent VidAbReady = new ManualResetEvent(false);
            public readonly ManualResetEvent VidBaReady = new ManualResetEvent(false);
            public readonly ManualResetEvent SessionEnded = new ManualResetEvent(false);
            public Stream VidAb;
            public Stream VidBa;
            public PendingSession(string id) { SessionId = id; }
        }

        readonly object lk = new object();
        readonly Dictionary<string, PendingSession> pending = new Dictionary<string, PendingSession>();
        CollabSession activeSession;
        bool handshakeBusy;

        /// <summary>单机自检用：无头模式不弹窗/不挂系统钩子/不启 VDD。</summary>
        public bool HeadlessForTest;

        public CollabSession ActiveSession { get { lock (lk) return activeSession; } }

        public void HandleControl(Stream ssl)
        {
            PendingSession pend = null;
            CollabSession session = null;
            bool slotTaken = false;
            try
            {
                if (ssl.CanTimeout) { ssl.ReadTimeout = 15000; ssl.WriteTimeout = 15000; }

                byte type;
                byte[] payload;
                if (!CollabProtocol.ReadFrame(ssl, out type, out payload) || type != CollabProtocol.MsgHello)
                    return;

                CollabHello hello = CollabHello.Decode(payload);
                if (hello.Version != CollabProtocol.Version || string.IsNullOrEmpty(hello.SessionId))
                {
                    SendReject(ssl, "多屏协同协议版本不匹配");
                    return;
                }

                // CA-10: 在弹窗授权前原子占槽，禁止并发请求无限弹授权框或覆盖前序活跃会话
                lock (lk)
                {
                    if (handshakeBusy || (activeSession != null && activeSession.Active))
                    {
                        SendReject(ssl, "本机正在处理或进行另一场多屏协同会话");
                        return;
                    }
                    handshakeBusy = true;
                    slotTaken = true;
                }

                CollabEdge myPeerEdge = CollabEdgeUtil.Opposite(hello.PeerSide);
                if (!HeadlessForTest && !CollabConsent.RequestApproval(hello.HostName, CollabEdgeUtil.DisplayName(myPeerEdge)))
                {
                    SendReject(ssl, "对方未允许开启多屏协同");
                    return;
                }

                pend = new PendingSession(hello.SessionId);
                lock (lk) pending[hello.SessionId] = pend;

                Rectangle bounds = Screen.PrimaryScreen.Bounds;
                Rectangle work = Screen.PrimaryScreen.WorkingArea;
                int dpi = ReadSystemDpiPct();

                CollabHelloAck ack = new CollabHelloAck();
                ack.Allow = true;
                ack.Reason = "";
                ack.HostName = Environment.MachineName;
                ack.ScreenW = bounds.Width;
                ack.ScreenH = bounds.Height;
                ack.DpiPct = dpi;
                ack.WorkX = work.X;
                ack.WorkY = work.Y;
                ack.WorkW = work.Width;
                ack.WorkH = work.Height;
                ack.VddReady = !HeadlessForTest && NewLanVncViewer.VddController.IsDevicePresent();
                ack.CanVideo = true;
                CollabProtocol.WriteFrame(ssl, CollabProtocol.MsgHelloAck, ack.Encode(), null);

                // 等待两条配对视频通道接入（最多 6 秒，未接入也能降级纯 KVM 运行）。
                pend.VidAbReady.WaitOne(6000);
                pend.VidBaReady.WaitOne(6000);
                lock (lk) pending.Remove(hello.SessionId);

                if (ssl.CanTimeout) { ssl.ReadTimeout = Timeout.Infinite; ssl.WriteTimeout = Timeout.Infinite; }

                ManualResetEvent sessionDone = new ManualResetEvent(false);
                session = new CollabSession(
                    ssl,
                    pend.VidBa,   // B 发出自己的后台舞台给 A
                    pend.VidAb,   // B 接收 A 的后台舞台画成代理窗
                    hello.HostName,
                    hello.ScreenW,
                    hello.ScreenH,
                    hello.DpiPct,
                    myPeerEdge,
                    null,
                    HeadlessForTest,
                    !HeadlessForTest,
                    !HeadlessForTest && hello.CanVideo,
                    !HeadlessForTest,
                    !HeadlessForTest);
                session.Closed += delegate { try { sessionDone.Set(); } catch (Exception) { } };

                CollabSession prev = null;
                lock (lk)
                {
                    prev = activeSession;
                    activeSession = session;
                }
                if (prev != null && !ReferenceEquals(prev, session))
                {
                    try { prev.Stop("被新会话替换"); } catch (Exception) { }
                }
                session.Start();
                // 保持 HandleControl 线程存活直到会话结束，避免 TlsTunnelServer 的 using(SslStream) 提前关流！
                sessionDone.WaitOne();
            }
            catch (Exception e)
            {
                Log.Info("collab hub ctrl: " + e.Message);
            }
            finally
            {
                if (pend != null)
                {
                    lock (lk) pending.Remove(pend.SessionId);
                    try { pend.SessionEnded.Set(); } catch (Exception) { }
                }
                if (session != null)
                {
                    try { session.Dispose(); } catch (Exception) { }
                    lock (lk) { if (ReferenceEquals(activeSession, session)) activeSession = null; }
                }
                if (slotTaken)
                {
                    lock (lk) handshakeBusy = false;
                }
            }
        }

        public void HandleVideoStream(Stream ssl, bool isAbStream)
        {
            try
            {
                if (ssl.CanTimeout) ssl.ReadTimeout = 10000;
                byte[] idBuf = new byte[CollabProtocol.SessionIdLength];
                if (CollabProtocol.ReadExact(ssl, idBuf, 0, idBuf.Length) < idBuf.Length) return;
                string sid = Encoding.ASCII.GetString(idBuf);

                PendingSession pend;
                lock (lk) pending.TryGetValue(sid, out pend);
                if (pend == null) return;

                if (ssl.CanTimeout) { ssl.ReadTimeout = Timeout.Infinite; ssl.WriteTimeout = Timeout.Infinite; }

                if (isAbStream)
                {
                    pend.VidAb = ssl;
                    pend.VidAbReady.Set();
                }
                else
                {
                    pend.VidBa = ssl;
                    pend.VidBaReady.Set();
                }

                // 阻塞等待对应的多屏协同会话结束，确保 TlsTunnelServer 不提前关闭此视频流。
                pend.SessionEnded.WaitOne();
            }
            catch (Exception e)
            {
                Log.Info("collab hub vid: " + e.Message);
            }
        }

        public void StopAll()
        {
            CollabSession cur;
            lock (lk) { cur = activeSession; activeSession = null; }
            if (cur != null) { try { cur.Stop("协助已停止"); } catch (Exception) { } }
        }

        static void SendReject(Stream ssl, string reason)
        {
            CollabHelloAck ack = new CollabHelloAck();
            ack.Allow = false;
            ack.Reason = reason ?? "拒绝连接";
            try { CollabProtocol.WriteFrame(ssl, CollabProtocol.MsgHelloAck, ack.Encode(), null); }
            catch (Exception) { }
        }

        static int ReadSystemDpiPct()
        {
            try { return (int)Math.Round(GetDpiForSystem() * 100.0 / 96.0); }
            catch (Exception) { return 100; }
        }
    }
}
