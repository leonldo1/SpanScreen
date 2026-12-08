using System;
using System.IO;
using System.Threading;

namespace NewLanVnc
{
    /// <summary>仅测试用：启动一个只有扩展屏通道的 TLS 网关，不启动 VNC 引擎/主界面。</summary>
    internal static class DisplayTestServer
    {
        public static int Run(int port, string password)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "NewLanVNC", "display-test");
                Directory.CreateDirectory(dir);
                Log.Init(Path.Combine(dir, "display-test.log"));
                TlsTunnelServer tunnel = new TlsTunnelServer();
                DisplayHub hub = new DisplayHub();
                string error = tunnel.Prepare(dir);
                if (error != null) { Log.Info("display test prepare: " + error); return 1; }
                tunnel.SetPasswordProvider(delegate { return password; });
                tunnel.SetDisplayHub(hub);
                tunnel.Start(port, 1, dir);
                Log.Info("display test server on " + port);
                Thread.Sleep(Timeout.Infinite);
                return 0;
            }
            catch (Exception e)
            {
                try { Log.Info("display test server: " + e); } catch (Exception) { }
                return 1;
            }
        }
    }
}
