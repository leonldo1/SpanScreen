using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace NewLanVnc
{
    internal sealed class MainForm : Form
    {
        ServerController c;
        TextBox portBox;
        TextBox infoBox;
        Label status;
        Button btnStart, btnStop, btnPw, btnCopy, btnViewPw;
        CheckBox chkPlain;
        ComboBox cmbLifetime;
        string infoText = "";
        // 必须取 4 段：我们的版本号是 5.1.9.6 这种四段式，ToString(3) 会丢掉最后一位。
        static readonly string AppVersion =
            typeof(MainForm).Assembly.GetName().Version.ToString(4);
        bool closing;
        bool serviceMode;
        bool serviceInstallTried;
        System.Windows.Forms.Timer clipTimer;
        System.Windows.Forms.Timer viewerTimer;
        int viewerCount;
        bool viewerBalloonShown;
        NotifyIcon tray;

        public MainForm()
        {
            serviceMode = !Program.NoElevate && ServiceInstaller.IsInstalled;
            // 标题带版本号：现场截图就能确认跑的是哪一版，不用再查文件属性
            Text = ServerController.Title + " v" + AppVersion;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(640, 380);
            Font = new Font("Microsoft YaHei UI", 9F);

            Label lab = new Label();
            lab.Text = "服务端口：";
            lab.AutoSize = true;
            lab.Location = new Point(12, 15);
            Controls.Add(lab);

            portBox = new TextBox();
            portBox.Location = new Point(80, 12);
            portBox.Width = 60;
            portBox.Text = (serviceMode ? RegStore.ReadServicePort() : RegStore.ReadPort()).ToString();
            portBox.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; CommitPort(); }
            };
            portBox.Leave += delegate { CommitPort(); };
            Controls.Add(portBox);

            btnStart = MakeButton("启动协助", 45);
            btnStart.Click += delegate { StartClick(); };
            btnStop = MakeButton("停止协助", 79);
            btnStop.Click += delegate { StopClick(); };
            btnPw = MakeButton("修改密码", 113);
            btnPw.Click += delegate { ChangePw(); };
            btnCopy = MakeButton("一键复制", 147);
            btnCopy.Click += delegate { Copy(); };
            // 仅查看密码：对方能看屏但不能操作（引擎 PasswordViewOnly），适合投屏/旁观。
            btnViewPw = MakeButton("仅查看密码：未设", 225);
            btnViewPw.Click += delegate { ChangeViewPw(); };

            // 「允许远程 Ctrl+Alt+Del」勾选已移除：恒允许（SasChannel 不再读注册表开关）。

            // 过渡期兼容：允许旧版 RealVNC Viewer 以明文接入（VncAuth）。
            // 默认关；开启后走 16000 单端口分流，仍受 AuthGuard 限速与审计。
            chkPlain = new CheckBox();
            chkPlain.Text = "允许旧版\nViewer 明文接入";
            chkPlain.Location = new Point(12, 262);
            chkPlain.Size = new Size(140, 44);
            chkPlain.AutoSize = false;
            chkPlain.TextAlign = ContentAlignment.MiddleLeft;
            chkPlain.Checked = serviceMode ? RegStore.ReadServiceAllowPlainCompat() : RegStore.ReadAllowPlainCompat();
            chkPlain.Enabled = serviceMode ? Program.IsAdmin() : true;
            chkPlain.CheckedChanged += delegate
            {
                RegStore.WriteAllowPlainCompat(chkPlain.Checked, serviceMode);
                status.Text = chkPlain.Checked
                    ? "已允许旧版 Viewer 明文接入（不加密，仅限可信内网）。"
                    : "已禁止旧版 Viewer 明文接入。";
            };
            Controls.Add(chkPlain);

            // 协助有效期：默认 1 天；「不限期」写 unlimited=1（不能用 expireUtc=0，会被当成损坏）
            cmbLifetime = new ComboBox();
            cmbLifetime.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbLifetime.Items.AddRange(new object[] { "有效期：1 天", "有效期：3 天", "有效期：7 天", "不限期", "自定义…" });
            cmbLifetime.SelectedIndex = 0;
            cmbLifetime.Location = new Point(160, 270);
            cmbLifetime.Size = new Size(130, 24);
            Controls.Add(cmbLifetime);

            infoBox = new TextBox();
            infoBox.Multiline = true;
            infoBox.ReadOnly = true;
            infoBox.ScrollBars = ScrollBars.Vertical;
            infoBox.WordWrap = true;
            infoBox.Location = new Point(160, 12);
            infoBox.Size = new Size(468, 320);
            infoBox.BackColor = SystemColors.Window;
            Controls.Add(infoBox);

            status = new Label();
            status.Text = "待命";
            status.AutoSize = false;
            status.Dock = DockStyle.Bottom;
            status.Height = 26;
            status.TextAlign = ContentAlignment.MiddleLeft;
            Controls.Add(status);

            FormClosing += OnClosing;

            // 服务模式下托盘由会话助手（AgentHost）统一承载，避免右下角出现两个图标；
            // 主窗口仍可由助手的「打开主界面」调起。
            if (!serviceMode)
            {
                tray = new NotifyIcon();
                tray.Icon = SystemIcons.Application;
                tray.Text = "SpanScreen 被控端";
                tray.Visible = true;
                tray.DoubleClick += delegate { Show(); WindowState = FormWindowState.Normal; Activate(); };
                ContextMenuStrip menu = new ContextMenuStrip();
                menu.Items.Add("显示主窗口", null, delegate { Show(); WindowState = FormWindowState.Normal; Activate(); });
                menu.Items.Add("打开接收文件夹", null, delegate { OpenReceiveFolder(); });
                menu.Items.Add("退出", null, delegate { Close(); });
                tray.ContextMenuStrip = menu;
            }

            viewerTimer = new System.Windows.Forms.Timer();
            viewerTimer.Interval = 2000;
            viewerTimer.Tick += delegate { PollViewers(); };
        }

        Button MakeButton(string text, int y)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(12, y);
            b.Size = new Size(130, 28);
            Controls.Add(b);
            return b;
        }

        public void Attach(ServerController controller)
        {
            c = controller;
            c.EventReceived += OnEvent;
            UpdateViewPwButton();
            clipTimer = new System.Windows.Forms.Timer();
            clipTimer.Interval = 500;
            clipTimer.Tick += delegate { c.Clipboard.Poll(); };
            c.Chat.FileReceived += OnChatFileReceived;
        }

        void OnChatFileReceived(string name, string path)
        {
            status.Text = "已接收文件：" + name;
            if (tray != null)
                tray.ShowBalloonTip(5000, "文件已接收", name + "\r\n" + path, ToolTipIcon.Info);
        }

        void OpenReceiveFolder()
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LAN-VNC接收");
                Directory.CreateDirectory(dir);
                ShellLauncher.OpenFolder(dir);
            }
            catch (Exception) { }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // 默认不启动协助，等用户点「启动协助」。
            if (serviceMode)
            {
                // 只有"当前没在协助、也没有有效的 24 小时会话"时才清回手动启动。
                // 无条件改 Manual 会把正在生效的跨重启协助悄悄废掉（打开一次界面就失效）。
                if (!ServiceInstaller.IsRunning && AssistState.LoadValid() == null)
                    ServiceInstaller.EnsureManualStart();
                if (ServiceInstaller.IsRunning)
                {
                    ShowServiceInfo();
                    SetState(ServerState.Running);
                }
                else
                {
                    ShowIdleInfo();
                    SetState(ServerState.Idle);
                }
                return;
            }
            ShowIdleInfo();
            SetState(ServerState.Idle);
        }

        void ShowServiceInfo()
        {
            StringBuilder sb = new StringBuilder();
            foreach (IpInfo ip in NetInfo.ListIpv4()) sb.AppendLine(ip.Ip);
            sb.AppendLine();
            sb.AppendLine("版本：v" + AppVersion);
            sb.AppendLine("协助已开启，把下面的 IP、端口和密码发给协助人。");
            sb.AppendLine(string.Format("服务端口：{0}（TLS 加密，对外唯一端口）。", RegStore.ReadServicePort()));
            string pw = RegStore.ReadServicePassword() ?? RegStore.DefaultPassword;
            sb.AppendLine(string.Format("密码为：{0}。", pw));
            string fp = FormatFp(RegStore.ReadTlsFingerprint(true));
            if (fp.Length > 0) sb.AppendLine("证书指纹（请与对方核对）：" + fp);
            sb.AppendLine("远程可查看登录屏、UAC 安全桌面；远程 Ctrl+Alt+Del 默认允许，可在主界面取消勾选。");
            sb.AppendLine("聊天/剪贴板由当前登录用户的会话助手提供；未登录时暂不可用。");
            sb.AppendLine("协助结束后点「停止协助」。");
            infoText = sb.ToString();
            infoBox.Text = infoText;
            SetState(ServerState.Running);
        }

        void ShowIdleInfo()
        {
            StringBuilder sb = new StringBuilder();
            foreach (IpInfo ip in NetInfo.ListIpv4()) sb.AppendLine(ip.Ip);
            sb.AppendLine();
            sb.AppendLine("点「启动协助」后，把 IP、端口和密码发给协助人。");
            sb.AppendLine("协助人使用「SpanScreen 控制端」连接；远程 Ctrl+Alt+Del 默认允许，如需禁止，在主界面取消勾选。");
            infoText = "";
            infoBox.Text = sb.ToString();
        }

        void OnEvent(string kind, object payload)
        {
            if (kind == "state") SetState((ServerState)payload);
            else if (kind == "started") ShowInfo();
            else if (kind == "stopped")
            {
                infoText = "";
                infoBox.Text = "已停止协助。";
                SetState(ServerState.Idle);
            }
            else if (kind == "failed")
            {
                SetState(ServerState.Idle);
                string msg = (string)payload;
                status.Text = msg;
                infoText = "";
                infoBox.Text = "启动失败：" + msg;
            }
            else if (kind == "password_changed")
            {
                if (infoText.Length > 0) ShowInfo();
                status.Text = "密码已更新。";
            }
            else if (kind == "status") status.Text = (string)payload;
        }

        void SetState(ServerState s)
        {
            bool busy = s == ServerState.Starting || s == ServerState.Stopping;
            btnStart.Enabled = !busy;
            btnStop.Enabled = s == ServerState.Running && !busy;
            btnPw.Enabled = !busy;
            btnCopy.Enabled = infoText.Length > 0 && !busy;
            string[] names = { "待命", "正在启动…", "协助中", "正在停止…" };
            status.Text = names[(int)s];
            if (!serviceMode && s == ServerState.Running)
            {
                if (!clipTimer.Enabled) clipTimer.Start();
            }
            else if (clipTimer.Enabled) clipTimer.Stop();
            if (s == ServerState.Running)
            {
                if (!viewerTimer.Enabled) viewerTimer.Start();
            }
            else
            {
                if (viewerTimer.Enabled) viewerTimer.Stop();
                if (viewerCount != 0) { viewerCount = 0; UpdateViewerUi(); }
            }
        }

        /// <summary>统计已建立的远程连接，显示“正在被远程查看”。</summary>
        void PollViewers()
        {
            if (c == null) return;
            bool running = serviceMode ? ServiceInstaller.IsRunning : c.State == ServerState.Running;
            if (!running)
            {
                viewerTimer.Stop();
                return;
            }
            int port = serviceMode ? RegStore.ReadServicePort() : c.Port;
            // 统计引擎端口而不是对外端口：聊天/剪贴板走独立 TLS 通道，
            // 停在对外端口上会把它们也算成"正在被远程查看"。引擎端口只有 RFB 看屏会话。
            int count = NetInfo.CountEstablished(port + 10);
            if (count == viewerCount) return;
            viewerCount = count;
            UpdateViewerUi();
            if (count > 0 && !viewerBalloonShown)
            {
                viewerBalloonShown = true;
                if (tray != null)
                    tray.ShowBalloonTip(5000, "正在被远程查看", "有远程连接已接入本机屏幕。", ToolTipIcon.Warning);
            }
        }

        void UpdateViewerUi()
        {
            if (viewerCount > 0)
            {
                status.Text = "正在被远程查看（" + viewerCount + " 个连接）";
                if (tray != null) tray.Text = "SpanScreen 被控端 - 正在被远程查看";
            }
            else
            {
                bool running = serviceMode ? ServiceInstaller.IsRunning : c != null && c.State == ServerState.Running;
                if (running) status.Text = "协助中";
                if (tray != null) tray.Text = "SpanScreen 被控端";
            }
        }

        void ShowInfo()
        {
            StringBuilder sb = new StringBuilder();
            foreach (IpInfo ip in NetInfo.ListIpv4()) sb.AppendLine(ip.Ip);
            sb.AppendLine();
            sb.AppendLine("启动远程服务成功！版本：v" + AppVersion);
            sb.AppendLine(string.Format("服务端口：{0}（TLS 加密，对外唯一端口）。", c.Port));
            sb.AppendLine(string.Format("密码为：{0}。", c.Password));
            string fp = FormatFp(RegStore.ReadTlsFingerprint(false));
            if (fp.Length > 0) sb.AppendLine("证书指纹（请与对方核对）：" + fp);
            sb.AppendLine("请将这些信息复制后发送给远程协助你的人。");
            sb.AppendLine("协助人请使用「SpanScreen 控制端」，输入 上面IP:端口 + 密码 连接。");
            sb.AppendLine("新控制端支持加密看屏和聊天传文件；接收的文件保存在 下载\\LAN-VNC接收。");
            sb.AppendLine("当前为普通模式：Ctrl+Alt+Del、切换用户不可用。");
            infoText = sb.ToString();
            infoBox.Text = infoText;
            SetState(ServerState.Running);
        }

        /// <summary>指纹每 2 位一组，方便口头核对。</summary>
        static string FormatFp(string fp)
        {
            if (string.IsNullOrEmpty(fp)) return "";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < fp.Length; i += 2)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(fp.Substring(i, Math.Min(2, fp.Length - i)));
            }
            return sb.ToString();
        }

        /// <summary>下拉选择的有效期（小时）；0 = 不限期。</summary>
        int LifetimeHours()
        {
            switch (cmbLifetime.SelectedIndex)
            {
                case 1: return 72;
                case 2: return 168;
                case 3: return 0;
                case 4:
                    {
                        string s = PromptHours();
                        int h;
                        if (int.TryParse(s, out h) && h > 0) return h;
                        return 24;
                    }
                default: return 24;
            }
        }

        string PromptHours()
        {
            using (Form f = new Form())
            {
                f.Text = "自定义有效期（小时）";
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterParent;
                f.ClientSize = new Size(280, 120);
                f.MinimizeBox = false;
                f.MaximizeBox = false;
                f.ShowInTaskbar = false;
                NumericUpDown n = new NumericUpDown();
                n.Minimum = 1;
                n.Maximum = 8760;   // 最长 1 年
                n.Value = 72;
                n.Location = new Point(24, 24);
                n.Width = 140;
                f.Controls.Add(n);
                Button ok = new Button();
                ok.Text = "确定";
                ok.DialogResult = DialogResult.OK;
                ok.Location = new Point(100, 68);
                ok.Width = 72;
                f.Controls.Add(ok);
                Button cancel = new Button();
                cancel.Text = "取消";
                cancel.DialogResult = DialogResult.Cancel;
                cancel.Location = new Point(184, 68);
                cancel.Width = 72;
                f.Controls.Add(cancel);
                f.AcceptButton = ok;
                f.CancelButton = cancel;
                return f.ShowDialog(this) == DialogResult.OK ? n.Value.ToString() : "";
            }
        }

        int? PortValue()
        {
            int v;
            if (!int.TryParse(portBox.Text.Trim(), out v) || v < 1024 || v > 65525)
            {
                status.Text = "端口需在 1024–65525 之间。";
                portBox.Text = (serviceMode ? RegStore.ReadServicePort() : c.Port).ToString();
                return null;
            }
            return v;
        }

        void CommitPort()
        {
            if (c == null) return;
            int? v = PortValue();
            if (v == null) return;
            if (serviceMode)
            {
                if (ServiceInstaller.IsRunning || ServiceInstaller.EngineRunning ||
                    c.State != ServerState.Idle)
                {
                    portBox.Text = RegStore.ReadServicePort().ToString();
                    status.Text = "请先停止协助再修改端口。";
                    return;
                }
                if (v.Value != RegStore.ReadServicePort())
                {
                    RegStore.WriteServiceSettings(v.Value, v.Value + 10,
                        RegStore.ReadServicePassword() ?? RegStore.DefaultPassword);
                    status.Text = "端口已改为 " + v.Value + "（已保存），下次点「启动协助」生效。";
                }
                return;
            }
            if (c.State == ServerState.Starting || c.State == ServerState.Stopping) return;
            if (v.Value != c.Port) c.ApplyPort(v.Value);
        }

        void StartClick()
        {
            if (c == null) return;
            int? pv = PortValue();
            if (pv == null) return;
            int port = pv.Value;
            if (!CheckPortConflict(port)) return;
            viewerBalloonShown = false;

            if (serviceMode)
            {
                StartServiceAssistance(port);
                return;
            }

            // 第一次启动协助时把系统服务装好（不出现在界面上）；失败则退回普通模式。
            if (!Program.NoElevate && Program.IsAdmin() && !serviceInstallTried)
            {
                serviceInstallTried = true;
                SetState(ServerState.Starting);
                status.Text = "正在启动协助…";
                string pw = RegStore.ReadPassword() ?? RegStore.DefaultPassword;
                Task.Run((Action)delegate
                {
                    string error = ServiceInstaller.Install(port, pw);
                    try
                    {
                        BeginInvoke((Action)delegate
                        {
                            if (error == null)
                            {
                                serviceMode = true;
                                portBox.Text = RegStore.ReadServicePort().ToString();
                                ShowServiceInfo();
                            }
                            else
                            {
                                Log.Info("service install failed, use normal mode: " + error);
                                c.Start(port, null);
                            }
                        });
                    }
                    catch (InvalidOperationException) { }
                });
                return;
            }

            c.Start(port, null);
        }

        /// <summary>启动前检查端口是否被别的程序占用（例如旧版 LAN-VNC）。</summary>
        bool CheckPortConflict(int port)
        {
            int? owner = NetInfo.PortOwnerPid(port);
            if (owner != null)
            {
                string path = NetInfo.ProcessImagePath(owner.Value);
                string who = string.IsNullOrEmpty(path)
                    ? "PID " + owner.Value
                    : path + "（PID " + owner.Value + "）";
                infoText = "";
                infoBox.Text = "端口 " + port + " 已被其他程序占用：\r\n" + who + "\r\n\r\n" +
                    "如果这是旧版 LAN-VNC，请先退出它，或修改上面的端口后再点「启动协助」。";
                status.Text = "端口 " + port + " 已被占用。";
                return false;
            }
            int enginePort = port + 10;
            int? engineOwner = NetInfo.PortOwnerPid(enginePort);
            if (engineOwner != null && !IsOwnEngine(engineOwner.Value))
            {
                string path = NetInfo.ProcessImagePath(engineOwner.Value);
                string who = string.IsNullOrEmpty(path)
                    ? "PID " + engineOwner.Value
                    : path + "（PID " + engineOwner.Value + "）";
                infoText = "";
                infoBox.Text = "内部端口 " + enginePort + " 已被其他程序占用：\r\n" + who +
                    "\r\n\r\n请修改上面的端口或关闭占用程序后再启动。";
                status.Text = "内部端口 " + enginePort + " 已被占用。";
                return false;
            }
            return true;
        }

        static bool IsOwnEngine(int pid)
        {
            string path = NetInfo.ProcessImagePath(pid);
            if (string.IsNullOrEmpty(path)) return false;
            if (!string.Equals(Path.GetFileName(path), "tvnserver.exe", StringComparison.OrdinalIgnoreCase))
                return false;
            return path.IndexOf("NewLanVNC", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf("VncAssist", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        void StartServiceAssistance(int port)
        {
            viewerBalloonShown = false;
            SetState(ServerState.Starting);
            status.Text = "正在启动协助…";
            Task.Run((Action)delegate
            {
                string error;
                if (ServiceInstaller.NeedsUpdate)
                {
                    // 程序被替换过：先把服务里的旧 exe 换成当前版本。
                    string pw = RegStore.ReadServicePassword() ?? RegStore.DefaultPassword;
                    error = ServiceInstaller.Install(port, pw, LifetimeHours());
                }
                else
                {
                    error = ServiceInstaller.StartService(port, LifetimeHours());
                }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (error == null)
                        {
                            ShowServiceInfo();
                        }
                        else
                        {
                            ShowIdleInfo();
                            SetState(ServerState.Idle);
                            status.Text = "启动失败：" + error;
                        }
                    });
                }
                catch (InvalidOperationException) { }
            });
        }

        void StopClick()
        {
            if (c == null) return;
            if (!serviceMode)
            {
                c.Stop(null);
                return;
            }
            SetState(ServerState.Stopping);
            status.Text = "正在停止协助…";
            Task.Run((Action)delegate
            {
                string error = ServiceInstaller.StopService();
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        infoText = "";
                        infoBox.Text = "已停止协助。";
                        SetState(ServerState.Idle);
                        if (error == null) status.Text = "已停止协助。";
                        else status.Text = "停止失败：" + error;
                    });
                }
                catch (InvalidOperationException) { }
            });
        }

        void Copy()
        {
            for (int i = 0; i < 3; i++)
            {
                try { Clipboard.SetText(infoText); break; }
                catch (System.Runtime.InteropServices.ExternalException) { Thread.Sleep(100); }
            }
            status.Text = "已复制，请粘贴发送给协助你的人。";
        }

        string CurrentPassword()
        {
            if (serviceMode)
                return RegStore.ReadServicePassword() ?? RegStore.DefaultPassword;
            if (c != null && !string.IsNullOrEmpty(c.Password)) return c.Password;
            return RegStore.ReadPassword() ?? RegStore.DefaultPassword;
        }

        void UpdateViewPwButton()
        {
            if (btnViewPw == null) return;
            string pw = RegStore.ReadViewOnlyPassword();
            btnViewPw.Text = string.IsNullOrEmpty(pw) ? "仅查看密码：未设" : "仅查看密码：已设";
        }

        /// <summary>
        /// 设置/清除仅查看密码。引擎按密码匹配决定是否只读，所以这个密码必须与主密码不同；
        /// 网关无法区分对方用了哪个密码，审计日志里不会标注"只读会话"。
        /// </summary>
        void ChangeViewPw()
        {
            string current = RegStore.ReadViewOnlyPassword();
            using (PasswordDialog dlg = new PasswordDialog(current, "仅查看密码",
                "仅查看密码（6–8 位字母/数字；留空=关闭）：", true))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                string pw = dlg.Password ?? "";
                if (pw.Length > 0 && string.Equals(pw, CurrentPassword(), StringComparison.Ordinal))
                {
                    MessageBox.Show(this, "仅查看密码不能与主密码相同，否则无法区分权限。", "密码无效",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                RegStore.WriteViewOnlyPassword(pw);
                if (serviceMode) RegStore.SyncViewOnlyToService();
                bool running = c != null && c.State == ServerState.Running;
                if (running)
                {
                    if (serviceMode) ServiceInstaller.ReloadEngineConfig();
                    else c.ReloadConfig();
                }
                UpdateViewPwButton();
                status.Text = pw.Length == 0
                    ? "仅查看密码已关闭。"
                    : (running ? "仅查看密码已生效：用该密码登录只能看屏，不能操作。"
                               : "仅查看密码已设置，启动协助后生效。");
            }
        }

        void ChangePw()
        {
            string current = CurrentPassword();
            using (PasswordDialog dlg = new PasswordDialog(current))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                if (serviceMode)
                {
                    string newPw = dlg.Password;
                    btnStart.Enabled = false;
                    btnStop.Enabled = false;
                    btnPw.Enabled = false;
                    btnCopy.Enabled = false;
                    status.Text = "正在应用新密码并断开现有连接…";
                    Task.Run((Action)delegate
                    {
                        string error = ServiceInstaller.SetPassword(newPw);
                        try
                        {
                            BeginInvoke((Action)delegate
                            {
                                if (error == null)
                                {
                                    if (ServiceInstaller.IsRunning) ShowServiceInfo();
                                    else ShowIdleInfo();
                                    status.Text = "密码已更新。";
                                }
                                else
                                {
                                    SetState(ServiceInstaller.IsRunning ? ServerState.Running : ServerState.Idle);
                                    status.Text = "修改密码失败：" + error;
                                }
                            });
                        }
                        catch (InvalidOperationException) { }
                    });
                }
                else c.ChangePassword(dlg.Password);
            }
        }

        void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (closing) return;
            closing = true;
            if (clipTimer != null) clipTimer.Stop();
            if (viewerTimer != null) viewerTimer.Stop();
            if (c != null)
            {
                c.Chat.FileReceived -= OnChatFileReceived;
            }
            if (tray != null)
            {
                tray.Visible = false;
                tray.Dispose();
                tray = null;
            }
            e.Cancel = true;
            status.Text = "正在停止协助…";
            btnStart.Enabled = false;
            btnStop.Enabled = false;
            btnPw.Enabled = false;
            btnCopy.Enabled = false;
            Task.Run((Action)delegate
            {
                if (serviceMode)
                {
                    if (ServiceInstaller.IsRunning) ServiceInstaller.StopService();
                }
                else if (c != null) c.ShutdownForExit();
                try { BeginInvoke((Action)Close); }
                catch (InvalidOperationException) { }
            });
        }
    }
}