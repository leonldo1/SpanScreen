using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace NewLanVnc
{
    /// <summary>
    /// 服务模式下的用户会话助手：运行在已登录用户桌面，
    /// 通过回环端口接收服务端转发的聊天/剪贴板明文流（连接前必须出示安装级令牌）。
    /// </summary>
    internal static class AgentHost
    {
        internal static string AgentToken;
        internal static EventWaitHandle ExitEvent;

        public static int Run()
        {
            if (!ServiceInstaller.IsInstalled) return 0;
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                Directory.CreateDirectory(dir);
                Log.Init(Path.Combine(dir, "agent.log"));
            }
            catch (Exception) { }
            AgentToken = Environment.GetEnvironmentVariable("NEWLANVNC_AGENT_TOKEN");
            // 服务模式：授权状态以 HKLM 为准（管理员界面写入），避免普通用户 AgentHost 读不到管理员 HKCU。
            DisplayConsent.UseMachineScope = true;
            // 令牌只留在内存；清掉环境变量，避免后续由助手启动的浏览器/资源管理器继承。
            Environment.SetEnvironmentVariable("NEWLANVNC_AGENT_TOKEN", null);
            if (string.IsNullOrEmpty(AgentToken))
            {
                Log.Info("agent: missing token, exit");
                return 0;
            }
            int session = Process.GetCurrentProcess().SessionId;
            try
            {
                ExitEvent = new EventWaitHandle(false, EventResetMode.ManualReset,
                    "Local\\NewLanVncAgentExit_" + session);
            }
            catch (Exception) { }
            IntPtr mutex = NativeMethods.CreateMutexW(IntPtr.Zero, false, "Local\\VncAssistAgent_" + session);
            if (Marshal.GetLastWin32Error() == 183) return 0;

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (AgentContext context = new AgentContext())
            {
                Application.Run(context);
            }
            return 0;
        }
    }

    /// <summary>
    /// 监听 TaskbarCreated：explorer 崩溃/重启后 NotifyIcon 会失效，
    /// 收到该消息时重新挂一次图标（否则要等用户重新登录才恢复）。
    /// </summary>
    internal sealed class TaskbarHook : NativeWindow
    {
        readonly uint msg;
        readonly Action onCreated;

        public TaskbarHook(Action onCreated)
        {
            this.onCreated = onCreated;
            msg = NativeMethods.RegisterWindowMessageW("TaskbarCreated");
            CreateParams cp = new CreateParams();
            cp.Caption = "NewLanVncTaskbarHook";
            cp.Style = 0;
            cp.ExStyle = 0;
            cp.X = -100;
            cp.Y = -100;
            cp.Width = 0;
            cp.Height = 0;
            // 不能用 HWND_MESSAGE(-3)：message-only 窗口收不到 HWND_BROADCAST，
            // 而 explorer 重启时正是广播 TaskbarCreated。
            // 顶层窗口 + 不带 WS_VISIBLE 同样不可见、不上任务栏，且能收到广播。
            cp.Parent = IntPtr.Zero;
            CreateHandle(cp);
        }

        protected override void WndProc(ref Message m)
        {
            if (msg != 0 && m.Msg == (int)msg)
            {
                try { if (onCreated != null) onCreated(); } catch (Exception) { }
            }
            base.WndProc(ref m);
        }
    }

    internal sealed class AgentContext : ApplicationContext
    {
        readonly Control sync;
        readonly ChatHub chat;
        readonly ClipboardHub clip;
        readonly DisplayHub display;
        readonly System.Windows.Forms.Timer clipTimer;
        readonly System.Windows.Forms.Timer statusTimer;
        readonly NotifyIcon tray;
        readonly TaskbarHook taskbarHook;
        bool warnedExpiry;
        readonly Thread listenThread;
        readonly string receiveDir;
        TcpListener listener;
        volatile bool running = true;
        int activeClients;

        public static int AgentPort
        {
            get { return ServicePaths.AgentPortBase + Process.GetCurrentProcess().SessionId; }
        }

        public AgentContext()
        {
            sync = new Control();
            IntPtr forceHandle = sync.Handle;
            // 非 UI 层（ChatHub/ClipboardHub）统一通过 UiDispatcher 回到这个 WinForms 消息循环。
            UiDispatcher.SetPoster(delegate(Action a)
            {
                try { sync.BeginInvoke(a); } catch (Exception) { }
            });

            receiveDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LAN-VNC接收");
            chat = new ChatHub(receiveDir);
            clip = new ClipboardHub();
            display = new DisplayHub();
            chat.FileReceived += delegate(string name, string path)
            {
                try
                {
                    if (tray != null)
                        tray.ShowBalloonTip(4000, "文件已接收", name + "\r\n" + path, ToolTipIcon.Info);
                }
                catch (Exception) { }
            };

            tray = new NotifyIcon();
            tray.Icon = SystemIcons.Application;
            tray.Text = "SpanScreen 会话助手";
            tray.Visible = true;
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("打开主界面", null, delegate { OpenMainUi(); });
            menu.Items.Add("打开 LAN-VNC接收", null, delegate { OpenReceiveFolder(); });
            menu.Items.Add("延长 24 小时", null, delegate { ExtendAssist(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("停止协助", null, delegate { StopAssist(); });
            menu.Items.Add("退出会话助手", null, delegate { ExitThread(); });
            tray.ContextMenuStrip = menu;

            // explorer 重启后重建图标
            taskbarHook = new TaskbarHook(delegate
            {
                try { tray.Visible = false; tray.Visible = true; } catch (Exception) { }
            });

            // 剩余时间从服务端查（环境变量在进程启动后固化，不能反映「延长」）。
            statusTimer = new System.Windows.Forms.Timer();
            statusTimer.Interval = 60000;
            statusTimer.Tick += delegate { RefreshStatus(); };
            statusTimer.Start();
            RefreshStatus();

            Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;

            clipTimer = new System.Windows.Forms.Timer();
            clipTimer.Interval = 500;
            clipTimer.Tick += delegate { clip.Poll(); };
            clipTimer.Start();

            listenThread = new Thread(ListenLoop);
            listenThread.IsBackground = true;
            listenThread.Start();

            Thread exitWatch = new Thread(delegate()
            {
                try
                {
                    if (AgentHost.ExitEvent != null && AgentHost.ExitEvent.WaitOne())
                    {
                        try { sync.BeginInvoke((Action)ExitThread); } catch (Exception) { }
                    }
                }
                catch (Exception) { }
            });
            exitWatch.IsBackground = true;
            exitWatch.Start();
        }

        void OpenReceiveFolder()
        {
            try
            {
                Directory.CreateDirectory(receiveDir);
                ShellLauncher.OpenFolder(receiveDir);
            }
            catch (Exception) { }
        }

        void OpenMainUi()
        {
            try { ShellLauncher.OpenFile(Application.ExecutablePath); } catch (Exception) { }
        }

        /// <summary>向服务查询本机控制通道（回环 + Agent 令牌）。失败返回 null。</summary>
        static string ControlQuery(string cmd)
        {
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect(IPAddress.Loopback, AssistControl.Port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(1500) || !c.Connected) return null;
                    c.ReceiveTimeout = 2000;
                    using (NetworkStream s = c.GetStream())
                    using (StreamWriter w = new StreamWriter(s, new UTF8Encoding(false)) { AutoFlush = true })
                    using (StreamReader r = new StreamReader(s, Encoding.UTF8))
                    {
                        w.WriteLine(AgentHost.AgentToken + " " + cmd);
                        return r.ReadLine();
                    }
                }
            }
            catch (Exception) { return null; }
        }

        /// <summary>托盘显示剩余时间；到期前 10 分钟提示一次。查不到就退回默认文案。</summary>
        int statusFails;

        void RefreshStatus()
        {
            string resp = ControlQuery("STATUS");
            if (resp == null || !resp.StartsWith("ok"))
            {
                // 连续两次查不到（约 2 分钟）说明服务已停：助手必须退出，不能残留托盘。
                if (++statusFails >= 2)
                {
                    tray.Text = "SpanScreen：协助已结束";
                    try { sync.BeginInvoke((Action)ExitThread); } catch (Exception) { }
                }
                else
                {
                    tray.Text = "SpanScreen 会话助手";
                }
                return;
            }
            statusFails = 0;
            if (resp.IndexOf("unlimited=1", StringComparison.Ordinal) >= 0)
            {
                tray.Text = "SpanScreen 正在协助（不限期）";
                return;
            }
            long remain = 0;
            int i = resp.IndexOf("remaining=", StringComparison.Ordinal);
            if (i >= 0)
                long.TryParse(resp.Substring(i + "remaining=".Length).Trim(), out remain);
            if (remain <= 0)
            {
                tray.Text = "SpanScreen：协助已到期";
                try { sync.BeginInvoke((Action)ExitThread); } catch (Exception) { }
                return;
            }
            long hours = remain / 3600;
            long mins = (remain % 3600) / 60;
            tray.Text = "SpanScreen 正在协助（剩余 " + hours + "小时" + mins + "分）";
            if (remain <= 600 && !warnedExpiry)
            {
                warnedExpiry = true;
                try
                {
                    tray.ShowBalloonTip(6000, "远程协助即将到期",
                        "约 10 分钟后自动停止。如需继续，请在本机重新启动协助。", ToolTipIcon.Warning);
                }
                catch (Exception) { }
            }
        }

        /// <summary>延长 24 小时（整个会话只允许一次），成功后刷新托盘倒计时。</summary>
        void ExtendAssist()
        {
            string resp = ControlQuery("EXTEND");
            if (resp != null && resp.StartsWith("ok"))
            {
                warnedExpiry = false;   // 延长后重新具备"到期前 10 分钟"提醒能力
                MessageBox.Show("已延长 24 小时（本次会话仅可延长一次）。", "延长成功",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                RefreshStatus();
            }
            else
            {
                MessageBox.Show("延长失败：可能已经延长过一次，或服务已停止。", "延长失败",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>本机任何登录用户都可以立即停止协助（隐私优先），服务端会记审计。</summary>
        void StopAssist()
        {
            if (MessageBox.Show("确定停止远程协助？\r\n停止后对方立即断开，需要本机重新启动协助。",
                "停止远程协助", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            string resp = ControlQuery("STOP");
            if (resp != null && resp.StartsWith("ok"))
            {
                try { tray.ShowBalloonTip(3000, "已停止协助", "远程连接已断开。", ToolTipIcon.Info); } catch (Exception) { }
                Thread.Sleep(800);
                ExitThread();
            }
            else
            {
                MessageBox.Show("请求未被接受（服务可能已停止或令牌失效）。", "停止失败",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        void ListenLoop()
        {
            while (running)
            {
                try
                {
                    listener = new TcpListener(IPAddress.Loopback, AgentPort);
                    listener.ExclusiveAddressUse = true;
                    listener.Start();
                    while (running)
                    {
                        TcpClient client = listener.AcceptTcpClient();
                        if (Interlocked.Increment(ref activeClients) > 4)
                        {
                            Interlocked.Decrement(ref activeClients);
                            try { client.Close(); } catch (Exception) { }
                            continue;
                        }
                        Thread t = new Thread(delegate()
                        {
                            try { HandleClient(client); }
                            finally { Interlocked.Decrement(ref activeClients); }
                        });
                        t.IsBackground = true;
                        t.Start();
                    }
                }
                catch (Exception)
                {
                    try { if (listener != null) listener.Stop(); } catch (Exception) { }
                    listener = null;
                    Thread.Sleep(1000);
                }
            }
        }

        void HandleClient(TcpClient client)
        {
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                NetworkStream s = client.GetStream();
                string token = AgentHost.AgentToken;
                if (string.IsNullOrEmpty(token)) return;

                // 先由助手发 nonce；网关回 nonce + 客户端证明；助手验过后回服务端证明。
                byte[] serverNonce = AgentAuth.NewNonce();
                s.Write(serverNonce, 0, serverNonce.Length);
                s.Flush();
                byte[] clientNonce = new byte[AgentAuth.NonceSize];
                AgentAuth.ReadExact(s, clientNonce, clientNonce.Length);
                byte[] proof = new byte[AgentAuth.ProofSize];
                AgentAuth.ReadExact(s, proof, proof.Length);
                if (!AgentAuth.Equal(proof,
                    AgentAuth.Proof(token, "client", serverNonce, clientNonce)))
                {
                    Log.Info("agent: bad client proof");
                    return;
                }
                byte[] serverProof = AgentAuth.Proof(token, "server", serverNonce, clientNonce);
                s.Write(serverProof, 0, serverProof.Length);
                s.Flush();
                Log.Info("agent auth: ok");

                int type = s.ReadByte();
                client.ReceiveTimeout = 0;
                // 聊天发送在用户会话 UI 线程同步写（点「发送」直接写 socket），必须有写超时兜底，
                // 否则对端"活着但不读"会冻住被控端界面；剪贴板走后台队列，给更宽的上限。
                client.SendTimeout = type == 1 ? 10000 : 60000;
                if (type == 1)
                {
                    chat.Handle(s);
                }
                else if (type == 2)
                {
                    ClipboardChannel.Handle(s, clip);
                }
                else if (type == 3)
                {
                    display.Handle(s);
                }
            }
            catch (Exception) { }
            finally
            {
                try { client.Close(); } catch (Exception) { }
            }
        }

        void OnSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
        {
            if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock)
            {
                try { if (display != null) display.StopAll(); } catch (Exception) { }
                return;
            }
            if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLogoff ||
                e.Reason == Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect ||
                e.Reason == Microsoft.Win32.SessionSwitchReason.RemoteDisconnect)
            {
                try { Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch; } catch (Exception) { }
                ExitThread();
            }
        }

        protected override void ExitThreadCore()
        {
            running = false;
            try { if (display != null) display.StopAll(); } catch (Exception) { }
            try { chat.CloseUi(); } catch (Exception) { }
            UiDispatcher.SetPoster(null);
            try { Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch; } catch (Exception) { }
            try { if (listener != null) listener.Stop(); } catch (Exception) { }
            try { if (AgentHost.ExitEvent != null) AgentHost.ExitEvent.Dispose(); } catch (Exception) { }
            AgentHost.ExitEvent = null;
            if (clipTimer != null) clipTimer.Stop();
            if (statusTimer != null) statusTimer.Stop();
            if (taskbarHook != null) { try { taskbarHook.DestroyHandle(); } catch (Exception) { } }
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
            try { sync.Dispose(); } catch (Exception) { }
            base.ExitThreadCore();
        }
    }
}
