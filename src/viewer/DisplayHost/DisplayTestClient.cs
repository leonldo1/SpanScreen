using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace NewLanVncViewer
{
    /// <summary>仅测试用：本机作为 A，连本机 B 的 display-test-server，跑通 engine→TLS→receiver。</summary>
    internal static class DisplayTestClient
    {
        public static int Run(int port, string password, int x, int y, int w, int h)
        {
            DisplayLink link = new DisplayLink();
            HostEngine engine = new HostEngine();
            TcpClient tcp = null;
            try
            {
                string error;
                if (!link.Query("127.0.0.1", port, password, out error))
                    throw new Exception(error);
                if (!engine.Start(out error))
                    throw new Exception(error);
                if (!link.Start(x, y, w, h, engine.Password, out error))
                    throw new Exception(error);
                tcp = new TcpClient();
                tcp.NoDelay = true;
                tcp.Connect("127.0.0.1", engine.Port);
                link.AttachEngine(tcp.GetStream());
                Log.Write(string.Format("display test client running peer={0}x{1} region={2},{3} {4}x{5}",
                    link.PeerWidth, link.PeerHeight, x, y, w, h));
                Thread.Sleep(20000);
                return 0;
            }
            catch (Exception e)
            {
                Log.Write("display test client: " + e);
                return 1;
            }
            finally
            {
                try { if (tcp != null) tcp.Close(); } catch (Exception) { }
                try { link.Close(); } catch (Exception) { }
                try { engine.Stop(); } catch (Exception) { }
            }
        }
    }
}
