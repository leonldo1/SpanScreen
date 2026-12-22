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
            // AG-09: 优先打开由 SYSTEM 服务预建的跨会话 Global\ 退出事件（只读 Synchronize），
            // 确保 Session 0 停服/改密可立即唤醒用户会话助手退出；非服务直启时回退 Local\ 事件。
            try
            {
                ExitEvent = EventWaitHandle.OpenExisting(
                    AgentLauncher.GlobalExitEventName(session),
                    System.Security.AccessControl.EventWaitHandleRights.Synchronize);
            }
            catch (Exception)
            {
                try
                {
                    ExitEvent = new EventWaitHandle(false, EventResetMode.ManualReset,
                        AgentLauncher.LocalExitEventName(session));
                }
                catch (Exception) { }
            }
            IntPtr mutex = NativeMethods.CreateMutexW(IntPtr.Zero, false, "Local\\VncAssistAgent_" + session);
            if (Marshal.GetLastWin32Error() == 183) return 0;

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // UI-09: 服务会话助手同样会弹出聊天窗与扩展屏接收窗，必须加载用户主题偏好并监听系统深浅色切换。
            Theme.Install();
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
        readonly Collab.CollabHub collab;
        readonly AppShare.AppShareHub appShare;
        readonly Audio.AudioHostHub audio;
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
            collab = new Collab.CollabHub();
            appShare = new AppShare.AppShareHub();
            appShare.EnsureMcp(true);
            audio = new Audio.AudioHostHub();
            // P2-52: 若会话助手是在锁屏/安全桌面下按需拉起的，启动时立即同步锁屏态，不漏掉初始锁屏保护
            try
            {
                if (LogonChatLauncher.IsSecureDesktopSession(Process.GetCurrentProcess().SessionId))
                    audio.SetSessionLocked(true);
            }
            catch (Exception) { }
            // 重启或异常退出后若系统自动挂回了无主的 MttVDD 幽灵副屏，静默清扫。
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { Thread.Sleep(1200); NewLanVncViewer.VddController.CleanupOrphanedDisplay(); }
                catch (Exception) { }
            });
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

            // AG-20: 先启动本地监听线程再异步查状态，避免冷启动时 RefreshStatus 阻塞拖慢首次接流。
            listenThread = new Thread(ListenLoop);
            listenThread.IsBackground = true;
            listenThread.Start();

            // 剩余时间从服务端查（环境变量在进程启动后固化，不能反映「延长」）。
            statusTimer = new System.Windows.Forms.Timer();
            statusTimer.Interval = 60000;
            statusTimer.Tick += delegate { RefreshStatus(); };
            statusTimer.Start();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string resp = ControlQuery("STATUS");
                try { sync.BeginInvoke((Action)delegate { ApplyStatusResponse(resp); }); }
                catch (Exception) { }
            });

            Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;

            clipTimer = new System.Windows.Forms.Timer();
            clipTimer.Interval = 500;
            clipTimer.Tick += delegate { clip.Poll(); };
            clipTimer.Start();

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

        /// <summary>向服务查询本机控制通道（回环 + 双向 HMAC，AG-01 先验服务端证明再发命令）。失败返回 null。</summary>
        static string ControlQuery(string cmd)
        {
            try
            {
                string token = AgentHost.AgentToken;
                if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(cmd)) return null;
                using (TcpClient c = new TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect(IPAddress.Loopback, AssistControl.Port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(1500) || !c.Connected) return null;
                    c.EndConnect(ar);
                    c.NoDelay = true;
                    c.ReceiveTimeout = 2000;
                    c.SendTimeout = 2000;
                    using (NetworkStream s = c.GetStream())
                    {
                        byte[] clientNonce = AgentAuth.NewNonce();
                        s.Write(clientNonce, 0, clientNonce.Length);
                        s.Flush();

                        byte[] serverNonce = new byte[AgentAuth.NonceSize];
                        AgentAuth.ReadExact(s, serverNonce, serverNonce.Length);
                        byte[] serverProof = new byte[AgentAuth.ProofSize];
                        AgentAuth.ReadExact(s, serverProof, serverProof.Length);
                        if (!AgentAuth.Equal(serverProof, AgentAuth.Proof(token, "ctrl-server", serverNonce, clientNonce)))
                        {
                            Log.Info("assist control client: bad server proof");
                            return null;
                        }

                        byte[] clientProof = AgentAuth.Proof(token, "ctrl-client", serverNonce, clientNonce);
                        byte[] cmdBytes = Encoding.UTF8.GetBytes(cmd);
                        if (cmdBytes.Length > 256) return null;
                        s.Write(clientProof, 0, clientProof.Length);
                        s.WriteByte((byte)(cmdBytes.Length >> 8));
                        s.WriteByte((byte)cmdBytes.Length);
                        s.Write(cmdBytes, 0, cmdBytes.Length);
                        s.Flush();

                        byte[] lenBuf = new byte[2];
                        AgentAuth.ReadExact(s, lenBuf, 2);
                        int respLen = (lenBuf[0] << 8) | lenBuf[1];
                        if (respLen < 0 || respLen > 4096) return null;
                        if (respLen == 0) return "";
                        byte[] respBytes = new byte[respLen];
                        AgentAuth.ReadExact(s, respBytes, respLen);
                        return Encoding.UTF8.GetString(respBytes);
                    }
                }
            }
            catch (Exception) { return null; }
        }

        /// <summary>托盘显示剩余时间；到期前 10 分钟提示一次。查不到就退回默认文案。</summary>
        int statusFails;

        void RefreshStatus()
        {
            ApplyStatusResponse(ControlQuery("STATUS"));
        }

        void ApplyStatusResponse(string resp)
        {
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

        static bool TryParseRemaining(string resp, out long remain)
        {
            remain = 0;
            if (string.IsNullOrEmpty(resp)) return false;
            int idx = resp.IndexOf("remaining=", StringComparison.Ordinal);
            if (idx < 0) return false;
            return long.TryParse(resp.Substring(idx + "remaining=".Length).Trim(), out remain);
        }

        /// <summary>延长 24 小时（整个会话只允许一次），成功后刷新托盘倒计时。</summary>
        void ExtendAssist()
        {
            string resp = ControlQuery("EXTEND");
            if (resp != null && resp.StartsWith("ok"))
            {
                warnedExpiry = false;   // 延长后重新具备"到期前 10 分钟"提醒能力
                // UI-15: 同步刷新当前用户工作台的本地 assist-info 到期时间，避免主界面倒计时停滞
                try
                {
                    long remSec;
                    if (TryParseRemaining(resp, out remSec) && remSec > 0)
                        NewLanVnc.Entry.AssistService.SyncExtendedInfo(remSec);
                }
                catch (Exception) { }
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
                // VS-04: 托盘停服时同步清掉当前用户 HKCU 中的三类免弹窗授权
                try { DisplayConsent.ClearAllAssistConsents(); } catch (Exception) { }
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
                        // VN-03: v6 多功能并发（看屏+聊天+剪贴板+扩展屏+协同3路+应用共享2路+闪断重连）需要更高配额
                        if (Interlocked.Increment(ref activeClients) > 32)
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
                // N01-1: 聊天通道对端弹出 25 秒高危确认窗期间读线程暂停，写超时须大于确认时限（45s）
                client.SendTimeout = type == 1 ? 45000 : 60000;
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
                else if (type == Collab.CollabProtocol.AgentChannelCtrl)
                {
                    client.SendTimeout = 0;
                    collab.HandleControl(s);
                }
                else if (type == Collab.CollabProtocol.AgentChannelVidAb)
                {
                    client.SendTimeout = 0;
                    collab.HandleVideoStream(s, true);
                }
                else if (type == Collab.CollabProtocol.AgentChannelVidBa)
                {
                    client.SendTimeout = 0;
                    collab.HandleVideoStream(s, false);
                }
                else if (type == AppShare.AppShareProtocol.AgentChannelCtrl)
                {
                    client.SendTimeout = 0;
                    appShare.HandleControl(s);
                }
                else if (type == AppShare.AppShareProtocol.AgentChannelVid)
                {
                    client.SendTimeout = 0;
                    appShare.HandleVideo(s);
                }
                else if (type == Audio.AudioProtocol.AgentChannel)
                {
                    client.SendTimeout = 0;
                    audio.Handle(s);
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
                try { if (collab != null) collab.StopAll(); } catch (Exception) { }
                try { if (appShare != null) appShare.StopAll(); } catch (Exception) { }
                // P2-52: 锁屏后置位音频锁屏挂起态并立即停音，防止远端重连绕过 StopAll 继续窃听
                try { if (audio != null) audio.SetSessionLocked(true); } catch (Exception) { }
                return;
            }
            if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock)
            {
                // CA-17: 解锁恢复本地 16099 HTTP MCP 监听；解除音频锁屏挂起态；同时清扫无主 MttVDD 幽灵副屏
                try { if (audio != null) audio.SetSessionLocked(false); } catch (Exception) { }
                try { if (appShare != null) appShare.EnsureMcp(true); } catch (Exception) { }
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { Thread.Sleep(1500); NewLanVncViewer.VddController.CleanupOrphanedDisplay(); }
                    catch (Exception) { }
                });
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
            try { if (collab != null) collab.StopAll(); } catch (Exception) { }
            try { if (appShare != null) appShare.StopAll(); } catch (Exception) { }
            try { if (audio != null) audio.StopAll(); } catch (Exception) { }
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
