using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Threading;
using NewLanVncViewer;

namespace NewLanVnc.Collab
{
    /// <summary>
    /// 发起端（A 端）的多屏协同连接器：
    /// 1) TLS 握手 + TOFU 证书核对（复用 CertTrustDialog，支持首次直连多屏协同无需先连远程）；
    /// 2) VNC 挑战应答认证 + Hello/HelloAck 握手（自动告知对端屏幕拓扑方位）；
    /// 3) 建立两条双向视频通道（vid-ab / vid-ba）并按 sessionId 配对，返回运行中的 CollabSession。
    /// </summary>
    internal static class CollabConnector
    {
        [DllImport("user32.dll")]
        static extern uint GetDpiForSystem();

        public static CollabSession Connect(
            string host,
            int port,
            string password,
            CollabEdge peerSide,
            Window owner,
            bool headlessForTest = false)
        {
            TlsConnection ctrl = null;
            TlsConnection vidAb = null;
            TlsConnection vidBa = null;
            bool ok = false;
            try
            {
                ctrl = ConnectCtrlWithTofu(host, port, owner, headlessForTest);
                Authenticate(ctrl.Stream, password);
                // CA-04 + VR-05: 首次连接（TOFU）在密码认证通过后立即落盘钉扎证书，
                // 确保紧接着建立的两条视频流（requirePinned=true）不会 100% 握手失败黑屏！
                if (ctrl.FirstUse && !string.IsNullOrEmpty(ctrl.Fingerprint))
                    CertPinStore.Trust(host, port, ctrl.Fingerprint);

                string sid = CollabProtocol.NewSessionId();
                Rectangle bounds = Screen.PrimaryScreen.Bounds;
                Rectangle work = Screen.PrimaryScreen.WorkingArea;

                CollabHello hello = new CollabHello();
                hello.SessionId = sid;
                hello.HostName = Environment.MachineName;
                hello.ScreenW = bounds.Width;
                hello.ScreenH = bounds.Height;
                hello.DpiPct = ReadSystemDpiPct();
                hello.WorkX = work.X;
                hello.WorkY = work.Y;
                hello.WorkW = work.Width;
                hello.WorkH = work.Height;
                hello.PeerSide = peerSide;
                hello.VddReady = !headlessForTest && VddController.IsDevicePresent();
                hello.CanVideo = true;

                ctrl.Stream.ReadTimeout = 50000; // 留足对端弹窗点击确认的时间
                ctrl.Stream.WriteTimeout = 15000;
                CollabProtocol.WriteFrame(ctrl.Stream, CollabProtocol.MsgHello, hello.Encode(), null);

                byte respType;
                byte[] respPayload;
                if (!CollabProtocol.ReadFrame(ctrl.Stream, out respType, out respPayload) ||
                    respType != CollabProtocol.MsgHelloAck)
                    throw new Exception("多屏协同握手无响应（请确认对端已升级至支持多屏协同的版本）");

                CollabHelloAck ack = CollabHelloAck.Decode(respPayload);
                if (!ack.Allow)
                    throw new Exception(string.IsNullOrEmpty(ack.Reason) ? "对方拒绝了多屏协同请求" : ack.Reason);

                // 证书已在 ctrl 握手中 TOFU 钉住，两条视频流直接走 requirePinned=true。
                byte[] sidBytes = Encoding.ASCII.GetBytes(sid);
                try
                {
                    vidAb = TlsConnection.ConnectCollabVidAb(host, port);
                    Authenticate(vidAb.Stream, password);
                    vidAb.Stream.Write(sidBytes, 0, sidBytes.Length);
                    vidAb.Stream.Flush();
                    // 必须恢复无限超时，否则 10s 静止无帧/无 ACK 会触发 WSAETIMEDOUT 静默杀死视频通道！
                    vidAb.Stream.ReadTimeout = System.Threading.Timeout.Infinite;
                    vidAb.Stream.WriteTimeout = System.Threading.Timeout.Infinite;
                    try { vidAb.Tcp.SendBufferSize = 128 * 1024; } catch (Exception) { }
                }
                catch (Exception ex)
                {
                    NewLanVnc.Log.Info("collab vid-ab connect failed: " + ex.Message);
                    if (vidAb != null) { vidAb.Dispose(); vidAb = null; }
                }

                try
                {
                    vidBa = TlsConnection.ConnectCollabVidBa(host, port);
                    Authenticate(vidBa.Stream, password);
                    vidBa.Stream.Write(sidBytes, 0, sidBytes.Length);
                    vidBa.Stream.Flush();
                    vidBa.Stream.ReadTimeout = System.Threading.Timeout.Infinite;
                    vidBa.Stream.WriteTimeout = System.Threading.Timeout.Infinite;
                }
                catch (Exception ex)
                {
                    NewLanVnc.Log.Info("collab vid-ba connect failed: " + ex.Message);
                    if (vidBa != null) { vidBa.Dispose(); vidBa = null; }
                }

                ctrl.Stream.ReadTimeout = System.Threading.Timeout.Infinite;
                ctrl.Stream.WriteTimeout = System.Threading.Timeout.Infinite;

                Dispatcher wpfDisp = owner != null ? owner.Dispatcher : null;
                CollabSession session = new CollabSession(
                    ctrl.Stream,
                    vidAb != null ? vidAb.Stream : null,
                    vidBa != null ? vidBa.Stream : null,
                    ack.HostName,
                    ack.ScreenW,
                    ack.ScreenH,
                    ack.DpiPct,
                    peerSide,
                    wpfDisp,
                    headlessForTest,
                    !headlessForTest,
                    !headlessForTest && ack.CanVideo && vidAb != null,
                    !headlessForTest,
                    !headlessForTest);
                session.Start();
                ok = true;
                return session;
            }
            finally
            {
                if (!ok)
                {
                    if (vidBa != null) { try { vidBa.Dispose(); } catch (Exception) { } }
                    if (vidAb != null) { try { vidAb.Dispose(); } catch (Exception) { } }
                    if (ctrl != null) { try { ctrl.Dispose(); } catch (Exception) { } }
                }
            }
        }

