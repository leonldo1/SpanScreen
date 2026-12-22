using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace NewLanVnc.Entry
{
    /// <summary>
    /// 合二为一后的统一入口（5.8.0）。
    ///
    /// 顺序是刻意的：命令行角色 → 单实例 → UI。
    /// 1) 所有命令行角色都在互斥体之前返回。否则被控端原来的单实例会把控制端的辅助进程吞掉
    ///    （--vdd-install 会"返回成功但什么都没装"，--vdd-watchdog 会直接退出）。
    /// 2) 进程本身永不提权（方案 B）：只有「启动协助」才会拉一个提权子进程。
    ///
    /// 两端原来的 Program.cs 都还在编译单元里（其他文件引用它们的成员），
    /// 真正的入口用 /main:NewLanVnc.Entry.EntryMain 指定。
    /// </summary>
    internal static class EntryMain
    {
        /// <summary>提权/普通权限的单实例名要分开，否则两者互相看不见。</summary>
        static string WorkbenchMutexName
        {
            get { return (NewLanVnc.Program.IsAdmin() ? "Global\\" : "Local\\") + "NewLanVnc.Workbench"; }
        }
        const string WorkbenchShowEvent = "Local\\NewLanVncShowWorkbench";
        const string WorkbenchShowMessage = "NewLanVncShowWorkbench";

        [STAThread]
        static int Main(string[] args)
        {
            int code;
            if (TryDispatch(args, out code)) return code;
            return RunUi();
        }

        // ------------------------------------------------------------------
        // 命令行角色
        // ------------------------------------------------------------------
        static bool TryDispatch(string[] args, out int code)
        {
            code = 0;
            if (args == null || args.Length == 0) return false;
            string a0 = args[0];

            // ---------- 被控端角色 ----------
            switch (a0)
            {
                case "--service":
                    code = NewLanVnc.ServiceHost.Run();
                    return true;
                case "--agent":
                    CleanOldTemp();
                    code = NewLanVnc.AgentHost.Run();
                    return true;
                case "--logon-chat":
                    code = NewLanVnc.LogonChatHost.Run();
                    return true;
                case "--display-receiver":
                    code = RunDisplayReceiver(args);
                    return true;
                case "--h264selftest":
                    code = NewLanVnc.H264SelfTest.Run();
                    return true;
                case "--collab-selftest":
                    code = NewLanVnc.Collab.CollabSelfTest.Run(args.Length > 1 ? args[1] : null);
                    return true;
                case "--appshare-selftest":
                    code = NewLanVnc.AppShare.AppShareSelfTest.Run(args.Length > 1 ? args[1] : null);
                    return true;
                case "--audio-selftest":
                    code = NewLanVnc.Audio.AudioSelfTest.Run(args.Length > 1 ? args[1] : null);
                    return true;
                case "--mcp":
                    {
                        int mcpPort = NewLanVnc.AppShare.AppShareProtocol.DefaultMcpPort;
                        if (args.Length > 1) int.TryParse(args[1], out mcpPort);
                        code = NewLanVnc.AppShare.AppShareMcpStdioBridge.Run(mcpPort);
                        return true;
                    }
                case "--peer":
                    code = NewLanVnc.AppShare.AppSharePeerCli.Run(args);
                    return true;
                case "--assistcheck":
                    // 有效期文案自检：不限期 / 正常 / 已过期（不需要管理员）。
                    {
                        string unlimited = AssistService.ExpiryText(DateTime.MaxValue);
                        bool unlimitedFlag = AssistService.IsUnlimited(DateTime.MaxValue);
                        string expired = AssistService.ExpiryText(DateTime.UtcNow.AddMinutes(-1));
                        string running = AssistService.ExpiryText(DateTime.UtcNow.AddHours(5));
                        bool ok = unlimited == "不限期" && unlimitedFlag
                            && expired == "已到期"
                            && running.StartsWith("剩余", StringComparison.Ordinal);
                        code = ok ? 0 : 1;
                        try
                        {
                            string dir = Path.Combine(Environment.GetFolderPath(
                                Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                            Directory.CreateDirectory(dir);
                            File.WriteAllText(Path.Combine(dir, "assistcheck.txt"),
                                (ok ? "ASSIST_CHECK_OK" : "ASSIST_CHECK_FAIL")
                                + " unlimited=" + unlimited + " flag=" + unlimitedFlag
                                + " expired=" + expired + " running=" + running);
                        }
                        catch (Exception) { }
                        return true;
                    }
                case "--invitecheck":
                    code = UiCheck.RunInviteParse();
                    return true;
                case "--uicheck":
                    code = UiCheck.Run();
                    return true;
                case "--wbcheck":
                    code = UiCheck.RunWorkbench();
                    return true;
                case "--viewercheck":
                    code = UiCheck.RunViewer();
                    return true;
                case "--docshot":
                    // 使用说明文档截图：假数据、浅色主题、只写指定目录，不影响正常使用。
                    code = DocShot.Run(args);
                    return true;
                case "--subshottest":
                    // 副屏区域对话框截图/构造自检（浅色；NLV_DOC_DARK=1 出深色）。
                    code = UiCheck.RunSubscreenShot(args.Length > 1 ? args[1] : null);
                    return true;
                case "--iconcheck":
                    // 自检：把图标集里每个路径都解析一遍（Path 数据写错会在这里暴露）。
                    {
                        string dir = Path.Combine(Environment.GetFolderPath(
                            Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                        Directory.CreateDirectory(dir);
                        NewLanVnc.Log.Init(Path.Combine(dir, "app.log"));
                        int count;
                        string bad = NewLanVnc.Icons.VerifyAll(out count);
                        string line = bad == null ? "ICON_CHECK_OK count=" + count : "ICON_CHECK_FAIL " + bad;
                        try { File.WriteAllText(Path.Combine(dir, "iconcheck.txt"), line); } catch (Exception) { }
                        NewLanVnc.Log.Info(line);
                        code = bad == null ? 0 : 1;
                        return true;
                    }
                case "--uninstall-service":
                    code = UninstallService();
                    return true;
                case "--assist-start":
                    code = AssistStart(args);
                    return true;
                case "--quit":
                    // 通知正在运行的工作台优雅退出（销毁托盘图标，不留幽灵图标）。
                    try
                    {
                        using (EventWaitHandle ev = EventWaitHandle.OpenExisting(WorkbenchWindow.QuitEventName))
                            ev.Set();
                        code = 0;
                    }
                    catch (Exception) { code = 1; }
                    return true;
                case "--assist-extend":
                    // 延长 24 小时：assist.state 在 ProgramData（ACL 仅 SYSTEM/管理员），必须提权。
                    {
                        InitAssistLog("extend");
                        long leftExt = 0;
                        bool okExtend;
                        try { okExtend = NewLanVnc.AssistState.ExtendOnce(out leftExt); }
                        catch (Exception e)
                        {
                            NewLanVnc.Log.Info("assist-extend failed: " + e.Message);
                            okExtend = false;
                        }
                        if (okExtend) AssistService.SyncExtendedInfo(leftExt);
                        AssistService.WriteResult(okExtend ? null : "延长失败：可能已经延长过一次，或服务已停止。");
                        NewLanVnc.Log.Info("assist-extend result=" + okExtend);
                        code = okExtend ? 0 : 1;
                        return true;
                    }
                case "--assist-stop":
                    code = AssistStop();
                    return true;
                case "--migrate":
                    // 维护用：手工触发一次旧数据迁移（正常情况下首次启动 UI 时自动做）。
                    {
                        string dir = Path.Combine(Environment.GetFolderPath(
                            Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                        Directory.CreateDirectory(dir);
                        NewLanVnc.Log.Init(Path.Combine(dir, "app.log"));
                        Migration.RunOnce();
                        code = 0;
                        return true;
                    }
            }

            if (a0 == "--display-test-server" && args.Length >= 3)
            {
                int p;
                if (int.TryParse(args[1], out p))
                {
                    code = NewLanVnc.DisplayTestServer.Run(p, args[2]);
                    return true;
                }
            }

            if (a0 == "--selftest")
            {
                // 两端都有 --selftest：被控端是无参自检，控制端是 <host> <port> <pw> [秒]。
                if (args.Length >= 4)
                {
                    int seconds = 0;
                    if (args.Length >= 5) int.TryParse(args[4], out seconds);
                    NewLanVncViewer.Log.Init();
                    code = NewLanVncViewer.SelfTest.Run(args[1], args[2], args[3], seconds);
                    return true;
                }
                code = NewLanVnc.SelfTest.Run();
                return true;
            }

            // ---------- 控制端角色 ----------
            switch (a0)
            {
                case "--tightselftest":
                    NewLanVncViewer.Log.Init();
                    code = NewLanVncViewer.SelfTest.RunTight();
                    return true;
                case "--cliptest":
                    NewLanVncViewer.Log.Init();
                    code = NewLanVncViewer.SelfTest.RunClip();
                    return true;
                case "--vddselftest":
                    NewLanVncViewer.Log.Init();
                    code = NewLanVncViewer.SelfTest.RunVdd();
                    return true;
                case "--hostengine-test":
                    NewLanVncViewer.Log.Init();
                    code = NewLanVncViewer.HostEngineTest.Run();
                    return true;
                case "--vdd-status":
                    NewLanVncViewer.Log.Init();
                    code = NewLanVncViewer.VddCli.Status();
                    return true;
                case "--vdd-install":
                    NewLanVncViewer.Log.Init();
                    code = NewLanVncViewer.VddCli.Install();
                    return true;
                case "--vdd-reload":
                    NewLanVncViewer.Log.Init();
                    code = NewLanVncViewer.VddCli.Reload();
                    return true;
                case "--vdd-remove":
                    NewLanVncViewer.Log.Init();
                    code = NewLanVncViewer.VddCli.Remove();
                    return true;
                case "--vdd-disable":
                    NewLanVncViewer.Log.Init();
                    code = NewLanVncViewer.VddCli.Disable();
                    return true;
                case "--dxgi-test":
                    {
                        NewLanVncViewer.Log.Init();
                        int sec = 10;
                        if (args.Length >= 2) int.TryParse(args[1], out sec);
                        code = NewLanVncViewer.DxgiCaptureTest.Run(sec);
                        return true;
                    }
            }

            if (a0 == "--display-test-client" && args.Length >= 7)
            {
                int port, x, y, w, h;
                if (int.TryParse(args[1], out port) && int.TryParse(args[3], out x) &&
                    int.TryParse(args[4], out y) && int.TryParse(args[5], out w) &&
                    int.TryParse(args[6], out h))
                {
                    NewLanVncViewer.Log.Init();
                    code = NewLanVncViewer.DisplayTestClient.Run(port, args[2], x, y, w, h);
                    return true;
                }
            }

            if (a0 == "--vdd-dpitest" && args.Length >= 4)
            {
                int w, h, p;
                if (int.TryParse(args[1], out w) && int.TryParse(args[2], out h) &&
                    int.TryParse(args[3], out p))
                {
                    NewLanVncViewer.Log.Init();
                    code = NewLanVncViewer.VddDpiTest.Run(w, h, p);
                    return true;
                }
            }

            if (a0 == "--extension-test" && args.Length >= 4)
            {
                int port, sec = 10;
                if (int.TryParse(args[2], out port))
                {
                    if (args.Length >= 5) int.TryParse(args[4], out sec);
                    NewLanVncViewer.Log.Init();
                    code = NewLanVncViewer.ExtensionTest.Run(args[1], port, args[3], sec);
                    return true;
                }
            }

            if (a0 == "--vdd-place" && args.Length >= 3)
            {
                int w, h;
                if (int.TryParse(args[1], out w) && int.TryParse(args[2], out h))
                {
                    NewLanVncViewer.Log.Init();
                    code = NewLanVncViewer.VddCli.Place(w, h);
                    return true;
                }
            }

            if (a0 == "--vdd-watchdog" && args.Length >= 2)
            {
                int pid;
                if (int.TryParse(args[1], out pid))
                {
                    NewLanVncViewer.Log.Init();
                    code = NewLanVncViewer.VddCli.Watchdog(pid);
                    return true;
                }
            }

            // --connect 不结束：只是记下地址，继续走 UI（由启动器直接打开控制端主页）。
            if (a0 == "--connect" && args.Length >= 2)
            {
                NewLanVncViewer.Program.StartupAddress = args[1];
                return false;
            }

            return false;
        }

        // ------------------------------------------------------------------
        // UI 进程（普通权限）
        // ------------------------------------------------------------------
        static int RunUi()
        {
            // 方案 B：界面始终普通权限（Explorer 拖文件进来才能用 OLE 拖放；配置也不会
            // 落到管理员账户目录）。只有「启动/停止协助」「延长」「卸载服务」拉提权子进程。
            string[] raw = Environment.GetCommandLineArgs();
            bool noElevate = Array.IndexOf(raw, "--no-elevate") >= 0;   // 兼容旧参数，无副作用

            // 单实例只保护工作台 UI；命令行角色在上面已经全部返回。
            NewLanVnc.NativeMethods.CreateMutexW(IntPtr.Zero, false, WorkbenchMutexName);
            if (Marshal.GetLastWin32Error() == 183)
            {
                // 已有实例：把 --connect 的地址留给它（W11），再唤起窗口。
                SaveStartupAddressForRunningInstance();
                BringWorkbenchToFront();
                return 0;
            }

            NewLanVncViewer.Log.Init();
            string logDir = Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
            try { Directory.CreateDirectory(logDir); } catch (Exception) { }
            NewLanVnc.Log.Init(Path.Combine(logDir, "app.log"));
            NewLanVnc.CrashDump.Init(logDir);
            NewLanVnc.Log.Info("workbench start (non-elevated)");

            // 旧版控制端的数据（主机列表/证书指纹/缩略图/偏好）搬一次，只在首次启动时做。
            Migration.RunOnce();
            // DN-10: 若上次扩展屏进程异常崩溃未还原 HKCU\Software\NewLanVNC\Engine，启动时自动恢复备份。
            NewLanVncViewer.HostEngine.RecoverCrashedBackupIfNeeded();
            // 只当控制端用时被控端助手不会启动：临时副本也要由工作台自己回收（F11）。
            CleanOldTemp();

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // 反向拖拽会走 ole32.DoDragDrop，先确保当前 STA 线程已初始化 OLE。
            try { Application.OleRequired(); } catch (Exception) { }

            // 统一主题：读偏好（跟随系统 / 浅色 / 深色）并订阅系统主题变化。
            NewLanVnc.Theme.Install();

            // 远程控制窗里的"本机正在被 N 人查看"（合二为一后才有的信息）。
            NewLanVncViewer.ViewerWindow.LocalViewersProvider = delegate
            {
                try
                {
                    AssistService.Status st = AssistService.Read();
                    return st.Running ? st.Viewers : 0;
                }
                catch (Exception) { return 0; }
            };

            System.Windows.Application app = new System.Windows.Application();
            app.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
            app.DispatcherUnhandledException += delegate(object s,
                System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
            {
                NewLanVnc.Log.Info("UI exception: " + e.Exception);
                NewLanVnc.CrashDump.WriteCurrent("app");
                e.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                NewLanVnc.Log.Info("appdomain exception: " + e.ExceptionObject);
                NewLanVnc.CrashDump.WriteCurrent("app");
            };
            TaskScheduler.UnobservedTaskException += delegate(object s, UnobservedTaskExceptionEventArgs e)
            {
                NewLanVnc.Log.Info("task exception: " + e.Exception);
                e.SetObserved();
            };
            NewLanVnc.UiDispatcher.SetPoster(delegate(Action a)
            {
                try { app.Dispatcher.BeginInvoke(a); } catch (Exception) { }
            });

            try
            {
                WorkbenchWindow workbench = new WorkbenchWindow();
                try { TrayIcon.Attach(workbench); }
                catch (Exception te) { NewLanVnc.Log.Info("tray attach failed: " + te); }
                // 启动时静默清扫可能由重启/强杀残留的无主 MttVDD 幽灵副屏（受 VddLease 排他锁保护，不误伤活跃会话）
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { Thread.Sleep(1000); NewLanVncViewer.VddController.CleanupOrphanedDisplay(); }
                    catch (Exception) { }
                });
                NewLanVnc.Log.Info("workbench showing");
                app.Run(workbench);
                NewLanVnc.Log.Info("workbench exited normally");
                return 0;
            }
            catch (Exception e)
            {
                NewLanVnc.Log.Info("workbench fatal: " + e);
                NewLanVnc.CrashDump.WriteCurrent("app");
                return 1;
            }
        }

        /// <summary>
        /// 第二实例带 --connect 启动时，把地址写进文件交给已运行的工作台。
        /// 工作台没有跨进程消息通道，这个文件在下次 ShowFromTray 时被读取并删除。
        /// </summary>
        static void SaveStartupAddressForRunningInstance()
        {
            string addr = NewLanVncViewer.Program.StartupAddress;
            if (string.IsNullOrEmpty(addr)) return;
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "pending-connect.txt"), addr, Encoding.UTF8);
                NewLanVnc.Log.Info("startup address queued for running instance: " + addr);
            }
            catch (Exception e) { NewLanVnc.Log.Info("queue startup address: " + e.Message); }
        }

        static void BringWorkbenchToFront()
        {
            try
            {
                using (EventWaitHandle ev = EventWaitHandle.OpenExisting(WorkbenchShowEvent))
                {
                    ev.Set();
                    return;
                }
            }
            catch (Exception) { }

            IntPtr hwnd = FindWindowByTitlePrefix(WorkbenchWindow.TitleText);
            if (hwnd == IntPtr.Zero) return;
            uint msg = NewLanVnc.NativeMethods.RegisterWindowMessageW(WorkbenchShowMessage);
            if (msg != 0) NewLanVnc.NativeMethods.PostMessageW(hwnd, msg, IntPtr.Zero, IntPtr.Zero);
            NewLanVnc.NativeMethods.ShowWindow(hwnd, NewLanVnc.NativeMethods.SW_RESTORE);
            NewLanVnc.NativeMethods.SetForegroundWindow(hwnd);
        }

        static bool IsOwnProcessWindow(IntPtr h, string selfPath)
        {
            if (h == IntPtr.Zero) return false;
            if (string.IsNullOrEmpty(selfPath)) return true;
            uint pid;
            NewLanVnc.NativeMethods.GetWindowThreadProcessId(h, out pid);
            if (pid == 0) return false;
            string path = NewLanVnc.NetInfo.ProcessImagePath((int)pid);
            // UI-14: 必须精确核对进程路径；读不到路径或路径不匹配一律拒绝，避免同名文件夹/文档窗截胡唤起。
            return !string.IsNullOrEmpty(path) &&
                string.Equals(path, selfPath, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>按标题前缀找窗口，并用进程路径校验避免误激活同前缀的其它程序。</summary>
        internal static IntPtr FindWindowByTitlePrefix(string title)
        {
            string self = "";
            try { self = typeof(EntryMain).Assembly.Location; } catch (Exception) { }
            IntPtr exact = NewLanVnc.NativeMethods.FindWindowW(null, title);
            if (exact != IntPtr.Zero && IsOwnProcessWindow(exact, self)) return exact;
            IntPtr found = IntPtr.Zero;
            NewLanVnc.NativeMethods.EnumWindowsProc cb = delegate(IntPtr h, IntPtr p)
            {
                int n = NewLanVnc.NativeMethods.GetWindowTextLengthW(h);
                if (n <= 0 || n > 512) return true;
                StringBuilder sb = new StringBuilder(n + 1);
                NewLanVnc.NativeMethods.GetWindowTextW(h, sb, sb.Capacity);
                if (!sb.ToString().StartsWith(title, StringComparison.Ordinal)) return true;
                if (!IsOwnProcessWindow(h, self)) return true;
                found = h;
                return false;
            };
            NewLanVnc.NativeMethods.EnumWindows(cb, IntPtr.Zero);
            GC.KeepAlive(cb);
            return found;
        }

        // ------------------------------------------------------------------
        // 方案 B：敏感动作只在提权子进程里做
        // ------------------------------------------------------------------
        static int AssistStart(string[] args)
        {
            InitAssistLog("start");
            int port = 0, hours = 168;
            if (args.Length >= 2) int.TryParse(args[1], out port);
            if (args.Length >= 3) int.TryParse(args[2], out hours);
            if (port <= 0) { try { port = NewLanVnc.RegStore.ReadServicePort(); } catch (Exception) { } }
            if (port <= 0) { try { port = NewLanVnc.RegStore.ReadPort(); } catch (Exception) { } }
            if (port <= 0) port = 16000;
            // 0 = 不限期（AssistState.Begin 用 <=0 表示 unlimited）；负数/超范围才回退默认。
            if (hours < 0 || hours > 8760) hours = 168;

            string error = AssistService.Start(port, hours);
            NewLanVnc.Log.Info("assist-start port=" + port + " hours=" + hours + " result=" + (error ?? "ok"));
            AssistService.WriteResult(error);
            return error == null ? 0 : 1;
        }

        static int AssistStop()
        {
            InitAssistLog("stop");
            string error = AssistService.Stop();
            NewLanVnc.Log.Info("assist-stop result=" + (error ?? "ok"));
            AssistService.WriteResult(error);
            return error == null ? 0 : 1;
        }

        /// <summary>提权子进程的日志：没有它，提权后的失败在普通权限界面里无从追查。</summary>
        static void InitAssistLog(string role)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                Directory.CreateDirectory(dir);
                NewLanVnc.Log.Init(Path.Combine(dir, "assist.log"));
                NewLanVnc.Log.Info("assist role=" + role + " admin=" + NewLanVnc.Program.IsAdmin());
            }
            catch (Exception) { }
        }

        // ------------------------------------------------------------------
        // 被控端原有个体角色（从原 Program.cs 搬过来，行为不变）
        // ------------------------------------------------------------------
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
                NewLanVnc.Log.Init(Path.Combine(logDir, "display-receiver.log"));
                NewLanVnc.Log.Info(string.Format("display receiver start host={0} port={1} view={2},{3} {4}x{5}",
                    host, port, x, y, w, h));
                System.Windows.Application app = new System.Windows.Application();
                app.ShutdownMode = System.Windows.ShutdownMode.OnMainWindowClose;
                app.Run(new NewLanVnc.DisplayReceiverWindow(host, port, password, x, y, w, h, false, 0, false));
                return 0;
            }
            catch (Exception e)
            {
                try { NewLanVnc.Log.Info("display receiver failed: " + e); } catch (Exception) { }
                return 1;
            }
        }

        static int UninstallService()
        {
            string error = NewLanVnc.ServiceInstaller.Uninstall();
            MessageBox.Show(error == null ? "服务已移除。" : "移除失败：\r\n" + error,
                "SpanScreen 服务", MessageBoxButtons.OK,
                error == null ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            return error == null ? 0 : 1;
        }

        /// <summary>清理 3 天前的拖拽/剪贴板临时文件（两端原来的两份实现合并成一份）。</summary>
        static void CleanOldTemp()
        {
            try
            {
                DateTime limit = DateTime.Now.AddDays(-3);
                string tmp = Path.GetTempPath();
                string[] roots = { Path.Combine(tmp, "NewLanVncPull"),
                                   Path.Combine(tmp, "NewLanVncClip"),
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
    }
}
