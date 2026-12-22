using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace NewLanVnc
{
    /// <summary>
    /// 登录屏（Winlogon 安全桌面）聊天助手：由服务以 SYSTEM 启动，只做文字聊天。
    /// 文件/剪贴板故意不支持，避免在安全桌面处理文件。
    /// </summary>
    internal static class LogonChatHost
    {
        public static int Run()
        {
            string token = Environment.GetEnvironmentVariable("NEWLANVNC_AGENT_TOKEN");
            Environment.SetEnvironmentVariable("NEWLANVNC_AGENT_TOKEN", null);
            if (string.IsNullOrEmpty(token)) return 0;

            int session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
            // AG-10: 使用仅 SYSTEM/Administrators 可控的 DACL 并校验 createdNew，防止普通用户预抢注命名对象。
            SecurityIdentifier sysSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            SecurityIdentifier admSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            MutexSecurity mSec = new MutexSecurity();
            mSec.SetAccessRuleProtection(true, false);
            mSec.AddAccessRule(new MutexAccessRule(sysSid, MutexRights.FullControl, AccessControlType.Allow));
            mSec.AddAccessRule(new MutexAccessRule(admSid, MutexRights.FullControl, AccessControlType.Allow));

            bool created;
            Mutex mutex = new Mutex(false, LogonChatLauncher.MutexName(session), out created, mSec);
            if (!created) { try { mutex.Dispose(); } catch (Exception) { } return 0; }

            EventWaitHandle exitEvent = null;
            System.Threading.Timer watchdog = null;
            try
            {
                try
                {
                    ServicePaths.EnsureLogDir();
                    Log.Init(Path.Combine(ServicePaths.LogDir, "logonchat.log"));
                }
                catch (Exception) { }
                Log.Info("logon chat host start session=" + session);

                EventWaitHandleSecurity eSec = new EventWaitHandleSecurity();
                eSec.SetAccessRuleProtection(true, false);
                eSec.AddAccessRule(new EventWaitHandleAccessRule(sysSid, EventWaitHandleRights.FullControl, AccessControlType.Allow));
                eSec.AddAccessRule(new EventWaitHandleAccessRule(admSid, EventWaitHandleRights.FullControl, AccessControlType.Allow));
                bool exitCreated;
                exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset,
                    LogonChatLauncher.ExitEventName(session), out exitCreated, eSec);
                if (!exitCreated)
                {
                    // 校验已有事件归属者必须为 SYSTEM/Administrators，避免被非特权进程预抢注。
                    bool trustedOwner = false;
                    try
                    {
                        IdentityReference owner = exitEvent.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
                        SecurityIdentifier ownerSid = owner as SecurityIdentifier;
                        if (ownerSid != null && (ownerSid.Equals(sysSid) || ownerSid.Equals(admSid)))
                            trustedOwner = true;
                    }
                    catch (Exception) { }
                    if (!trustedOwner)
                    {
                        Log.Info("logon chat host: exit event squatted by untrusted owner, abort");
                        return 1;
                    }
                    try { exitEvent.SetAccessControl(eSec); } catch (Exception) { }
                    try { exitEvent.Reset(); } catch (Exception) { }
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                LogonChatForm form = new LogonChatForm();
                LogonChatServer server = new LogonChatServer(form, token, session, exitEvent);
                form.SendRequested += server.SendText;
                form.FormClosed += delegate { server.Stop(); };
                server.Start();

                // 服务端启动助手后若一直连不上（策略/端口/认证失败），15 秒后自动收起，避免安全桌面残留窗口。
                watchdog = new System.Threading.Timer(delegate(object state)
                {
                    if (form == null || form.IsConnected) return;
                    try { form.BeginInvoke((Action)form.Close); } catch (Exception) { }
                }, null, 15000, Timeout.Infinite);

                Thread wait = new Thread(delegate()
                {
                    try { exitEvent.WaitOne(); } catch (Exception) { }
                    try { form.BeginInvoke((Action)form.Close); } catch (Exception) { }
                });
                wait.IsBackground = true;
                wait.Start();

                try { Microsoft.Win32.SystemEvents.SessionSwitch += server.OnSessionSwitch; } catch (Exception) { }
                Application.Run(form);
                GC.KeepAlive(watchdog);
                try { Microsoft.Win32.SystemEvents.SessionSwitch -= server.OnSessionSwitch; } catch (Exception) { }
                server.Stop();
                Log.Info("logon chat host exit");
                return 0;
            }
            catch (Exception e)
            {
                Log.Info("logon chat host: " + e);
                return 1;
            }
            finally
            {
                try { if (watchdog != null) watchdog.Dispose(); } catch (Exception) { }
                try { if (exitEvent != null) exitEvent.Dispose(); } catch (Exception) { }
                try { mutex.ReleaseMutex(); } catch (Exception) { }
                try { mutex.Dispose(); } catch (Exception) { }
            }
        }
    }

    internal sealed class LogonChatServer
    {
        readonly LogonChatForm form;
        readonly string token;
        readonly int session;
        readonly EventWaitHandle exitEvent;
        TcpListener listener;
        volatile bool running;
        LogonChatSession current;
        readonly object lk = new object();

        public LogonChatServer(LogonChatForm form, string token, int session, EventWaitHandle exitEvent)
        {
            this.form = form;
            this.token = token;
            this.session = session;
            this.exitEvent = exitEvent;
        }

        public void Start()
        {
            running = true;
            Thread t = new Thread(Listen);
            t.IsBackground = true;
            t.Start();
        }

        public void Stop()
        {
            running = false;
            try { if (listener != null) listener.Stop(); } catch (Exception) { }
            listener = null;
            lock (lk)
            {
                if (current != null) current.Stop();
                current = null;
            }
        }

        public void OnSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
        {
            if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLogon ||
                e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock ||
                e.Reason == Microsoft.Win32.SessionSwitchReason.ConsoleConnect)
            {
                try { form.BeginInvoke((Action)form.Close); } catch (Exception) { }
            }
        }

        void Listen()
        {
            try
            {
                listener = new TcpListener(IPAddress.Loopback, LogonChatLauncher.PortForSession(session));
                listener.ExclusiveAddressUse = true;
                listener.Start();
                Log.Info("logon chat listening 127.0.0.1:" + LogonChatLauncher.PortForSession(session));
            }
            catch (Exception e)
            {
                Log.Info("logon chat listen: " + e.Message);
                running = false;
                return;
            }
            while (running)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (Exception)
                {
                    if (!running) return;
                    Thread.Sleep(100);
                    continue;
                }
                Thread t = new Thread(delegate() { Handle(client); });
                t.IsBackground = true;
                t.Start();
            }
        }

        void Handle(TcpClient client)
        {
            LogonChatSession sess = null;
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                NetworkStream s = client.GetStream();

                // 与 AgentAuth 相同的双向 HMAC：助手先发 nonce，网关回客户端证明，助手再回服务端证明。
                byte[] serverNonce = AgentAuth.NewNonce();
                s.Write(serverNonce, 0, serverNonce.Length);
                s.Flush();
                byte[] clientNonce = new byte[AgentAuth.NonceSize];
                AgentAuth.ReadExact(s, clientNonce, clientNonce.Length);
                byte[] proof = new byte[AgentAuth.ProofSize];
                AgentAuth.ReadExact(s, proof, proof.Length);
                if (!AgentAuth.Equal(proof, AgentAuth.Proof(token, "client", serverNonce, clientNonce)))
                {
                    Log.Info("logon chat: bad client proof");
                    return;
                }
                byte[] serverProof = AgentAuth.Proof(token, "server", serverNonce, clientNonce);
                s.Write(serverProof, 0, serverProof.Length);
                s.Flush();

                int channel = s.ReadByte();
                if (channel != 1) return;
                client.ReceiveTimeout = 0;
                client.SendTimeout = 10000;

                lock (lk)
                {
                    if (current != null) return;
                    sess = new LogonChatSession(this, s);
                    current = sess;
                }
                try { form.BeginInvoke((Action)form.SetConnected); } catch (Exception) { }
                sess.Run();
            }
            catch (Exception e)
            {
                Log.Info("logon chat session: " + e.Message);
            }
            finally
            {
                if (sess != null)
                {
                    lock (lk) if (current == sess) current = null;
                    sess.Stop();
                    try { form.BeginInvoke((Action)form.SetDisconnected); } catch (Exception) { }
                }
                try { client.Close(); } catch (Exception) { }
            }
        }

        public void SendText(string text)
        {
            LogonChatSession s;
            lock (lk) s = current;
            if (s != null) s.SendText(text);
        }

        public void OnPeerText(string text)
        {
            try { form.BeginInvoke((Action)delegate { form.ShowPeerText(text); }); } catch (Exception) { }
        }

        public void SetPeer(string name)
        {
            try { form.BeginInvoke((Action)delegate { form.SetPeer(name); }); } catch (Exception) { }
        }

        internal void CloseForm()
        {
            try { form.BeginInvoke((Action)form.Close); } catch (Exception) { }
        }
    }

    internal sealed class LogonChatSession
    {
        readonly LogonChatServer server;
        readonly Stream stream;
        readonly object writeLk = new object();
        readonly HashSet<int> rejectedFileIds = new HashSet<int>();
        volatile bool running = true;

        public LogonChatSession(LogonChatServer server, Stream stream)
        {
            this.server = server;
            this.stream = stream;
        }

        public void Run()
        {
            try
            {
                while (running)
                {
                    byte type;
                    byte[] payload;
                    if (!ChatFrames.Read(stream, out type, out payload)) break;
                    Handle(type, payload);
                }
            }
            catch (Exception e)
            {
                Log.Info("logon chat read: " + e.Message);
            }
        }

        void Handle(byte type, byte[] p)
        {
            switch (type)
            {
                case ChatProtocol.TypeOpen:
                    {
                        string name = "";
                        if (p != null && p.Length > 2) name = Encoding.UTF8.GetString(p, 2, p.Length - 2);
                        if (string.IsNullOrEmpty(name)) name = "控制端";
                        server.SetPeer(name);
                        SendFrame(ChatProtocol.TypeAccept, ChatFrames.BuildAccept());
                        break;
                    }
                case ChatProtocol.TypeText:
                    {
                        string text = Encoding.UTF8.GetString(p);
                        try { server.OnPeerText(text); } catch (Exception) { }
                        break;
                    }
                case ChatProtocol.TypePing:
                    SendFrame(ChatProtocol.TypePong, new byte[0]);
                    break;
                case ChatProtocol.TypeClose:
                    running = false;
                    break;
                case ChatProtocol.TypeFileBegin:
                    {
                        // VN-02: 仅对每个文件 ID 的 TypeFileBegin 回发一次拒绝错误，不再对每个分片刷屏回错。
                        int id = p != null && p.Length >= 4 ? ChatFrames.GetU32(p, 0) : 0;
                        if (rejectedFileIds.Count > 512) rejectedFileIds.Clear();
                        if (rejectedFileIds.Add(id))
                        {
                            SendFrame(ChatProtocol.TypeFileError,
                                ChatFrames.BuildError(id, "登录屏聊天暂不支持文件传输，请登录后使用"));
                        }
                        break;
                    }
                case ChatProtocol.TypeFileChunk:
                case ChatProtocol.TypeFileEnd:
                case ChatProtocol.TypeFileRelPath:
                    break;
                default:
                    break;
            }
        }

        public void SendText(string text)
        {
            if (!running || string.IsNullOrEmpty(text)) return;
            SendFrame(ChatProtocol.TypeText, Encoding.UTF8.GetBytes(text));
        }

        void SendFrame(byte type, byte[] payload)
        {
            if (!running) return;
            try { ChatFrames.Write(stream, type, payload, writeLk); }
            catch (Exception) { running = false; }
        }

        public void Stop()
        {
            running = false;
            try { stream.Close(); } catch (Exception) { }
        }
    }

    internal sealed class LogonChatForm : Form
    {
        readonly TextBox messages;
        readonly TextBox input;
        readonly Button send;
        readonly Label status;
        readonly Label hint;
        bool connected;
        int connGen;
        System.Windows.Forms.Timer closeTimer;

        public bool IsConnected { get { return connected; } }

        public event Action<string> SendRequested;

        public LogonChatForm()
        {
            Text = "远程协助 · 登录屏聊天";
            Width = 540;
            Height = 430;
            MinimumSize = new Size(480, 360);
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ShowInTaskbar = false;
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 10.5f);

            Label title = new Label();
            title.Text = "远程协助 · 登录屏聊天";
            title.Font = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold);
            title.AutoSize = true;
            title.Location = new Point(16, 14);
            Controls.Add(title);

            hint = new Label();
            hint.Text = "受控端尚未登录 Windows。这里只支持文字聊天；文件传输请登录后使用。";
            hint.ForeColor = Color.FromArgb(190, 110, 0);
            hint.AutoSize = false;
            hint.Location = new Point(18, 48);
            hint.Size = new Size(500, 36);
            Controls.Add(hint);

            messages = new TextBox();
            messages.Multiline = true;
            messages.ReadOnly = true;
            messages.ScrollBars = ScrollBars.Vertical;
            messages.BackColor = Color.FromArgb(248, 249, 251);
            messages.BorderStyle = BorderStyle.FixedSingle;
            messages.Location = new Point(18, 86);
            messages.Size = new Size(486, 230);
            messages.Font = new Font("Microsoft YaHei UI", 10f);
            Controls.Add(messages);

            input = new TextBox();
            input.Location = new Point(18, 326);
            input.Size = new Size(390, 28);
            input.Font = new Font("Microsoft YaHei UI", 10.5f);
            input.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    DoSend();
                }
            };
            Controls.Add(input);

            send = new Button();
            send.Text = "发送";
            send.Location = new Point(416, 325);
            send.Size = new Size(88, 30);
            send.Click += delegate { DoSend(); };
            Controls.Add(send);

            status = new Label();
            status.Text = "等待远程控制端连接…";
            status.ForeColor = Color.Gray;
            status.AutoSize = false;
            status.Location = new Point(18, 364);
            status.Size = new Size(486, 24);
            Controls.Add(status);

            AcceptButton = send;
            FormClosed += delegate
            {
                try { input.Enabled = false; } catch (Exception) { }
            };
        }

        public void SetConnected()
        {
            connected = true;
            connGen++;
            if (closeTimer != null)
            {
                try { closeTimer.Stop(); closeTimer.Dispose(); } catch (Exception) { }
                closeTimer = null;
            }
            status.Text = "已连接控制端，可以开始文字聊天。";
            status.ForeColor = Color.FromArgb(46, 160, 67);
            input.Enabled = true;
            send.Enabled = true;
            input.Focus();
        }

        public void SetPeer(string name)
        {
            if (!string.IsNullOrEmpty(name))
            {
                Text = "远程协助 · 登录屏聊天 - " + name;
                status.Text = "已连接 " + name + "，可以开始文字聊天。";
            }
        }

        public void SetDisconnected()
        {
            connected = false;
            int gen = connGen;
            status.Text = "聊天已断开，窗口将关闭。";
            status.ForeColor = Color.Gray;
            input.Enabled = false;
            send.Enabled = false;
            if (closeTimer != null)
            {
                try { closeTimer.Stop(); closeTimer.Dispose(); } catch (Exception) { }
                closeTimer = null;
            }
            // AG-10: 用 connGen 校验防止 800ms 延迟关窗定时器误杀闪断重连的新会话。
            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
            closeTimer = t;
            t.Interval = 800;
            t.Tick += delegate
            {
                t.Stop();
                t.Dispose();
                if (closeTimer == t) closeTimer = null;
                if (connGen != gen || connected) return;
                try { Close(); } catch (Exception) { }
            };
            t.Start();
        }

        public void ShowPeerText(string text)
        {
            if (IsDisposed) return;
            Append("对方：" + (text ?? ""));
        }

        public void ShowSystem(string text)
        {
            if (IsDisposed) return;
            Append("· " + text);
        }

        void Append(string line)
        {
            try
            {
                if (messages.TextLength > 0) messages.AppendText("\r\n");
                messages.AppendText(DateTime.Now.ToString("HH:mm") + "  " + line);
                messages.SelectionStart = messages.TextLength;
                messages.ScrollToCaret();
            }
            catch (Exception) { }
        }

        void DoSend()
        {
            if (!connected) return;
            string text = input.Text;
            if (string.IsNullOrEmpty(text) || text.Trim().Length == 0) return;
            input.Clear();
            Append("我：" + text);
            Action<string> h = SendRequested;
            if (h != null)
            {
                try { h(text); } catch (Exception) { }
            }
        }
    }
}