        static TlsConnection ConnectCtrlWithTofu(string host, int port, Window owner, bool headlessForTest)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                TlsConnection c = null;
                try
                {
                    c = TlsConnection.ConnectCollabCtrl(host, port);
                    // P1-02: 首次直连多屏协同也必须在发送密码前完成指纹校验（邀请指纹匹配 0 弹窗，否则弹窗核对）
                    if (c.FirstUse && !headlessForTest)
                    {
                        bool hadExpected;
                        string expectedFp;
                        if (!CertPinStore.CheckExpectedFingerprint(host, port, c.Fingerprint, out hadExpected, out expectedFp))
                        {
                            if (hadExpected)
                            {
                                string actualFp = c.Fingerprint;
                                try { c.Dispose(); } catch (Exception) { }
                                throw new CertMismatchException(host, port, expectedFp, actualFp);
                            }
                            bool approved = false;
                            if (owner != null)
                            {
                                string fpCopy = c.Fingerprint;
                                approved = (bool)owner.Dispatcher.Invoke((Func<bool>)delegate
                                {
                                    return CertTrustDialog.AskFirstUse(owner, host + ":" + port, fpCopy);
                                });
                            }
                            if (!approved)
                            {
                                try { c.Dispose(); } catch (Exception) { }
                                throw new CertNotTrustedException("已取消：未信任该对端证书");
                            }
                        }
                    }
                    return c;
                }
                catch (CertMismatchException ex)
                {
                    if (c != null) { try { c.Dispose(); } catch (Exception) { } }
                    if (owner == null) throw;
                    bool trust = (bool)owner.Dispatcher.Invoke((Func<bool>)delegate
                    {
                        return CertTrustDialog.Ask(owner, ex);
                    });
                    if (!trust) throw;
                    CertPinStore.Trust(ex.Host, ex.Port, ex.NewFingerprint);
                }
            }
            throw new Exception("已信任新证书，但多屏协同连接仍未成功，请重试。");
        }

        static void Authenticate(Stream s, string password)
        {
            s.ReadTimeout = 10000;
            s.WriteTimeout = 10000;
            byte[] challenge = new byte[16];
            if (CollabProtocol.ReadExact(s, challenge, 0, 16) < 16)
                throw new Exception("多屏协同认证握手中断");
            byte[] response = VncAuth.Response(password ?? "", challenge);
            s.Write(response, 0, response.Length);
            s.Flush();
            int rc = s.ReadByte();
            if (rc != 0) throw new Exception("多屏协同密码认证失败");
        }

        static int ReadSystemDpiPct()
        {
            try { return (int)Math.Round(GetDpiForSystem() * 100.0 / 96.0); }
            catch (Exception) { return 100; }
        }
    }
}
