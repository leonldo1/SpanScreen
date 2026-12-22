using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace NewLanVnc
{
    /// <summary>
    /// 受控端聊天窗（WPF，5.3 设计稿）：
    /// 气泡 + 文件/文件夹/图片卡片 + 真实进度；不做取消发送；
    /// 接收文件自动落到“下载\LAN-VNC接收”，卡片上直接给打开入口。
    /// 服务模式下本窗口运行在会话助手进程（WinForms 消息循环）里，不依赖 Application。
    /// </summary>
    internal sealed class ChatWindow : Window
    {
        readonly ChatHub hub;
        readonly ChatSession session;
        readonly string peer;
        readonly string receiveDir;
        readonly StackPanel messages = new StackPanel();
        readonly ScrollViewer scroll = new ScrollViewer();
        readonly TextBox input = new TextBox();
        readonly Button btnSend;
        readonly Button btnFile;
        readonly Button btnFolder;
        readonly TextBlock statusLeft;
        readonly TextBlock statusRight;
        readonly Border connChip;
        readonly TextBlock connChipText;
        readonly System.Windows.Shapes.Ellipse statusDot;
        readonly Border offlineBanner;
        readonly Border dropOverlay;
        readonly TextBlock emptyHint;
        readonly Dictionary<int, FileCard> sendCards = new Dictionary<int, FileCard>();
        readonly Dictionary<int, FileCard> recvCards = new Dictionary<int, FileCard>();
        readonly Dictionary<int, FolderCard> sendFolders = new Dictionary<int, FolderCard>();
        DispatcherUnhandledExceptionEventHandler uiErrorHandler;
        volatile bool peerClosed;
        volatile bool windowClosed;

        public bool PeerInitiatedClose { get; private set; }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr p);
        const uint WM_DROPFILES = 0x233;
        const uint WM_COPYDATA = 0x4A;
        const uint WM_COPYGLOBALDATA = 0x49;
        const uint MSGFLT_ALLOW = 1;

        public ChatWindow(ChatHub hub, ChatSession session, string peer, string receiveDir)
        {
            this.hub = hub;
            this.session = session;
            this.peer = peer;
            this.receiveDir = receiveDir;

            Title = "聊天 - " + peer;
            Width = 780;
            Height = 620;
            MinWidth = 600;
            MinHeight = 420;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Theme.Brush("bg");
            Foreground = Theme.Brush("text");
            Theme.ApplyWindowChrome(this);
            FontFamily = Theme.Font;
            FontSize = 13;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            Theme.Id(this, "ChatWindow");

            Grid root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Content = root;

            // 顶栏
            Border header = new Border();
            header.Background = Theme.Brush("surface");
            header.BorderBrush = Theme.Brush("border");
            header.BorderThickness = new Thickness(0, 0, 0, 1);
            header.Padding = new Thickness(16, 8, 16, 8);
            Grid headerGrid = new Grid();
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.Child = headerGrid;

            Border avatar = new Border();
            avatar.Width = 36;
            avatar.Height = 36;
            avatar.CornerRadius = new CornerRadius(18);
            avatar.Background = Theme.Brush("accentSoft");
            avatar.BorderBrush = Theme.Brush("accentBorder");
            avatar.BorderThickness = new Thickness(1);
            avatar.VerticalAlignment = VerticalAlignment.Center;
            TextBlock avatarText = new TextBlock();
            avatarText.Text = "控";
            avatarText.FontSize = 15;
            avatarText.FontWeight = FontWeights.SemiBold;
            avatarText.Foreground = Theme.Brush("accent");
            avatarText.HorizontalAlignment = HorizontalAlignment.Center;
            avatarText.VerticalAlignment = VerticalAlignment.Center;
            avatar.Child = avatarText;
            Grid.SetColumn(avatar, 0);
            headerGrid.Children.Add(avatar);

            StackPanel peerBox = new StackPanel();
            peerBox.Margin = new Thickness(10, 0, 0, 0);
            peerBox.VerticalAlignment = VerticalAlignment.Center;
            StackPanel peerLine = new StackPanel();
            peerLine.Orientation = Orientation.Horizontal;
            TextBlock peerName = new TextBlock();
            peerName.Text = peer;
            peerName.FontSize = 14.5;
            peerName.FontWeight = FontWeights.SemiBold;
            peerName.Foreground = Theme.Brush("text");
            peerName.TextTrimming = TextTrimming.CharacterEllipsis;
            peerName.MaxWidth = 260;
            peerLine.Children.Add(peerName);
            peerLine.Children.Add(MakeChip("TLS 加密", Theme.Brush("accentSoft"), Theme.Brush("accent"), new Thickness(8, 0, 0, 0)));
            connChip = MakeChip("已连接", Theme.Brush("greenSoft"), Theme.Brush("green"), new Thickness(6, 0, 0, 0));
            connChipText = (TextBlock)connChip.Child;
            peerLine.Children.Add(connChip);
            peerBox.Children.Add(peerLine);
            TextBlock sub = new TextBlock();
            sub.Text = "聊天记录不保存；可直接拖入文件/图片，Enter 发送，Shift+Enter 换行。";
            sub.FontSize = 11;
            sub.Foreground = Theme.Brush("muted");
            sub.Margin = new Thickness(0, 4, 0, 0);
            sub.TextTrimming = TextTrimming.CharacterEllipsis;
            peerBox.Children.Add(sub);
            Grid.SetColumn(peerBox, 1);
            headerGrid.Children.Add(peerBox);
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            // 断开提示
            offlineBanner = new Border();
            offlineBanner.Background = Theme.Brush("amberSoft");
            offlineBanner.BorderBrush = Theme.Brush("amber");
            offlineBanner.BorderThickness = new Thickness(0, 0, 0, 1);
            offlineBanner.Padding = new Thickness(16, 7, 16, 7);
            offlineBanner.Visibility = Visibility.Collapsed;
            TextBlock offlineText = new TextBlock();
            offlineText.Text = "对方已断开聊天，窗口保留，输入已禁用。";
            offlineText.FontSize = 12;
            offlineText.Foreground = Theme.Brush("amberInk");
            offlineBanner.Child = offlineText;
            Grid.SetRow(offlineBanner, 1);
            root.Children.Add(offlineBanner);

            // 消息区
            scroll.Background = Theme.Brush("bg");
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            scroll.Padding = new Thickness(14, 14, 18, 16);
            messages.Background = Brushes.Transparent;
            scroll.Content = messages;
            Grid.SetRow(scroll, 2);
            root.Children.Add(scroll);

            emptyHint = new TextBlock();
            emptyHint.Text = "可以开始聊天，或把文件/文件夹拖进窗口。";
            emptyHint.FontSize = 12;
            emptyHint.Foreground = Theme.Brush("muted");
            emptyHint.HorizontalAlignment = HorizontalAlignment.Center;
            emptyHint.Margin = new Thickness(0, 14, 0, 0);

            // 输入区
            Border composer = new Border();
            composer.Background = Theme.Brush("surface");
            composer.BorderBrush = Theme.Brush("border");
            composer.BorderThickness = new Thickness(0, 1, 0, 0);
            composer.Padding = new Thickness(16, 10, 16, 8);
            StackPanel composerStack = new StackPanel();
            composer.Child = composerStack;

            Grid inputGrid = new Grid();
            inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            input.Height = 46;
            input.AcceptsReturn = true;
            input.TextWrapping = TextWrapping.Wrap;
            input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            input.Background = Theme.Brush("surface2");
            input.Foreground = Theme.Brush("text");
            input.CaretBrush = Theme.Brush("text");
            input.BorderBrush = Theme.Brush("borderStrong");
            input.BorderThickness = new Thickness(1);
            input.Padding = new Thickness(8, 6, 8, 6);
            input.FontSize = 13;
            input.AllowDrop = false;   // 文件拖放冒泡到窗口，输入框只收文本
            input.KeyDown += OnInputKeyDown;
            Theme.Id(input, "ChatInput");
            Grid.SetColumn(input, 0);
            inputGrid.Children.Add(input);

            btnSend = new Button();
            btnSend.Content = "发送";
            btnSend.Width = 76;
            btnSend.Margin = new Thickness(10, 0, 0, 0);
            btnSend.Background = Theme.Brush("accentBtn");
            btnSend.Foreground = Theme.Brush("onAccent");
            btnSend.BorderBrush = Theme.Brush("accentBtn");
            btnSend.FontWeight = FontWeights.SemiBold;
            btnSend.Click += delegate { SendText(); };
            Theme.Id(btnSend, "ChatSend");
            Grid.SetColumn(btnSend, 1);
            inputGrid.Children.Add(btnSend);
            composerStack.Children.Add(inputGrid);

            StackPanel actions = new StackPanel();
            actions.Orientation = Orientation.Horizontal;
            actions.Margin = new Thickness(0, 7, 0, 0);
            btnFile = MakeSmallButton("发送文件…");
            btnFile.Click += delegate { PickFiles(); };
            Theme.Id(btnFile, "ChatPickFile");
            actions.Children.Add(btnFile);
            btnFolder = MakeSmallButton("打开接收文件夹");
            btnFolder.Margin = new Thickness(8, 0, 0, 0);
            btnFolder.Click += delegate { OpenReceiveFolder(); };
            Theme.Id(btnFolder, "ChatOpenFolder");
            actions.Children.Add(btnFolder);
            TextBlock dragHint = new TextBlock();
            dragHint.Text = "也可以把文件/文件夹拖进窗口";
            dragHint.FontSize = 10.5;
            dragHint.Foreground = Theme.Brush("muted");
            dragHint.VerticalAlignment = VerticalAlignment.Center;
            dragHint.Margin = new Thickness(10, 0, 0, 0);
            actions.Children.Add(dragHint);
            composerStack.Children.Add(actions);
            Grid.SetRow(composer, 3);
            root.Children.Add(composer);

            // 状态栏
            Border statusBar = new Border();
            statusBar.Height = 26;
            statusBar.Background = Theme.Brush("surface2");
            statusBar.BorderBrush = Theme.Brush("border");
            statusBar.BorderThickness = new Thickness(0, 1, 0, 0);
            statusBar.Padding = new Thickness(16, 0, 16, 0);
            Grid statusGrid = new Grid();
            statusGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            statusGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            statusBar.Child = statusGrid;
            StackPanel statusLeftPanel = new StackPanel();
            statusLeftPanel.Orientation = Orientation.Horizontal;
            statusLeftPanel.VerticalAlignment = VerticalAlignment.Center;
            statusDot = new System.Windows.Shapes.Ellipse();
            statusDot.Width = 7;
            statusDot.Height = 7;
            statusDot.Fill = Theme.Brush("green");
            statusDot.VerticalAlignment = VerticalAlignment.Center;
            statusLeftPanel.Children.Add(statusDot);
            statusLeft = new TextBlock();
            statusLeft.Text = "已连接 · TLS 加密";
            statusLeft.FontSize = 11;
            statusLeft.Foreground = Theme.Brush("muted");
            statusLeft.Margin = new Thickness(6, 0, 0, 0);
            statusLeft.VerticalAlignment = VerticalAlignment.Center;
            Theme.Id(statusLeft, "ChatStatusLeft");
            statusLeftPanel.Children.Add(statusLeft);
            Grid.SetColumn(statusLeftPanel, 0);
            statusGrid.Children.Add(statusLeftPanel);
            statusRight = new TextBlock();
            statusRight.Text = "就绪";
            statusRight.FontSize = 11;
            statusRight.Foreground = Theme.Brush("muted");
            statusRight.VerticalAlignment = VerticalAlignment.Center;
            Theme.Id(statusRight, "ChatStatusRight");
            Grid.SetColumn(statusRight, 1);
            statusGrid.Children.Add(statusRight);
            Grid.SetRow(statusBar, 4);
            root.Children.Add(statusBar);

            // 拖入遮罩
            dropOverlay = new Border();
            dropOverlay.Background = Theme.Brush("dropOverlay");
            dropOverlay.BorderBrush = Theme.Brush("accent");
            dropOverlay.BorderThickness = new Thickness(2);
            dropOverlay.Visibility = Visibility.Collapsed;
            dropOverlay.IsHitTestVisible = false;
            Border dropBox = new Border();
            dropBox.Background = Theme.Brush("surface");
            dropBox.BorderBrush = Theme.Brush("ownBubbleBorder");
            dropBox.BorderThickness = new Thickness(1);
            dropBox.CornerRadius = new CornerRadius(10);
            dropBox.Padding = new Thickness(24, 16, 24, 16);
            dropBox.HorizontalAlignment = HorizontalAlignment.Center;
            dropBox.VerticalAlignment = VerticalAlignment.Center;
            TextBlock dropText = new TextBlock();
            dropText.Text = "松开即可发送";
            dropText.FontSize = 14;
            dropText.FontWeight = FontWeights.SemiBold;
            dropText.Foreground = Theme.Brush("accent");
            dropBox.Child = dropText;
            dropOverlay.Child = dropBox;
            Grid.SetRow(dropOverlay, 2);
            Grid.SetRowSpan(dropOverlay, 2);
            Panel.SetZIndex(dropOverlay, 20);
            root.Children.Add(dropOverlay);

            AllowDrop = true;
            DragEnter += OnDragEnter;
            DragOver += OnDragOver;
            DragLeave += OnDragLeave;
            Drop += OnDrop;

            hub.PeerText += OnPeerText;
            hub.SystemMessage += OnSystemMessage;
            hub.SendBegin += OnSendBegin;
            hub.SendProgress += OnSendProgress;
            hub.SendDone += OnSendDone;
            hub.SendFailed += OnSendFailed;
            hub.SendRejected += OnSendRejected;
            hub.ReceiveBegin += OnReceiveBegin;
            hub.ReceiveProgress += OnReceiveProgress;
            hub.ReceiveDone += OnReceiveDone;
            hub.ReceiveFailed += OnReceiveFailed;
            hub.ReceiveCancelled += OnReceiveCancelled;
            hub.PeerClosed += OnPeerClosed;

            uiErrorHandler = OnUiException;
            Dispatcher.UnhandledException += uiErrorHandler;

            Theme.Changed += ApplyThemeNow;
            Closed += delegate { Theme.Changed -= ApplyThemeNow; };
            Closed += delegate
            {
                windowClosed = true;
                hub.PeerText -= OnPeerText;
                hub.SystemMessage -= OnSystemMessage;
                hub.SendBegin -= OnSendBegin;
                hub.SendProgress -= OnSendProgress;
                hub.SendDone -= OnSendDone;
                hub.SendFailed -= OnSendFailed;
                hub.SendRejected -= OnSendRejected;
                hub.ReceiveBegin -= OnReceiveBegin;
                hub.ReceiveProgress -= OnReceiveProgress;
                hub.ReceiveDone -= OnReceiveDone;
                hub.ReceiveFailed -= OnReceiveFailed;
                hub.ReceiveCancelled -= OnReceiveCancelled;
                hub.PeerClosed -= OnPeerClosed;
                if (uiErrorHandler != null) Dispatcher.UnhandledException -= uiErrorHandler;
            };

            SourceInitialized += OnSourceInitialized;
            Loaded += delegate { input.Focus(); };
            AddSystem("已建立聊天连接。");
            messages.Children.Add(emptyHint);
        }

        void OnUiException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            Log.Info("chat ui exception: " + e.Exception);
            e.Handled = true;
        }

        void OnSourceInitialized(object sender, EventArgs e)
        {
            // 提权窗口默认被 UIPI 拦截资源管理器拖放；放行这三个消息。
            try
            {
                IntPtr h = new WindowInteropHelper(this).Handle;
                ChangeWindowMessageFilterEx(h, WM_DROPFILES, MSGFLT_ALLOW, IntPtr.Zero);
                ChangeWindowMessageFilterEx(h, WM_COPYDATA, MSGFLT_ALLOW, IntPtr.Zero);
                ChangeWindowMessageFilterEx(h, WM_COPYGLOBALDATA, MSGFLT_ALLOW, IntPtr.Zero);
            }
            catch (Exception) { }
        }

        static Border MakeChip(string text, Brush bg, Brush fg, Thickness margin)
        {
            Border b = new Border();
            b.Background = bg;
            b.BorderBrush = fg;
            b.BorderThickness = new Thickness(1);
            b.CornerRadius = new CornerRadius(999);
            b.Padding = new Thickness(8, 4, 8, 4);
            b.Margin = margin;
            b.VerticalAlignment = VerticalAlignment.Center;
            TextBlock t = new TextBlock();
            t.Text = text;
            t.FontSize = 10.5;
            t.Foreground = fg;
            b.Child = t;
            return b;
        }

        static Button MakeSmallButton(string text)
        {
            Button b = new Button();
            b.Content = text;
            b.FontSize = 11;
            b.Padding = new Thickness(8, 2, 8, 2);
            b.MinHeight = 24;
            b.BorderBrush = Theme.Brush("borderStrong");
            b.Background = Theme.Brush("surface2");
            b.Foreground = Theme.Brush("text");
            return b;
        }

        void AddSystem(string text)
        {
            TextBlock t = new TextBlock();
            t.Text = "· " + text;
            t.FontSize = 11;
            t.Foreground = Theme.Brush("muted");
            t.HorizontalAlignment = HorizontalAlignment.Center;
            t.Margin = new Thickness(0, 6, 0, 10);
            t.TextWrapping = TextWrapping.Wrap;
            messages.Children.Add(t);
            ScrollToEnd();
        }

        void ApplyThemeNow()
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    Background = Theme.Brush("bg");
                    Foreground = Theme.Brush("text");
                    Theme.ApplyWindowChrome(this);
                    UiKit.Rethemize(this);
                }));
            }
            catch (Exception) { }
        }

        void AddBubble(bool own, string who, string text)
        {
            Border row = new Border();
            row.Margin = new Thickness(0, 4, 0, 4);
            row.HorizontalAlignment = own ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            row.MaxWidth = 560;
            StackPanel sp = new StackPanel();
            Border bubble = new Border();
            bubble.Background = Theme.Brush(own ? "ownBubble" : "surface");
            bubble.BorderBrush = own ? Theme.Brush("ownBubbleBorder") : Theme.Brush("border");
            bubble.BorderThickness = new Thickness(1);
            bubble.CornerRadius = new CornerRadius(10);
            bubble.Padding = new Thickness(12, 9, 12, 9);
            TextBlock t = new TextBlock();
            t.Text = text ?? "";
            t.FontSize = 13;
            t.Foreground = Theme.Brush("text");
            t.TextWrapping = TextWrapping.Wrap;
            bubble.Child = t;
            sp.Children.Add(bubble);
            TextBlock meta = new TextBlock();
            meta.Text = who + " · " + Time();
            meta.FontSize = 10.5;
            meta.Foreground = Theme.Brush("muted");
            meta.Margin = new Thickness(2, 4, 2, 0);
            meta.HorizontalAlignment = own ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            sp.Children.Add(meta);
            row.Child = sp;
            messages.Children.Add(row);
            HideEmpty();
            ScrollToEnd();
        }

        void HideEmpty()
        {
            if (emptyHint != null) emptyHint.Visibility = Visibility.Collapsed;
        }

        void ScrollToEnd()
        {
            try { scroll.ScrollToEnd(); } catch (Exception) { }
        }

        static string Time()
        {
            return DateTime.Now.ToString("HH:mm");
        }

        // ── 发送 ───────────────────────────────────────────────────

        void OnInputKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                e.Handled = true;
                SendText();
            }
        }

        void SendText()
        {
            if (peerClosed) return;
            string text = input.Text;
            if (text == null || text.Trim().Length == 0) return;
            try
            {
                session.SendFrame(ChatProtocol.TypeText, Encoding.UTF8.GetBytes(text));
                AddBubble(true, "我", text);
                input.Clear();
                input.Focus();
                statusRight.Text = "已发送";
            }
            catch (Exception e)
            {
                AddSystem("发送失败：" + e.Message);
            }
        }

        void PickFiles()
        {
            if (peerClosed) return;
            Microsoft.Win32.OpenFileDialog dlg = new Microsoft.Win32.OpenFileDialog();
            dlg.Multiselect = true;
            dlg.Title = "选择要发送的文件";
            if (dlg.ShowDialog(this) != true) return;
            SendPaths(dlg.FileNames);
        }

        void SendPaths(string[] paths)
        {
            if (peerClosed || paths == null || paths.Length == 0) return;
            List<string> files = new List<string>();
            List<string> dirs = new List<string>();
            foreach (string p in paths)
            {
                if (File.Exists(p)) files.Add(p);
                else if (Directory.Exists(p)) dirs.Add(p);
            }
            if (files.Count > 0)
            {
                int[] ids;
                try { ids = hub.SendFiles(files.ToArray()); }
                catch (Exception e) { AddSystem("发送失败：" + e.Message); return; }
                for (int i = 0; i < ids.Length && i < files.Count; i++)
                    AddSendCard(ids[i], files[i]);
                statusRight.Text = "正在发送 " + files.Count + " 个文件";
            }
            foreach (string dir in dirs) SendFolder(dir);
        }

        sealed class FolderWalkNode
        {
            public string Dir;
            public string Rel;
            public int Depth;
        }

        void SendFolder(string dir)
        {
            string root = Path.GetFileName(dir.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(root)) root = "folder";
            statusRight.Text = "正在扫描文件夹 " + root + "…";
            // UI-06: 目录遍历改在后台线程迭代执行，跳过软链/Junction 并限制深度与数量，避免 UI 卡死或栈溢出。
            Task.Run(delegate
            {
                List<string> files = new List<string>();
                List<string> rels = new List<string>();
                List<long> fileSizes = new List<long>();
                bool truncated;
                CollectFiles(dir, root, files, rels, fileSizes, out truncated);
                try
                {
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        if (windowClosed || peerClosed) return;
                        if (files.Count == 0)
                        {
                            AddSystem("文件夹为空或仅含已跳过的符号链接：" + root);
                            statusRight.Text = "就绪";
                            return;
                        }
                        if (truncated)
                            AddSystem("提示：文件夹超出单次 5000 文件或 32 层深度上限，已截断。");
                        long total = 0;
                        Dictionary<int, long> sizes = new Dictionary<int, long>();
                        int[] ids;
                        try { ids = hub.SendFiles(files.ToArray(), rels.ToArray()); }
                        catch (Exception e) { AddSystem("发送失败：" + e.Message); return; }
                        for (int i = 0; i < files.Count; i++)
                        {
                            long sz = i < fileSizes.Count ? fileSizes[i] : 0;
                            total += sz;
                            if (i < ids.Length) sizes[ids[i]] = sz;
                        }
                        FolderCard fc = new FolderCard(this, root, files.Count, total);
                        fc.SetSizes(sizes);
                        for (int i = 0; i < ids.Length; i++) sendFolders[ids[i]] = fc;
                        statusRight.Text = "正在发送文件夹 " + root;
                    });
                }
                catch (Exception) { }
            });
        }

        static void CollectFiles(string dir, string relDir, List<string> files, List<string> rels,
            List<long> sizes, out bool truncated)
        {
            const int MaxDepth = 32;
            const int MaxFiles = 5000;
            truncated = false;
            try
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
                Queue<FolderWalkNode> q = new Queue<FolderWalkNode>();
                q.Enqueue(new FolderWalkNode { Dir = dir, Rel = relDir, Depth = 0 });
                while (q.Count > 0)
                {
                    FolderWalkNode cur = q.Dequeue();
                    try
                    {
                        foreach (string f in Directory.EnumerateFiles(cur.Dir))
                        {
                            if (files.Count >= MaxFiles) { truncated = true; return; }
                            try
                            {
                                FileInfo fi = new FileInfo(f);
                                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                                files.Add(f);
                                rels.Add(cur.Rel + "/" + fi.Name);
                                sizes.Add(fi.Length);
                            }
                            catch (Exception) { }
                        }
                        if (cur.Depth >= MaxDepth)
                        {
                            try
                            {
                                foreach (string ignored in Directory.EnumerateDirectories(cur.Dir))
                                {
                                    truncated = true;
                                    break;
                                }
                            }
                            catch (Exception) { }
                            continue;
                        }
                        foreach (string d in Directory.EnumerateDirectories(cur.Dir))
                        {
                            try
                            {
                                if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue;
                                q.Enqueue(new FolderWalkNode
                                {
                                    Dir = d,
                                    Rel = cur.Rel + "/" + Path.GetFileName(d),
                                    Depth = cur.Depth + 1
                                });
                            }
                            catch (Exception) { }
                        }
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        void AddSendCard(int id, string path)
        {
            string name = Path.GetFileName(path);
            long size = 0;
            try { size = new FileInfo(path).Length; } catch (Exception) { }
            FileCard card;
            if (!sendCards.TryGetValue(id, out card))
            {
                card = new FileCard(this, true, name, size);
                sendCards[id] = card;
            }
        }

        void OnSendBegin(int id, string name, long size)
        {
            FolderCard fc;
            if (sendFolders.TryGetValue(id, out fc)) return;
            FileCard card;
            if (!sendCards.TryGetValue(id, out card))
            {
                card = new FileCard(this, true, name, size);
                sendCards[id] = card;
            }
            card.SetProgress(0);
            card.SetStatus("准备发送");
            statusRight.Text = "正在发送 " + name;
        }

        void OnSendProgress(int id, string name, int percent)
        {
            FolderCard fc;
            if (sendFolders.TryGetValue(id, out fc))
            {
                fc.Progress(id, name, percent);
                statusRight.Text = "正在发送 " + name + " " + percent + "%";
                return;
            }
            FileCard card;
            if (!sendCards.TryGetValue(id, out card))
            {
                card = new FileCard(this, true, name, 0);
                sendCards[id] = card;
            }
            card.SetProgress(percent);
            card.SetStatus("正在发送 " + percent + "%");
            statusRight.Text = "正在发送 " + name + " " + percent + "%";
        }

        void OnSendDone(int id, string name)
        {
            FolderCard fc;
            if (sendFolders.TryGetValue(id, out fc))
            {
                fc.Done(id);
                statusRight.Text = "已发出：" + name;
                return;
            }
            FileCard card;
            if (!sendCards.TryGetValue(id, out card))
            {
                card = new FileCard(this, true, name, 0);
                sendCards[id] = card;
            }
            card.SetProgress(100);
            card.SetStatus("已发出，等待对方保存");
            statusRight.Text = "已发出：" + name;
        }

        void OnSendFailed(int id, string name, string message)
        {
            FolderCard fc;
            if (sendFolders.TryGetValue(id, out fc))
            {
                fc.Failed(id);
                statusRight.Text = "发送失败：" + name;
                return;
            }
            FileCard card;
            if (!sendCards.TryGetValue(id, out card))
            {
                card = new FileCard(this, true, name, 0);
                sendCards[id] = card;
            }
            card.SetStatus("发送失败：" + message);
            statusRight.Text = "发送失败：" + name;
        }

        void OnSendRejected(int id, string name, string message)
        {
            FolderCard fc;
            if (sendFolders.TryGetValue(id, out fc))
            {
                fc.Rejected(id, message);
                statusRight.Text = "对方保存失败：" + name;
                return;
            }
            FileCard card;
            if (sendCards.TryGetValue(id, out card))
            {
                card.SetStatus("对方保存失败：" + message);
            }
            statusRight.Text = "对方保存失败：" + name;
        }

        // ── 接收 ───────────────────────────────────────────────────

        void OnReceiveBegin(int id, string name, long size)
        {
            FileCard card;
            bool first = !recvCards.TryGetValue(id, out card);
            if (first)
            {
                card = new FileCard(this, false, name, size);
                recvCards[id] = card;
            }
            card.SetProgress(0);
            card.SetStatus("正在接收 0%");
            statusRight.Text = "正在接收 " + name + " 0%";
            if (first && ChatFiles.NeedsConfirm(name, size))
                AddSystem("安全提示：高危/大文件 " + name + " 已通过确认并开始接收，仅保存不会自动运行。");
        }

        void OnReceiveProgress(int id, string name, int percent)
        {
            FileCard card;
            if (!recvCards.TryGetValue(id, out card)) return;
            card.SetProgress(percent);
            card.SetStatus("正在接收 " + percent + "%");
            statusRight.Text = "正在接收 " + name + " " + percent + "%";
        }

        void OnReceiveDone(int id, string name, string path)
        {
            FileCard card;
            if (!recvCards.TryGetValue(id, out card))
            {
                card = new FileCard(this, false, name, 0);
                recvCards[id] = card;
            }
            card.SetProgress(100);
            if (string.IsNullOrEmpty(path))
            {
                card.SetStatus("已拖放至目标窗口");
                statusRight.Text = "已放置 " + name;
                return;
            }
            string savedDir = Path.GetDirectoryName(path);
            card.SetStatus(string.IsNullOrEmpty(savedDir) ? "已保存" : "已保存到 " + savedDir);
            card.AddOpenActions(path);
            if (ChatFiles.IsImage(name)) card.SetImage(path);
            statusRight.Text = "已保存 " + name;
        }

        void OnReceiveFailed(int id, string name, string message)
        {
            FileCard card;
            if (!recvCards.TryGetValue(id, out card))
            {
                card = new FileCard(this, false, name, 0);
                recvCards[id] = card;
            }
            card.SetStatus("接收失败：" + message);
            statusRight.Text = "接收失败：" + name;
        }

        void OnReceiveCancelled(int id, string name, string reason)
        {
            FileCard card;
            if (!recvCards.TryGetValue(id, out card)) return;
            card.SetStatus(reason);
            statusRight.Text = reason + "：" + name;
        }

        // ── 连接/系统 ──────────────────────────────────────────────

        void OnPeerText(string text)
        {
            AddBubble(false, peer, text);
        }

        void OnSystemMessage(string text)
        {
            AddSystem(text);
        }

        void OnPeerClosed()
        {
            if (peerClosed) return;
            peerClosed = true;
            PeerInitiatedClose = true;
            offlineBanner.Visibility = Visibility.Visible;
            input.IsEnabled = false;
            btnSend.IsEnabled = false;
            btnFile.IsEnabled = false;
            connChipText.Text = "已断开";
            connChip.Background = Theme.Brush("chipOff");
            connChip.BorderBrush = Theme.Brush("chipOffBorder");
            connChipText.Foreground = Theme.Brush("muted");
            statusDot.Fill = Theme.Brush("faint");
            statusLeft.Text = "已断开 · 窗口保留";
            statusRight.Text = "已断开";
            AddSystem("对方已断开聊天。");
        }

        // ── 拖放/文件夹 ────────────────────────────────────────────

        void OnDragEnter(object sender, DragEventArgs e)
        {
            if (peerClosed) return;
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                dropOverlay.Visibility = Visibility.Visible;
            }
            else e.Effects = DragDropEffects.None;
            e.Handled = true;
        }

        void OnDragOver(object sender, DragEventArgs e)
        {
            if (peerClosed) return;
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        void OnDragLeave(object sender, DragEventArgs e)
        {
            dropOverlay.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }

        void OnDrop(object sender, DragEventArgs e)
        {
            dropOverlay.Visibility = Visibility.Collapsed;
            if (peerClosed) return;
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null && files.Length > 0) SendPaths(files);
            e.Handled = true;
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

        void OpenPath(string path)
        {
            // UI-12: 可执行/脚本/快捷方式必须经显式二次确认（默认选否）才允许打开执行。
            if (ChatFiles.NeedsConfirm(Path.GetFileName(path), 0) &&
                MessageBox.Show(this,
                    "「" + Path.GetFileName(path) + "」属于可执行或脚本文件，直接打开会执行其中代码。\r\n确定要打开吗？",
                    "安全确认", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            if (!ShellLauncher.OpenFile(path)) AddSystem("打开失败：路径无效或不存在。");
        }

        void OpenContaining(string path)
        {
            if (!ShellLauncher.SelectInExplorer(path)) AddSystem("打开失败：路径无效或不存在。");
        }

        // ── 卡片 ───────────────────────────────────────────────────

        internal sealed class FileCard
        {
            readonly ChatWindow owner;
            readonly Border row;
            readonly ProgressBar bar;
            readonly TextBlock status;
            readonly StackPanel actions;
            readonly Image thumb;

            public FileCard(ChatWindow owner, bool own, string name, long size)
            {
                this.owner = owner;
                row = new Border();
                row.Margin = new Thickness(0, 4, 0, 4);
                row.HorizontalAlignment = own ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                row.MaxWidth = 560;
                StackPanel wrap = new StackPanel();

                Border card = new Border();
                card.Background = Theme.Brush(own ? "ownCard" : "surface");
                card.BorderBrush = own ? Theme.Brush("ownBubbleBorder") : Theme.Brush("border");
                card.BorderThickness = new Thickness(1);
                card.CornerRadius = new CornerRadius(10);
                card.Padding = new Thickness(12, 10, 12, 10);
                card.MinWidth = 260;
                StackPanel body = new StackPanel();
                card.Child = body;

                StackPanel main = new StackPanel();
                main.Orientation = Orientation.Horizontal;
                Border icon = new Border();
                icon.Width = 34;
                icon.Height = 34;
                icon.CornerRadius = new CornerRadius(8);
                icon.Background = Theme.Brush("accentSoft");
                TextBlock iconText = new TextBlock();
                iconText.Text = "📄";
                iconText.FontSize = 17;
                iconText.HorizontalAlignment = HorizontalAlignment.Center;
                iconText.VerticalAlignment = VerticalAlignment.Center;
                icon.Child = iconText;
                main.Children.Add(icon);
                StackPanel texts = new StackPanel();
                texts.Margin = new Thickness(10, 0, 0, 0);
                TextBlock nameBlock = new TextBlock();
                nameBlock.Text = name;
                nameBlock.FontSize = 12.5;
                nameBlock.FontWeight = FontWeights.SemiBold;
                nameBlock.Foreground = Theme.Brush("text");
                nameBlock.TextWrapping = TextWrapping.Wrap;
                texts.Children.Add(nameBlock);
                TextBlock sizeBlock = new TextBlock();
                sizeBlock.Text = ChatFiles.FormatSize(size);
                sizeBlock.FontSize = 11;
                sizeBlock.Foreground = Theme.Brush("muted");
                sizeBlock.Margin = new Thickness(0, 3, 0, 0);
                texts.Children.Add(sizeBlock);
                main.Children.Add(texts);
                body.Children.Add(main);

                thumb = new Image();
                thumb.Stretch = Stretch.Uniform;
                thumb.MaxHeight = 160;
                thumb.HorizontalAlignment = HorizontalAlignment.Left;
                thumb.Margin = new Thickness(0, 8, 0, 0);
                thumb.Visibility = Visibility.Collapsed;
                body.Children.Add(thumb);

                bar = new ProgressBar();
                bar.Height = 4;
                bar.Maximum = 100;
                bar.Foreground = Theme.Brush("accent");
                bar.Background = Theme.Brush("surface3");
                bar.BorderThickness = new Thickness(0);
                bar.Margin = new Thickness(0, 8, 0, 0);
                body.Children.Add(bar);

                status = new TextBlock();
                status.FontSize = 11;
                status.Foreground = Theme.Brush("muted");
                status.TextWrapping = TextWrapping.Wrap;
                status.Margin = new Thickness(0, 6, 0, 0);
                status.Text = "准备中";
                body.Children.Add(status);

                actions = new StackPanel();
                actions.Orientation = Orientation.Horizontal;
                actions.Margin = new Thickness(0, 8, 0, 0);
                body.Children.Add(actions);

                wrap.Children.Add(card);
                TextBlock meta = new TextBlock();
                meta.Text = (own ? "我" : owner.peer) + " · " + ChatWindow.Time();
                meta.FontSize = 10.5;
                meta.Foreground = Theme.Brush("muted");
                meta.Margin = new Thickness(2, 4, 2, 0);
                meta.HorizontalAlignment = own ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                wrap.Children.Add(meta);
                row.Child = wrap;

                owner.messages.Children.Add(row);
                owner.HideEmpty();
                owner.ScrollToEnd();
            }

            public void SetProgress(int percent)
            {
                if (percent < 0) percent = 0;
                if (percent > 100) percent = 100;
                bar.Value = percent;
            }

            public void SetStatus(string text)
            {
                status.Text = text ?? "";
                owner.ScrollToEnd();
            }

            public void AddOpenActions(string path)
            {
                actions.Children.Clear();
                Button open = ChatWindow.MakeSmallButton("打开文件");
                open.Click += delegate { owner.OpenPath(path); };
                actions.Children.Add(open);
                Button folder = ChatWindow.MakeSmallButton("打开所在文件夹");
                folder.Margin = new Thickness(8, 0, 0, 0);
                folder.Click += delegate { owner.OpenContaining(path); };
                actions.Children.Add(folder);
                owner.ScrollToEnd();
            }

            public void SetImage(string path)
            {
                try
                {
                    BitmapImage bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.DecodePixelWidth = 320;
                    bi.UriSource = new Uri(path);
                    bi.EndInit();
                    thumb.Source = bi;
                    thumb.Visibility = Visibility.Visible;
                    owner.ScrollToEnd();
                }
                catch (Exception) { }
            }
        }

        internal sealed class FolderCard
        {
            readonly ChatWindow owner;
            readonly Border row;
            readonly ProgressBar bar;
            readonly TextBlock status;
            readonly Dictionary<int, int> pct = new Dictionary<int, int>();
            readonly Dictionary<int, long> sizes;
            readonly int count;
            readonly long total;
            int done;
            int failed;

            public FolderCard(ChatWindow owner, string name, int count, long total)
            {
                this.owner = owner;
                this.count = count;
                this.total = total;
                this.sizes = new Dictionary<int, long>();
                row = new Border();
                row.Margin = new Thickness(0, 4, 0, 4);
                row.HorizontalAlignment = HorizontalAlignment.Right;
                row.MaxWidth = 560;
                StackPanel wrap = new StackPanel();
                Border card = new Border();
                card.Background = Theme.Brush("ownCard");
                card.BorderBrush = Theme.Brush("ownBubbleBorder");
                card.BorderThickness = new Thickness(1);
                card.CornerRadius = new CornerRadius(10);
                card.Padding = new Thickness(12, 10, 12, 10);
                card.MinWidth = 260;
                StackPanel body = new StackPanel();
                card.Child = body;

                StackPanel main = new StackPanel();
                main.Orientation = Orientation.Horizontal;
                Border icon = new Border();
                icon.Width = 34;
                icon.Height = 34;
                icon.CornerRadius = new CornerRadius(8);
                icon.Background = Theme.Brush("accentSoft");
                TextBlock iconText = new TextBlock();
                iconText.Text = "📁";
                iconText.FontSize = 17;
                iconText.HorizontalAlignment = HorizontalAlignment.Center;
                iconText.VerticalAlignment = VerticalAlignment.Center;
                icon.Child = iconText;
                main.Children.Add(icon);
                StackPanel texts = new StackPanel();
                texts.Margin = new Thickness(10, 0, 0, 0);
                TextBlock nameBlock = new TextBlock();
                nameBlock.Text = name;
                nameBlock.FontSize = 12.5;
                nameBlock.FontWeight = FontWeights.SemiBold;
                nameBlock.Foreground = Theme.Brush("text");
                nameBlock.TextWrapping = TextWrapping.Wrap;
                texts.Children.Add(nameBlock);
                TextBlock sizeBlock = new TextBlock();
                sizeBlock.Text = count + " 个文件 · " + ChatFiles.FormatSize(total);
                sizeBlock.FontSize = 11;
                sizeBlock.Foreground = Theme.Brush("muted");
                sizeBlock.Margin = new Thickness(0, 3, 0, 0);
                texts.Children.Add(sizeBlock);
                main.Children.Add(texts);
                body.Children.Add(main);

                bar = new ProgressBar();
                bar.Height = 4;
                bar.Maximum = 100;
                bar.Foreground = Theme.Brush("accent");
                bar.Background = Theme.Brush("surface3");
                bar.BorderThickness = new Thickness(0);
                bar.Margin = new Thickness(0, 8, 0, 0);
                body.Children.Add(bar);

                status = new TextBlock();
                status.FontSize = 11;
                status.Foreground = Theme.Brush("muted");
                status.TextWrapping = TextWrapping.Wrap;
                status.Margin = new Thickness(0, 6, 0, 0);
                status.Text = "准备发送";
                body.Children.Add(status);

                wrap.Children.Add(card);
                TextBlock meta = new TextBlock();
                meta.Text = "我 · " + ChatWindow.Time();
                meta.FontSize = 10.5;
                meta.Foreground = Theme.Brush("muted");
                meta.Margin = new Thickness(2, 4, 2, 0);
                meta.HorizontalAlignment = HorizontalAlignment.Right;
                wrap.Children.Add(meta);
                row.Child = wrap;
                owner.messages.Children.Add(row);
                owner.HideEmpty();
                owner.ScrollToEnd();
            }

            public void Progress(int id, string name, int percent)
            {
                pct[id] = percent;
                long sent = 0;
                foreach (KeyValuePair<int, int> kv in pct)
                {
                    long sz;
                    if (sizes.TryGetValue(kv.Key, out sz)) sent += sz * kv.Value / 100;
                }
                double p = total > 0 ? sent * 100.0 / total : 0;
                bar.Value = p > 100 ? 100 : p;
                status.Text = string.Format("正在发送 {0} {1}%（{2}/{3}）", name, percent, Math.Min(done + 1, count), count);
                owner.ScrollToEnd();
            }

            public void SetSizes(Dictionary<int, long> map)
            {
                sizes.Clear();
                foreach (KeyValuePair<int, long> kv in map) sizes[kv.Key] = kv.Value;
            }

            public void Done(int id)
            {
                pct[id] = 100;
                done++;
                if (done >= count)
                {
                    bar.Value = 100;
                    status.Text = string.Format("已发出，等待对方保存（{0} 个文件）", count);
                }
                owner.ScrollToEnd();
            }

            public void Failed(int id)
            {
                failed++;
                status.Text = string.Format("部分发送失败（{0}/{1}）", failed, count);
                owner.ScrollToEnd();
            }

            public void Rejected(int id, string message)
            {
                status.Text = "对方保存失败：" + message;
                owner.ScrollToEnd();
            }
        }
    }
}
