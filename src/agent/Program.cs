using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace NewLanVnc
{
    static class Program
    {
#if !MERGED_APP
        static IntPtr mutex;

        /// <summary>测试用：--no-elevate 时强制普通模式，不安装/启动系统服务，也不改防火墙。</summary>
        internal static bool NoElevate;
#endif

        internal static bool IsAdmin()
        {
            try
            {
                // AG-19: 释放 WindowsIdentity 原生令牌句柄。
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal p = new WindowsPrincipal(id);
                    return p.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch (Exception) { return false; }
        }

#if !MERGED_APP
        /// <summary>清理 3 天前的剪贴板/反向拖拽临时文件：不清理会长期占用 C 盘。</summary>
        static void CleanOldTemp()
        {
            try
            {
                DateTime limit = DateTime.Now.AddDays(-3);
                string tmp = Path.GetTempPath();
                string[] roots = { Path.Combine(tmp, "NewLanVncClip"),
                                   Path.Combine(tmp, "NewLanVncDrop") };
                foreach (string root in roots)
                {
                    if (!Directory.Exists(root)) continue;
                    foreach (string sub in Directory.GetDirectories(root))
                    {
                        try
                        {
                            if (Directory.GetCreationTime(sub) < limit) Directory.Delete(sub, true);
                        }
                        catch (Exception) { }
                    }
                }
                string[] zips = { "nlv5_pull_*.zip", "nlv5_pack_*.zip" };
                foreach (string pattern in zips)
                {
                    foreach (string zip in Directory.GetFiles(tmp, pattern))
                    {
                        try
                        {
                            if (File.GetCreationTime(zip) < limit) File.Delete(zip);
                        }
                        catch (Exception) { }
                    }
                }
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 找已运行的主窗口。标题可能带版本号（旧版），所以先精确匹配，再按前缀 + 进程路径兜底。
        /// 进程路径校验避免激活同前缀的其它程序。
        /// </summary>
        static IntPtr FindExistingWindow(string title)
        {
            IntPtr exact = NativeMethods.FindWindowW(null, title);
            if (exact != IntPtr.Zero) return exact;
            string self = "";
            try { self = typeof(Program).Assembly.Location; } catch (Exception) { }
            IntPtr found = IntPtr.Zero;
            NativeMethods.EnumWindowsProc cb = delegate(IntPtr h, IntPtr p)
            {
                int n = NativeMethods.GetWindowTextLengthW(h);
                if (n <= 0 || n > 512) return true;
                StringBuilder sb = new StringBuilder(n + 1);
                NativeMethods.GetWindowTextW(h, sb, sb.Capacity);
                string t = sb.ToString();
                if (!t.StartsWith(title, StringComparison.Ordinal)) return true;
                if (!string.IsNullOrEmpty(self))
                {
                    uint pid;
                    NativeMethods.GetWindowThreadProcessId(h, out pid);
                    string path = NetInfo.ProcessImagePath((int)pid);
                    if (!string.IsNullOrEmpty(path) &&
                        !string.Equals(path, self, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                found = h;
                return false;
            };
            NativeMethods.EnumWindows(cb, IntPtr.Zero);
            GC.KeepAlive(cb);
            return found;
        }

        static int RunDisplayReceiver(string[] args)
        {
            string host = "127.0.0.1";
            string password = "";
            int port = 0, x = 0, y = 0, w = 0, h = 0;
            for (int i = 1; i + 1 < args.Length; i += 2)
            {
                string k = args[i];
                string v = args[i + 1];
                switch (k)
                {
                    case "--host": host = v; break;
                    case "--port": int.TryParse(v, out port); break;
                    case "--password": password = v; break;
                    case "--x": int.TryParse(v, out x); break;
                    case "--y": int.TryParse(v, out y); break;
                    case "--w": int.TryParse(v, out w); break;
                    case "--h": int.TryParse(v, out h); break;
                }
            }
            if (port <= 0 || w <= 0 || h <= 0)
            {
                MessageBox.Show("扩展屏接收参数无效。", "SpanScreen",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }
            try
            {
                string logDir = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                Directory.CreateDirectory(logDir);
                Log.Init(Path.Combine(logDir, "display-receiver.log"));
                Log.Info(string.Format("display receiver start host={0} port={1} view={2},{3} {4}x{5}",
                    host, port, x, y, w, h));
                System.Windows.Application app = new System.Windows.Application();
                app.ShutdownMode = System.Windows.ShutdownMode.OnMainWindowClose;
                app.Run(new DisplayReceiverWindow(host, port, password, x, y, w, h, false, 0, false));
                return 0;
            }
            catch (Exception e)
            {
                try { Log.Info("display receiver failed: " + e); } catch (Exception) { }
                return 1;
            }
        }

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--service") return ServiceHost.Run();
            if (args.Length > 0 && args[0] == "--agent") { CleanOldTemp(); return AgentHost.Run(); }
            if (args.Length > 0 && args[0] == "--logon-chat") return LogonChatHost.Run();
            if (args.Length > 0 && args[0] == "--display-receiver") return RunDisplayReceiver(args);
            if (args.Length >= 3 && args[0] == "--display-test-server")
            {
                int p;
                if (int.TryParse(args[1], out p)) return DisplayTestServer.Run(p, args[2]);
            }

            if (args.Length > 0 && args[0] == "--selftest") return SelfTest.Run();
            if (args.Length > 0 && args[0] == "--h264selftest") return H264SelfTest.Run();

            CleanOldTemp();

            // 维护入口：没有 UI，用于彻底卸载服务并还原 SAS 策略。
            if (args.Length > 0 && args[0] == "--uninstall-service")
            {
                string error = ServiceInstaller.Uninstall();
                MessageBox.Show(error == null ? "服务已移除。" : "移除失败：\r\n" + error,
                    "SpanScreen 服务", MessageBoxButtons.OK,
                    error == null ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                return error == null ? 0 : 1;
            }

            bool noElevate = Array.IndexOf(args, "--no-elevate") >= 0;
            NoElevate = noElevate;
            bool serviceMode = !noElevate && ServiceInstaller.IsInstalled;

            if (!noElevate && !IsAdmin())
            {
                int shellError;
                if (!ShellLauncher.RunAs(Application.ExecutablePath, null, out shellError))
                {
                    if (shellError != 1223)
                        MessageBox.Show("启动被控端需要管理员权限。\r\nWin32 错误码：" + shellError, "SpanScreen",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return 1;
                }
                return 0;
            }

            bool elevated = IsAdmin() && !noElevate;
            string mutexName = elevated
                ? "Global\\VncAssistWrapper.SingleInstance"
                : "Local\\VncAssistWrapper.SingleInstance";
            string title = ServerController.Title;

            mutex = NativeMethods.CreateMutexW(IntPtr.Zero, false, mutexName);
            if (System.Runtime.InteropServices.Marshal.GetLastWin32Error() == 183)
            {
                // 首选命名事件：运行中的 WPF 主界面监听它并自己 Show()。
                bool signaled = false;
                try
                {
                    using (EventWaitHandle ev = EventWaitHandle.OpenExisting(ServerController.ShowEventName))
                    {
                        ev.Set();
                        signaled = true;
                    }
                }
                catch (Exception) { }
                // 兜底：旧版本没有事件，或事件被占用；仍按标题找窗口。
                if (!signaled)
                {
                    IntPtr hwnd = FindExistingWindow(title);
                    if (hwnd != IntPtr.Zero)
                    {
                        uint showMsg = NativeMethods.RegisterWindowMessageW("NewLanVncShowMainWindow");
                        if (showMsg != 0)
                            NativeMethods.PostMessageW(hwnd, showMsg, IntPtr.Zero, IntPtr.Zero);
                        NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
                        NativeMethods.SetForegroundWindow(hwnd);
                    }
                }
                return 0;
            }

            string dataDir = elevated
                ? ServicePaths.DataDir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
            if (elevated) ServiceInstaller.EnsureDataDir();
            else Directory.CreateDirectory(dataDir);
            Log.Init(Path.Combine(dataDir, "wrapper.log"));
            CrashDump.Init(dataDir);
            Log.Info(elevated ? "start elevated" : "start non-elevated");
            if (elevated) RegStore.EnsureSasDefaultOnce();

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // 绿色模式主线程是 WPF Dispatcher，但反向拖拽会创建 WinForms Form 并调用 ole32.DoDragDrop；
            // 先显式确保当前 STA 线程已初始化 OLE，降低“绿色模式拖放失效”的风险。
            try { Application.OleRequired(); } catch (Exception) { }

            // 打开程序默认不启动协助；服务的安装在第一次点「启动协助」时自动完成。
            string engine = serviceMode ? null : EngineExtractor.Ensure(dataDir);
            if (!serviceMode && !noElevate) Firewall.EnsureRules(Application.ExecutablePath, RegStore.ReadPort());

            // 主界面用 WPF；托盘/会话助手仍走 WinForms（NotifyIcon 是 Win32 托盘）。
            System.Windows.Application app = new System.Windows.Application();
            app.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
            app.DispatcherUnhandledException += delegate(object s,
                System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
            {
                Log.Info("UI exception: " + e.Exception);
                CrashDump.WriteCurrent("app");
                e.Handled = true;
            };
            MainWindow win = new MainWindow();
            UiDispatcher.SetPoster(delegate(Action a)
            {
                try { app.Dispatcher.BeginInvoke(a); }
                catch (Exception) { }
            });
            ServerController controller = new ServerController(engine, dataDir);
            win.Attach(controller);
            AppDomain.CurrentDomain.ProcessExit += delegate { controller.ShutdownForExit(); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                Log.Info("appdomain exception: " + e.ExceptionObject);
                CrashDump.WriteCurrent("app");
            };
            TaskScheduler.UnobservedTaskException += delegate(object s, UnobservedTaskExceptionEventArgs e)
            {
                Log.Info("task exception: " + e.Exception);
                e.SetObserved();
            };
            app.Run(win);
            return 0;
        }
#endif
    }
}
