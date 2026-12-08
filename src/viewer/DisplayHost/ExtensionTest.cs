using System;
using System.Threading;

namespace NewLanVncViewer
{
    /// <summary>隐藏 CLI：本机跑一次 ExtensionSession（5A 视频或 TightVNC 回退）用于联调。</summary>
    internal static class ExtensionTest
    {
        public static int Run(string host, int port, string password, int seconds)
        {
            ExtensionSession s = new ExtensionSession();
            string error;
            bool ok = s.Start(host, port, password, out error);
            Log.Write("extension test start=" + ok + " error=" + (error ?? ""));
            if (!ok) return 1;
            Thread.Sleep(Math.Max(1, seconds) * 1000);
            s.Stop();
            Log.Write("extension test stopped");
            return 0;
        }
    }
}
