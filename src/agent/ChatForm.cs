using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Text;
using System.Windows.Forms;

namespace NewLanVnc
{
    /// <summary>
    /// 被控端聊天窗：与控制端聊天窗一一对应，文本 + 文件/图片，不保存聊天记录。
    /// </summary>
    internal sealed class ChatForm : Form
    {
        readonly ChatHub hub;
        readonly ChatSession session;
        readonly string receiveDir;
        readonly RichTextBox log;
        readonly TextBox input;
        readonly Button btnSend;
        readonly Button btnFile;
        readonly Button btnFolder;
        readonly Label transfer;
        bool peerClosed;

        public bool PeerInitiatedClose { get; private set; }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr p);
        const uint WM_DROPFILES = 0x233;
        const uint WM_COPYDATA = 0x4A;
        const uint WM_COPYGLOBALDATA = 0x49;
        const uint MSGFLT_ALLOW = 1;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // 提权窗口默认被 UIPI 拦截资源管理器拖放；放行这三个消息。
            try
            {
                ChangeWindowMessageFilterEx(Handle, WM_DROPFILES, MSGFLT_ALLOW, IntPtr.Zero);
                ChangeWindowMessageFilterEx(Handle, WM_COPYDATA, MSGFLT_ALLOW, IntPtr.Zero);
                ChangeWindowMessageFilterEx(Handle, WM_COPYGLOBALDATA, MSGFLT_ALLOW, IntPtr.Zero);
            }
            catch (Exception) { }
        }

        public ChatForm(ChatHub hub, ChatSession session, string peer, string receiveDir)
        {
            this.hub = hub;
            this.session = session;
            this.receiveDir = receiveDir;

            Text = "聊天 - " + peer;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(720, 520);
            MinimumSize = new Size(520, 360);
            Font = new Font("Microsoft YaHei UI", 9F);
            ShowInTaskbar = true;
            AllowDrop = true;
            DragEnter += OnDragEnter;
            DragDrop += OnDragDrop;

            log = new RichTextBox();
            log.Dock = DockStyle.Fill;
            log.ReadOnly = true;
            log.BorderStyle = BorderStyle.None;
            log.BackColor = Color.White;
            log.Font = new Font("Microsoft YaHei UI", 9.5F);
            log.HideSelection = false;
            Controls.Add(log);

            Label tip = new Label();
            tip.Dock = DockStyle.Top;
            tip.Height = 30;
            tip.TextAlign = ContentAlignment.MiddleLeft;
            tip.Padding = new Padding(8, 0, 0, 0);
            tip.Text = "聊天记录不保存；拖入文件或图片即可发送。";
            tip.ForeColor = Color.DimGray;
            Controls.Add(tip);

            transfer = new Label();
            transfer.Dock = DockStyle.Bottom;
            transfer.Height = 22;
            transfer.TextAlign = ContentAlignment.MiddleLeft;
            transfer.Padding = new Padding(8, 0, 0, 0);
            transfer.ForeColor = Color.DimGray;
            transfer.Text = "已连接";
            Controls.Add(transfer);

            Panel bottom = new Panel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = 96;
            Controls.Add(bottom);

            input = new TextBox();
            input.Multiline = true;
            input.ScrollBars = ScrollBars.Vertical;
            input.Location = new Point(8, 8);
            input.Size = new Size(600, 58);
            input.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            input.KeyDown += OnInputKeyDown;
            bottom.Controls.Add(input);

            btnSend = new Button();
            btnSend.Text = "发送";
            btnSend.Location = new Point(616, 8);
            btnSend.Size = new Size(94, 58);
            btnSend.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnSend.Click += delegate { SendText(); };
            bottom.Controls.Add(btnSend);

            btnFile = new Button();
            btnFile.Text = "发送文件…";
            btnFile.Location = new Point(8, 70);
            btnFile.Size = new Size(100, 22);
            btnFile.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            btnFile.Click += delegate { PickFiles(); };
            bottom.Controls.Add(btnFile);

            btnFolder = new Button();
            btnFolder.Text = "打开 LAN-VNC接收";
            btnFolder.Location = new Point(114, 70);
            btnFolder.Size = new Size(140, 22);
            btnFolder.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            btnFolder.Click += delegate { OpenReceiveFolder(); };
            bottom.Controls.Add(btnFolder);

            Resize += delegate
            {
                input.Width = Math.Max(120, bottom.ClientSize.Width - 110);
                btnSend.Left = bottom.ClientSize.Width - 102;
            };

            AppendSystem("已建立聊天连接。可以直接输入文字，或把文件/图片拖进窗口。");
            input.Focus();
        }

        void OnInputKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter && !e.Shift)
            {
                e.SuppressKeyPress = true;
                SendText();
            }
        }

        void SendText()
        {
            string text = input.Text;
            if (text == null || text.Trim().Length == 0) return;
            if (peerClosed) return;
            try
            {
                session.SendFrame(ChatProtocol.TypeText, Encoding.UTF8.GetBytes(text));
                AppendSelf(text);
                input.Clear();
            }
            catch (Exception e)
            {
                AppendSystem("发送失败：" + e.Message);
            }
        }

        void PickFiles()
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Multiselect = true;
                dlg.Title = "选择要发送的文件";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                hub.SendFiles(dlg.FileNames);
            }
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

        void OnDragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
        }

        void OnDragDrop(object sender, DragEventArgs e)
        {
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;
            // 文件夹递归收集：带相对路径发过去，控制端按目录树落盘
            List<string> valid = new List<string>();
            List<string> rels = new List<string>();
            foreach (string f in files)
            {
                if (File.Exists(f)) { valid.Add(f); rels.Add(""); }
                else if (Directory.Exists(f))
                {
                    string root = Path.GetFileName(f.TrimEnd('\\', '/'));
                    if (string.IsNullOrEmpty(root)) root = "folder";
                    CollectFiles(f, root, valid, rels);
                }
            }
            if (valid.Count > 0) hub.SendFiles(valid.ToArray(), rels.ToArray());
        }

        static void CollectFiles(string dir, string relDir, List<string> files, List<string> rels)
        {
            try
            {
                foreach (string f in Directory.EnumerateFiles(dir))
                {
                    files.Add(f);
                    rels.Add(relDir + "/" + Path.GetFileName(f));
                }
                foreach (string d in Directory.EnumerateDirectories(dir))
                {
                    CollectFiles(d, relDir + "/" + Path.GetFileName(d), files, rels);
                }
            }
            catch (Exception) { }
        }

        public void AppendRemote(string text)
        {
            Append("对方", text, Color.FromArgb(0, 82, 155));
        }

        public void AppendSelf(string text)
        {
            Append("我", text, Color.FromArgb(0, 120, 60));
        }

        public void AppendSystem(string text)
        {
            Append("系统", text, Color.DimGray);
        }

        void Append(string who, string text, Color color)
        {
            if (IsDisposed) return;
            int start = log.TextLength;
            log.SelectionStart = start;
            log.SelectionColor = color;
            log.AppendText("[" + DateTime.Now.ToString("HH:mm") + "] " + who + "：" + (text ?? "") + "\n");
            log.SelectionStart = log.TextLength;
            log.ScrollToCaret();
        }

        public void SetTransferStatus(string text)
        {
            if (IsDisposed) return;
            transfer.Text = text;
        }

        public void DisconnectPeer()
        {
            if (IsDisposed) return;
            PeerInitiatedClose = true;
            peerClosed = true;
            AppendSystem("对方已断开聊天。");
            input.Enabled = false;
            btnSend.Enabled = false;
            btnFile.Enabled = false;
            SetTransferStatus("聊天已断开");
            Timer t = new Timer();
            t.Interval = 800;
            t.Tick += delegate { t.Stop(); t.Dispose(); if (!IsDisposed) Close(); };
            t.Start();
        }
    }
}
