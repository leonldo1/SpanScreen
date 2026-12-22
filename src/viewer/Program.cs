using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace NewLanVncViewer
{
    internal static class Program
    {
        internal static string StartupAddress;

#if !MERGED_APP
        /// <summary>清理 3 天前的拖拽/剪贴板临时目录：不清理会长期占用 C 盘。</summary>
        static void CleanOldTemp()
        {
            try
            {
                DateTime limit = DateTime.Now.AddDays(-3);
                string tmp = System.IO.Path.GetTempPath();
                string[] roots = { System.IO.Path.Combine(tmp, "NewLanVncPull"),
                                   System.IO.Path.Combine(tmp, "NewLanVncClip"),
                                   System.IO.Path.Combine(tmp, "NewLanVncDrop") };
                foreach (string root in roots)
                {
                    if (!System.IO.Directory.Exists(root)) continue;
                    foreach (string sub in System.IO.Directory.GetDirectories(root))
                    {
                        try
                        {
                            if (System.IO.Directory.GetCreationTime(sub) < limit)
                                System.IO.Directory.Delete(sub, true);
                        }
                        catch (Exception) { }
                    }
                }
                string[] zips = { "nlv5_pull_*.zip", "nlv5_pack_*.zip" };
                foreach (string pattern in zips)
                {
                    foreach (string zip in System.IO.Directory.GetFiles(tmp, pattern))
                    {
                        try
                        {
                            if (System.IO.File.GetCreationTime(zip) < limit)
                                System.IO.File.Delete(zip);
                        }
                        catch (Exception) { }
                    }
                }
            }
            catch (Exception) { }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            Log.Init();
            // 不记录命令行参数：其中可能含密码、主机名和本地路径。
            Log.Write("start");

            if (args.Length >= 1 && args[0] == "--tightselftest") return SelfTest.RunTight();
            if (args.Length >= 1 && args[0] == "--cliptest") return SelfTest.RunClip();
            if (args.Length >= 1 && args[0] == "--vddselftest") return SelfTest.RunVdd();
            if (args.Length >= 1 && args[0] == "--hostengine-test") return HostEngineTest.Run();
            if (args.Length >= 7 && args[0] == "--display-test-client")
            {
                int port, x, y, w, h;
                if (int.TryParse(args[1], out port) && int.TryParse(args[3], out x) &&
                    int.TryParse(args[4], out y) && int.TryParse(args[5], out w) &&
                    int.TryParse(args[6], out h))
                    return DisplayTestClient.Run(port, args[2], x, y, w, h);
            }
            if (args.Length >= 1 && args[0] == "--vdd-status") return VddCli.Status();
            if (args.Length >= 4 && args[0] == "--vdd-dpitest")
            {
                int w, h, p;
                if (int.TryParse(args[1], out w) && int.TryParse(args[2], out h) &&
                    int.TryParse(args[3], out p))
                    return VddDpiTest.Run(w, h, p);
            }
            if (args.Length >= 4 && args[0] == "--extension-test")
            {
                int port, sec = 10;
                if (int.TryParse(args[2], out port))
                {
                    if (args.Length >= 5) int.TryParse(args[4], out sec);
                    return ExtensionTest.Run(args[1], port, args[3], sec);
                }
            }
            if (args.Length >= 1 && args[0] == "--dxgi-test")
            {
                int sec = 10;
                if (args.Length >= 2) int.TryParse(args[1], out sec);
                return DxgiCaptureTest.Run(sec);
            }
            if (args.Length >= 1 && args[0] == "--vdd-install") return VddCli.Install();
            if (args.Length >= 1 && args[0] == "--vdd-reload") return VddCli.Reload();
            if (args.Length >= 1 && args[0] == "--vdd-remove") return VddCli.Remove();
            if (args.Length >= 3 && args[0] == "--vdd-place")
            {
                int w, h;
                if (int.TryParse(args[1], out w) && int.TryParse(args[2], out h))
                    return VddCli.Place(w, h);
            }
            if (args.Length >= 1 && args[0] == "--vdd-disable") return VddCli.Disable();
            if (args.Length >= 2 && args[0] == "--vdd-watchdog")
            {
                int pid;
                if (int.TryParse(args[1], out pid)) return VddCli.Watchdog(pid);
            }
            if (args.Length >= 4 && args[0] == "--selftest")
            {
                int seconds = 0;
                if (args.Length >= 5) int.TryParse(args[4], out seconds);
                return SelfTest.Run(args[1], args[2], args[3], seconds);
            }
            if (args.Length >= 2 && args[0] == "--connect")
                StartupAddress = args[1];

            CleanOldTemp();

            try
            {
                Application app = new Application();
                app.ShutdownMode = ShutdownMode.OnLastWindowClose;
                app.DispatcherUnhandledException += delegate(object s, DispatcherUnhandledExceptionEventArgs e)
                {
                    // 单个 UI 回调异常（渲染/输入/定时器）不该让整个远程会话崩掉：记录后继续。
                    Log.Write("ui exception: " + e.Exception);
                    e.Handled = true;
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
                {
                    Log.Write("appdomain exception: " + e.ExceptionObject);
                };
                TaskScheduler.UnobservedTaskException += delegate(object s, UnobservedTaskExceptionEventArgs e)
                {
                    Log.Write("task exception: " + e.Exception);
                    e.SetObserved();
                };
                app.Run(new ConnectionWindow());
                return 0;
            }
            catch (Exception e)
            {
                Log.Write("fatal: " + e);
                return 1;
            }
        }
#endif
    }
}
