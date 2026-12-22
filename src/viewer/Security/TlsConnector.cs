using System;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace NewLanVncViewer
{
    internal sealed class TlsConnection : IDisposable
    {
        public TcpClient Tcp;
        public SslStream Stream;
        public string Fingerprint;
        public bool FirstUse;

        public static TlsConnection Connect(string host, int port)
        {
            return ConnectCore(host, port, host, false);
        }

        public static TlsConnection ConnectClip(string host, int port)
        {
            return ConnectCore(host, port, "nlv2-clip2.local", true);
        }

        public static TlsConnection ConnectChat(string host, int port)
        {
            return ConnectCore(host, port, "nlv2-chat.local", true);
        }

        public static TlsConnection ConnectDisplay(string host, int port)
        {
            return ConnectCore(host, port, "nlv2-display.local", true);
        }

        public static TlsConnection ConnectSas(string host, int port)
        {
            return ConnectCore(host, port, "nlv2-sas.local", true);
        }

        public static TlsConnection ConnectCollabCtrl(string host, int port)
        {
            return ConnectCore(host, port, NewLanVnc.Collab.CollabProtocol.SniCtrl, false);
        }

        public static TlsConnection ConnectCollabVidAb(string host, int port)
        {
            return ConnectCore(host, port, NewLanVnc.Collab.CollabProtocol.SniVidAb, true);
        }

        public static TlsConnection ConnectCollabVidBa(string host, int port)
        {
            return ConnectCore(host, port, NewLanVnc.Collab.CollabProtocol.SniVidBa, true);
        }

        public static TlsConnection ConnectAppShareCtrl(string host, int port)
        {
            return ConnectCore(host, port, NewLanVnc.AppShare.AppShareProtocol.SniCtrl, false);
        }

        public static TlsConnection ConnectAppShareVid(string host, int port)
        {
            return ConnectCore(host, port, NewLanVnc.AppShare.AppShareProtocol.SniVid, true);
        }

        public static TlsConnection ConnectAudio(string host, int port)
        {
            return ConnectCore(host, port, NewLanVnc.Audio.AudioProtocol.Sni, true);
        }

        /// <summary>
        /// requirePinned：聊天/剪贴板/SAS 这些辅助通道承载文件传输和远端文件读，
        /// 首次连接必须已经有 pin，禁止静默信任（否则可被 MITM）。
        /// </summary>
        static TlsConnection ConnectCore(string host, int port, string tlsHost, bool requirePinned)
        {
            TcpClient tcp = new TcpClient();
            try
            {
                IAsyncResult ar = tcp.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(6000)) throw new Exception("连接超时");
                tcp.EndConnect(ar);
                tcp.NoDelay = true;
                try
                {
                    // 半开连接兜底：10 秒开始探测，3 秒间隔。
                    tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                    byte[] ka = new byte[12];
                    BitConverter.GetBytes(1).CopyTo(ka, 0);
                    BitConverter.GetBytes(10000).CopyTo(ka, 4);
                    BitConverter.GetBytes(3000).CopyTo(ka, 8);
                    tcp.Client.IOControl(IOControlCode.KeepAliveValues, ka, null);
                }
                catch (Exception) { }

                string fingerprint = null;
                string knownFingerprint = null;
                bool firstUse = false;
                bool mismatch = false;
                RemoteCertificateValidationCallback cb = delegate(object s, X509Certificate cert, X509Chain chain, SslPolicyErrors errors)
                {
                    CertCheckResult r = CertPinStore.Check(host, port, cert);
                    fingerprint = r.Fingerprint;
                    knownFingerprint = r.KnownFingerprint;
                    firstUse = r.FirstUse;
                    mismatch = r.Mismatch;
                    return r.Ok;
                };

                SslStream ssl = new SslStream(tcp.GetStream(), false, cb);
                int oldReceive = tcp.ReceiveTimeout;
                int oldSend = tcp.SendTimeout;
                try
                {
                    // 握手阶段必须有上限：对端接受 TCP 但不回 ServerHello 时不能永久挂住。
                    tcp.ReceiveTimeout = 10000;
                    tcp.SendTimeout = 10000;
                    ssl.AuthenticateAsClient(tlsHost, null, SslProtocols.Tls12, false);
                }
                catch (Exception e)
                {
                    try { ssl.Close(); } catch (Exception) { }
                    if (mismatch)
                        throw new CertMismatchException(host, port, knownFingerprint, fingerprint);
                    throw new Exception("TLS 握手失败：" + e.Message);
                }
                finally
                {
                    // 握手后恢复无限等待，避免长时间无画面更新时被 10 秒读超时误断。
                    try { tcp.ReceiveTimeout = oldReceive; } catch (Exception) { }
                    try { tcp.SendTimeout = oldSend; } catch (Exception) { }
                }

                if (requirePinned && firstUse)
                {
                    try { ssl.Close(); } catch (Exception) { }
                    try { tcp.Close(); } catch (Exception) { }
                    throw new Exception(
                        "该主机的证书尚未核对：请先在主界面连接一次并确认指纹，再使用聊天/剪贴板/快捷功能");
                }

                TlsConnection c = new TlsConnection();
                c.Tcp = tcp;
                c.Stream = ssl;
                c.Fingerprint = fingerprint;
                c.FirstUse = firstUse;
                Log.Write(string.Format("tls connected {0}:{1} firstUse={2} fp={3}", host, port, firstUse, fingerprint));
                return c;
            }
            catch (Exception)
            {
                try { tcp.Close(); } catch (Exception) { }
                throw;
            }
        }

        public void Dispose()
        {
            try { if (Stream != null) Stream.Close(); } catch (Exception) { }
            try { if (Tcp != null) Tcp.Close(); } catch (Exception) { }
        }
    }
}
