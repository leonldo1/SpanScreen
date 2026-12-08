using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Shapes = System.Windows.Shapes;
using WinForms = System.Windows.Forms;

namespace NewLanVnc
{
    /// <summary>
    /// 受控端主界面（单列极简版，5.3 UI 定稿）：
    /// 状态区 → 连接信息 → 一键复制 → 一个主按钮 → 折叠高级设置。
    /// 服务模式关窗只退出面板；普通模式关窗到托盘；停止协助必须显式操作。
    /// </summary>
    internal sealed class MainWindow : Window
    {
        ServerController c;
        bool serviceMode;
        bool serviceInstallTried;
        bool busy;
        bool exiting;
        bool pendingClose;
        volatile bool cleaned;
        bool failedState;
        bool viewerBalloonShown;
        bool trayBalloonShown;
        ServerState state = ServerState.Idle;
        int viewerCount;
        readonly List<IpInfo> ips = new List<IpInfo>();
        string primaryIp = "";
        static readonly string AppVersion = typeof(MainWindow).Assembly.GetName().Version.ToString(4);

        // 顶栏
        Border modeChip;
        TextBlock modeChipText;
        TextBlock versionText;
        // 状态区
        Border hero;
        Shapes.Ellipse heroDot;
        TextBlock heroStatus;
        TextBlock heroSub;
        TextBlock heroRemain;
        TextBlock heroModeHint;
        // 提示条
        Border errorBanner;
        TextBlock errorText;
        Border noticeBanner;
        TextBlock noticeText;
        // 连接信息
        TextBox primaryAddress;
        TextBox primaryPassword;
        TextBlock otherToggle;
        StackPanel otherPanel;
        TextBlock portHint;
        // 动作
        Button btnCopy;
        Button btnMain;
        ProgressBar progress;
        TextBlock actionHint;
        CheckBox allowExtend;
        // 高级设置
        TextBlock advancedToggle;
        Border advancedCard;
        TextBox portBox;
        TextBlock portError;
        ComboBox lifetimeCombo;
        StackPanel customPanel;
        TextBox customHoursBox;
        Grid lifeRow;
        Grid lifeNormalRow;
        TextBlock lifetimeHint;
        TextBlock viewPwState;
        Button btnPw;
        Button btnViewPw;
        // 底栏/提示
        TextBlock closeHint;
        Border toast;
        TextBlock toastText;
        DispatcherTimer toastTimer;
        // 计时器/托盘
        DispatcherTimer clipTimer;
        DispatcherTimer viewerTimer;
        DispatcherTimer serviceTimer;
        WinForms.NotifyIcon tray;
        WinForms.ToolStripMenuItem trayStopItem;
        TaskbarHook trayHook;
        EventWaitHandle showEvent;
        Thread showThread;

        public MainWindow()
        {
            serviceMode = !Program.NoElevate && ServiceInstaller.IsInstalled;
            Title = ServerController.Title;   // 固定标题：单实例查找/测试依赖它
            Width = 720;
            Height = 680;
            MinWidth = 640;
            MinHeight = 600;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Theme.Background;
            FontFamily = Theme.Font;
            FontSize = 13;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            Theme.Id(this, "MainWindow");

            BuildUi();

            portBox.Text = (serviceMode ? RegStore.ReadServicePort() : RegStore.ReadPort()).ToString();
            lifetimeCombo.SelectedIndex = 0;

            clipTimer = new DispatcherTimer();
            clipTimer.Interval = TimeSpan.FromMilliseconds(500);
            clipTimer.Tick += delegate
            {
                if (!serviceMode && c != null && c.State == ServerState.Running) c.Clipboard.Poll();
            };

            viewerTimer = new DispatcherTimer();
            viewerTimer.Interval = TimeSpan.FromSeconds(2);
            viewerTimer.Tick += delegate { PollViewers(); };

            serviceTimer = new DispatcherTimer();
            serviceTimer.Interval = TimeSpan.FromSeconds(3);
            serviceTimer.Tick += delegate { PollService(); };

            toastTimer = new DispatcherTimer();
            toastTimer.Interval = TimeSpan.FromSeconds(2.5);
            toastTimer.Tick += delegate
            {
                toastTimer.Stop();
                if (toast != null) toast.Visibility = Visibility.Collapsed;
            };

            // 单实例唤起：第二次双击 exe 时，第二个进程 Set 这个事件，本进程自己 Show()。
            try
            {
                showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ServerController.ShowEventName);
                showThread = new Thread(ShowEventLoop);
                showThread.IsBackground = true;
                showThread.Start();
            }
            catch (Exception) { showEvent = null; }

            if (!serviceMode) CreateTray();

            Loaded += OnLoaded;
            Closing += OnClosing;
            Closed += OnClosed;
            SourceInitialized += OnSourceInitialized;
            SetState(ServerState.Idle);
        }

        public void Attach(ServerController controller)
        {
            c = controller;
            c.EventReceived += OnEvent;
            UpdateViewPwButton();
            if (!serviceMode) c.Chat.FileReceived += OnChatFileReceived;
        }

        void OnSourceInitialized(object sender, EventArgs e)
        {
            // 窗口消息兜底：旧版本没有命名事件时仍能唤起。
            uint showMsg = NativeMethods.RegisterWindowMessageW("NewLanVncShowMainWindow");
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            HwndSource src = HwndSource.FromHwnd(hwnd);
            if (src == null) return;
            src.AddHook(delegate(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
            {
                if (showMsg != 0 && msg == (int)showMsg)
                {
                    handled = true;
                    Dispatcher.BeginInvoke((Action)ShowFromTray);
                }
                return IntPtr.Zero;
            });
        }

        void ShowEventLoop()
        {
            while (!cleaned)
            {
                try
                {
                    if (!showEvent.WaitOne(500)) continue;
                }
                catch (Exception) { return; }
                if (cleaned) return;
                try { Dispatcher.BeginInvoke((Action)ShowFromTray); }
                catch (Exception) { }
            }
        }

        // ── 布局 ───────────────────────────────────────────────────

        void BuildUi()
        {
            Grid root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Content = root;

            Border header = BuildHeader();
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            ScrollViewer scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            scroll.Padding = new Thickness(20, 16, 20, 10);
            Grid.SetRow(scroll, 1);
            root.Children.Add(scroll);

            StackPanel content = new StackPanel();
            hero = BuildHero();
            content.Children.Add(hero);
            content.Children.Add(BuildBanners());
            content.Children.Add(BuildInfoCard());
            content.Children.Add(BuildActions());
            content.Children.Add(BuildAdvanced());
            scroll.Content = content;

            Border footer = BuildFooter();
            Grid.SetRow(footer, 2);
            root.Children.Add(footer);

            toast = new Border();
            toast.Background = new SolidColorBrush(Color.FromArgb(235, 25, 28, 33));
            toast.CornerRadius = new CornerRadius(999);
            toast.Padding = new Thickness(14, 6, 14, 6);
            toast.HorizontalAlignment = HorizontalAlignment.Center;
            toast.VerticalAlignment = VerticalAlignment.Bottom;
            toast.Margin = new Thickness(0, 0, 0, 50);
            toast.IsHitTestVisible = false;
            toast.Visibility = Visibility.Collapsed;
            Grid.SetRowSpan(toast, 3);
            Panel.SetZIndex(toast, 100);
            toastText = new TextBlock();
            toastText.Foreground = Brushes.White;
            toastText.FontSize = 12;
            toast.Child = toastText;
            root.Children.Add(toast);
        }

        Border BuildHeader()
        {
            Border header = new Border();
            header.Background = Brushes.White;
            header.BorderBrush = Theme.Border;
            header.BorderThickness = new Thickness(0, 0, 0, 1);
            header.Padding = new Thickness(20, 14, 20, 14);

            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Child = g;

            StackPanel brand = new StackPanel();
            brand.Orientation = Orientation.Horizontal;
            brand.VerticalAlignment = VerticalAlignment.Center;
            TextBlock name = new TextBlock();
            name.Text = "SpanScreen";
            name.FontSize = 18;
            name.FontWeight = FontWeights.SemiBold;
            name.Foreground = Theme.Text;
            brand.Children.Add(name);
            TextBlock sub = new TextBlock();
            sub.Text = "被控端";
            sub.FontSize = 12;
            sub.Foreground = Theme.Muted;
            sub.Margin = new Thickness(8, 0, 0, 1);
            sub.VerticalAlignment = VerticalAlignment.Bottom;
            brand.Children.Add(sub);
            Grid.SetColumn(brand, 0);
            g.Children.Add(brand);

            StackPanel right = new StackPanel();
            right.Orientation = Orientation.Horizontal;
            right.HorizontalAlignment = HorizontalAlignment.Right;
            right.VerticalAlignment = VerticalAlignment.Center;

            modeChip = new Border();
            modeChip.CornerRadius = new CornerRadius(999);
            modeChip.Padding = new Thickness(10, 4, 10, 4);
            modeChip.BorderThickness = new Thickness(1);
            modeChip.Background = Theme.GreenSoft;
            modeChip.BorderBrush = Theme.Green;
            Theme.Id(modeChip, "ModeChip");
            modeChipText = new TextBlock();
            modeChipText.Text = "服务模式";
            modeChipText.FontSize = 11;
            modeChipText.Foreground = Theme.Green;
            modeChip.Child = modeChipText;
            right.Children.Add(modeChip);

            versionText = new TextBlock();
            versionText.Text = "v" + AppVersion;
            versionText.FontSize = 11;
            versionText.Foreground = Theme.Muted;
            versionText.VerticalAlignment = VerticalAlignment.Center;
            versionText.Margin = new Thickness(12, 0, 0, 0);
            Theme.Id(versionText, "VersionText");
            right.Children.Add(versionText);
            Grid.SetColumn(right, 2);
            g.Children.Add(right);
            return header;
        }

        Border BuildHero()
        {
            Border h = new Border();
            h.Background = Brushes.White;
            h.BorderBrush = Theme.Border;
            h.BorderThickness = new Thickness(1);
            h.CornerRadius = new CornerRadius(10);
            h.Padding = new Thickness(16, 14, 20, 14);
            h.Margin = new Thickness(0, 0, 0, 14);
            h.MinHeight = 92;
            Theme.Id(h, "Hero");

            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            h.Child = g;

            StackPanel left = new StackPanel();
            StackPanel line = new StackPanel();
            line.Orientation = Orientation.Horizontal;
            heroDot = new Shapes.Ellipse();
            heroDot.Width = 10;
            heroDot.Height = 10;
            heroDot.Fill = Theme.GrayDot;
            heroDot.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(heroDot);
            heroStatus = new TextBlock();
            heroStatus.Text = "待命";
            heroStatus.FontSize = 22;
            heroStatus.FontWeight = FontWeights.SemiBold;
            heroStatus.Foreground = Theme.Text;
            heroStatus.Margin = new Thickness(10, 0, 0, 0);
            Theme.Id(heroStatus, "StatusText");
            line.Children.Add(heroStatus);
            left.Children.Add(line);
            heroSub = new TextBlock();
            heroSub.Text = "尚未开始远程协助";
            heroSub.FontSize = 13;
            heroSub.Foreground = Theme.Muted;
            heroSub.Margin = new Thickness(20, 5, 0, 0);
            Theme.Id(heroSub, "StatusSub");
            left.Children.Add(heroSub);
            Grid.SetColumn(left, 0);
            g.Children.Add(left);

            StackPanel r = new StackPanel();
            r.HorizontalAlignment = HorizontalAlignment.Right;
            r.VerticalAlignment = VerticalAlignment.Center;
            heroRemain = new TextBlock();
            heroRemain.Text = "未启动";
            heroRemain.FontSize = 13;
            heroRemain.FontWeight = FontWeights.SemiBold;
            heroRemain.Foreground = Theme.Text;
            heroRemain.TextAlignment = TextAlignment.Right;
            Theme.Id(heroRemain, "RemainingText");
            r.Children.Add(heroRemain);
            heroModeHint = new TextBlock();
            heroModeHint.Text = "服务模式 · 重启后仍有效";
            heroModeHint.FontSize = 11;
            heroModeHint.Foreground = Theme.Muted;
            heroModeHint.TextAlignment = TextAlignment.Right;
            heroModeHint.Margin = new Thickness(0, 5, 0, 0);
            r.Children.Add(heroModeHint);
            Grid.SetColumn(r, 1);
            g.Children.Add(r);
            return h;
        }

        StackPanel BuildBanners()
        {
            StackPanel sp = new StackPanel();
            errorBanner = new Border();
            errorBanner.Background = Theme.RedSoft;
            errorBanner.BorderBrush = Theme.Red;
            errorBanner.BorderThickness = new Thickness(1);
            errorBanner.CornerRadius = new CornerRadius(8);
            errorBanner.Padding = new Thickness(14, 10, 14, 10);
            errorBanner.Margin = new Thickness(0, 0, 0, 12);
            errorBanner.Visibility = Visibility.Collapsed;
            errorText = new TextBlock();
            errorText.FontSize = 12.5;
            errorText.Foreground = Theme.Red;
            errorText.TextWrapping = TextWrapping.Wrap;
            Theme.Id(errorText, "ErrorText");
            errorBanner.Child = errorText;
            sp.Children.Add(errorBanner);

            noticeBanner = new Border();
            noticeBanner.Background = Theme.AmberSoft;
            noticeBanner.BorderBrush = Theme.Amber;
            noticeBanner.BorderThickness = new Thickness(1);
            noticeBanner.CornerRadius = new CornerRadius(8);
            noticeBanner.Padding = new Thickness(14, 10, 14, 10);
            noticeBanner.Margin = new Thickness(0, 0, 0, 12);
            noticeBanner.Visibility = Visibility.Collapsed;
            noticeText = new TextBlock();
            noticeText.FontSize = 12.5;
            noticeText.Foreground = Theme.Amber;
            noticeText.TextWrapping = TextWrapping.Wrap;
            Theme.Id(noticeText, "NoticeText");
            noticeBanner.Child = noticeText;
            sp.Children.Add(noticeBanner);
            return sp;
        }

        Border BuildInfoCard()
        {
            Border card = Theme.CardBox();
            StackPanel sp = new StackPanel();
            card.Child = sp;

            Grid head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBlock title = new TextBlock();
            title.Text = "连接信息";
            title.FontSize = 13;
            title.FontWeight = FontWeights.SemiBold;
            title.Foreground = Theme.Text;
            head.Children.Add(title);
            TextBlock refresh = new TextBlock();
            refresh.Text = "刷新地址";
            refresh.FontSize = 12;
            refresh.Foreground = Theme.Accent;
            refresh.Cursor = Cursors.Hand;
            refresh.VerticalAlignment = VerticalAlignment.Center;
            refresh.MouseLeftButtonUp += delegate
            {
                RefreshIps(CurrentPort());
                SetFooter("地址已刷新。");
            };
            Grid.SetColumn(refresh, 1);
            head.Children.Add(refresh);
            sp.Children.Add(head);

            sp.Children.Add(Theme.Label("连接地址"));
            primaryAddress = MonoValue(20);
            Theme.Id(primaryAddress, "PrimaryAddress");
            sp.Children.Add(primaryAddress);

            sp.Children.Add(Theme.Label("连接密码"));
            primaryPassword = MonoValue(20);
            Theme.Id(primaryPassword, "PrimaryPassword");
            sp.Children.Add(primaryPassword);

            otherToggle = BuildFoldToggle("其他地址（0 个） ▼");
            sp.Children.Add(otherToggle);
            otherPanel = new StackPanel();
            otherPanel.Visibility = Visibility.Collapsed;
            sp.Children.Add(otherPanel);

            otherToggle.MouseLeftButtonUp += delegate { ToggleFold(otherToggle, otherPanel, "其他地址"); };
            return card;
        }

        TextBlock BuildFoldToggle(string text)
        {
            TextBlock t = new TextBlock();
            t.Text = text;
            t.FontSize = 12;
            t.Foreground = Theme.Muted;
            t.Cursor = Cursors.Hand;
            t.Margin = new Thickness(0, 12, 0, 0);
            t.Padding = new Thickness(0, 10, 0, 0);
            return t;
        }

        void ToggleFold(TextBlock toggle, StackPanel panel, string label)
        {
            bool show = panel.Visibility != Visibility.Visible;
            panel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (label == "其他地址")
                toggle.Text = string.Format("其他地址（{0} 个） {1}", Math.Max(0, ips.Count - 1), show ? "▲" : "▼");
            else
                toggle.Text = label + (show ? " ▲" : " ▼");
        }

        StackPanel BuildActions()
        {
            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(0, 0, 0, 0);

            btnCopy = Theme.Button("一键复制连接信息", false);
            btnCopy.Height = 38;
            btnCopy.Margin = new Thickness(0, 0, 0, 9);
            btnCopy.Click += delegate { Copy(); };
            Theme.Id(btnCopy, "CopyButton");
            sp.Children.Add(btnCopy);

            btnMain = Theme.Button("启动协助", true);
            btnMain.Height = 48;
            btnMain.FontSize = 15;
            btnMain.Click += delegate { MainClick(); };
            Theme.Id(btnMain, "StartButton");
            sp.Children.Add(btnMain);

            progress = new ProgressBar();
            progress.Height = 3;
            progress.IsIndeterminate = true;
            progress.Foreground = Theme.Accent;
            progress.Background = Theme.Border;
            progress.BorderThickness = new Thickness(0);
            progress.Margin = new Thickness(0, 3, 0, 0);
            progress.Visibility = Visibility.Collapsed;
            sp.Children.Add(progress);

            allowExtend = new CheckBox();
            allowExtend.Content = "允许作为扩展屏（启动协助后勾选，需保持本机登录）";
            allowExtend.FontSize = 12;
            allowExtend.Foreground = Theme.Muted;
            allowExtend.IsChecked = DisplayConsent.Allow;
            allowExtend.Margin = new Thickness(0, 10, 0, 0);
            allowExtend.HorizontalAlignment = HorizontalAlignment.Center;
            allowExtend.ToolTip = "勾选后，连接本机的控制端可以把本机屏幕当作扩展屏；取消勾选会立即关闭正在使用的扩展屏。";
            Theme.Id(allowExtend, "AllowExtendCheck");
            allowExtend.Checked += delegate
            {
                DisplayConsent.Set(true);
            };
            allowExtend.Unchecked += delegate
            {
                DisplayConsent.Set(false);
                try { if (c != null && c.Display != null) c.Display.StopAll(); } catch (Exception) { }
            };
            sp.Children.Add(allowExtend);

            actionHint = new TextBlock();
            actionHint.Text = "启动后对方才能连接，届时可复制。";
            actionHint.FontSize = 11;
            actionHint.Foreground = Theme.Muted;
            actionHint.TextAlignment = TextAlignment.Center;
            actionHint.TextWrapping = TextWrapping.Wrap;
            actionHint.Margin = new Thickness(0, 8, 0, 0);
            actionHint.MinHeight = 16;
            Theme.Id(actionHint, "ActionHint");
            sp.Children.Add(actionHint);
            return sp;
        }

        StackPanel BuildAdvanced()
        {
            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(0, 12, 0, 0);

            advancedToggle = new TextBlock();
            advancedToggle.Text = "高级设置 ▼";
            advancedToggle.FontSize = 13;
            advancedToggle.FontWeight = FontWeights.Medium;
            advancedToggle.Foreground = Theme.Accent;
            advancedToggle.Cursor = Cursors.Hand;
            advancedToggle.Padding = new Thickness(0, 6, 0, 6);
            Theme.Id(advancedToggle, "AdvancedToggle");
            advancedToggle.MouseLeftButtonUp += delegate { ToggleAdvanced(); };
            sp.Children.Add(advancedToggle);

            advancedCard = Theme.CardBox();
            advancedCard.Margin = new Thickness(0, 8, 0, 0);
            advancedCard.Visibility = Visibility.Collapsed;
            StackPanel body = new StackPanel();
            advancedCard.Child = body;

            body.Children.Add(Theme.Label("服务端口"));
            Grid portRow = new Grid();
            portRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            portRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            portBox = new TextBox();
            portBox.Width = 90;
            portBox.Height = 30;
            portBox.MaxLength = 5;
            portBox.Padding = new Thickness(6, 4, 6, 4);
            portBox.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter) { e.Handled = true; CommitPort(); }
            };
            portBox.LostFocus += delegate { CommitPort(); };
            Theme.Id(portBox, "PortBox");
            Grid.SetColumn(portBox, 0);
            portRow.Children.Add(portBox);
            portHint = new TextBlock();
            portHint.Text = "1024–65525，停止后可改";
            portHint.FontSize = 11;
            portHint.Foreground = Theme.Muted;
            portHint.VerticalAlignment = VerticalAlignment.Center;
            portHint.Margin = new Thickness(10, 0, 0, 0);
            Grid.SetColumn(portHint, 1);
            portRow.Children.Add(portHint);
            body.Children.Add(portRow);

            portError = new TextBlock();
            portError.FontSize = 11.5;
            portError.Foreground = Theme.Red;
            portError.TextWrapping = TextWrapping.Wrap;
            portError.Margin = new Thickness(0, 4, 0, 0);
            portError.Visibility = Visibility.Collapsed;
            Theme.Id(portError, "PortError");
            body.Children.Add(portError);

            body.Children.Add(Theme.Label("协助有效期"));
            lifeRow = new Grid();
            lifeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            lifeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            lifetimeCombo = new ComboBox();
            lifetimeCombo.Width = 120;
            lifetimeCombo.Height = 30;
            lifetimeCombo.Items.Add("1 天");
            lifetimeCombo.Items.Add("3 天");
            lifetimeCombo.Items.Add("7 天");
            lifetimeCombo.Items.Add("不限期");
            lifetimeCombo.Items.Add("自定义…");
            Theme.Id(lifetimeCombo, "LifetimeCombo");
            Grid.SetColumn(lifetimeCombo, 0);
            lifeRow.Children.Add(lifetimeCombo);
            lifetimeHint = new TextBlock();
            lifetimeHint.Text = "仅服务模式，下次启动生效";
            lifetimeHint.FontSize = 11;
            lifetimeHint.Foreground = Theme.Muted;
            lifetimeHint.VerticalAlignment = VerticalAlignment.Center;
            lifetimeHint.Margin = new Thickness(10, 0, 0, 0);
            Grid.SetColumn(lifetimeHint, 1);
            lifeRow.Children.Add(lifetimeHint);
            body.Children.Add(lifeRow);

            customPanel = new StackPanel();
            customPanel.Orientation = Orientation.Horizontal;
            customPanel.Margin = new Thickness(0, 6, 0, 0);
            customPanel.Visibility = Visibility.Collapsed;
            customHoursBox = new TextBox();
            customHoursBox.Width = 70;
            customHoursBox.Height = 28;
            customHoursBox.MaxLength = 4;
            customHoursBox.Text = "72";
            customHoursBox.FontSize = 12;
            customPanel.Children.Add(customHoursBox);
            TextBlock hoursHint = new TextBlock();
            hoursHint.Text = "小时（1–8760）";
            hoursHint.FontSize = 11;
            hoursHint.Foreground = Theme.Muted;
            hoursHint.VerticalAlignment = VerticalAlignment.Center;
            hoursHint.Margin = new Thickness(8, 0, 0, 0);
            customPanel.Children.Add(hoursHint);
            body.Children.Add(customPanel);

            lifeNormalRow = new Grid();
            TextBlock normalNote = new TextBlock();
            normalNote.Text = "普通模式不限期（重启/注销后失效）";
            normalNote.FontSize = 11.5;
            normalNote.Foreground = Theme.Muted;
            normalNote.Margin = new Thickness(0, 4, 0, 0);
            lifeNormalRow.Children.Add(normalNote);
            lifeNormalRow.Visibility = Visibility.Collapsed;
            body.Children.Add(lifeNormalRow);

            lifetimeCombo.SelectionChanged += delegate
            {
                if (customPanel == null) return;
                customPanel.Visibility = lifetimeCombo.SelectedIndex == 4
                    ? Visibility.Visible : Visibility.Collapsed;
            };

            body.Children.Add(Theme.Label("主密码"));
            btnPw = Theme.SmallButton("修改…");
            btnPw.HorizontalAlignment = HorizontalAlignment.Left;
            btnPw.Click += delegate { ChangePw(); };
            Theme.Id(btnPw, "PasswordButton");
            body.Children.Add(btnPw);

            body.Children.Add(Theme.Label("仅查看密码"));
            StackPanel viewPwRow = new StackPanel();
            viewPwRow.Orientation = Orientation.Horizontal;
            viewPwState = new TextBlock();
            viewPwState.Text = "未设";
            viewPwState.FontSize = 12;
            viewPwState.Foreground = Theme.Muted;
            viewPwState.VerticalAlignment = VerticalAlignment.Center;
            viewPwState.Margin = new Thickness(0, 0, 10, 0);
            Theme.Id(viewPwState, "ViewOnlyPasswordState");
            viewPwRow.Children.Add(viewPwState);
            btnViewPw = Theme.SmallButton("设置…");
            btnViewPw.Click += delegate { ChangeViewPw(); };
            Theme.Id(btnViewPw, "ViewOnlyPasswordButton");
            viewPwRow.Children.Add(btnViewPw);
            body.Children.Add(viewPwRow);

            body.Children.Add(Theme.Label("接收文件夹"));
            Button folder = Theme.SmallButton("打开");
            folder.HorizontalAlignment = HorizontalAlignment.Left;
            folder.Click += delegate { OpenReceiveFolder(); };
            body.Children.Add(folder);

            sp.Children.Add(advancedCard);
            return sp;
        }

        Border BuildFooter()
        {
            Border footer = new Border();
            footer.Background = Brushes.White;
            footer.BorderBrush = Theme.Border;
            footer.BorderThickness = new Thickness(0, 1, 0, 0);
            footer.Padding = new Thickness(20, 8, 20, 8);
            closeHint = new TextBlock();
            closeHint.FontSize = 11.5;
            closeHint.Foreground = Theme.Muted;
            closeHint.TextTrimming = TextTrimming.CharacterEllipsis;
            closeHint.Text = "关闭窗口只关闭控制面板；系统服务保持安装。";
            Theme.Id(closeHint, "CloseHint");
            footer.Child = closeHint;
            return footer;
        }

        static TextBox MonoValue(double size)
        {
            TextBox t = new TextBox();
            t.IsReadOnly = true;
            t.BorderThickness = new Thickness(0);
            t.Background = Brushes.Transparent;
            t.Padding = new Thickness(0);
            t.FontFamily = new FontFamily("Consolas");
            t.FontSize = size;
            t.Foreground = Theme.Text;
            t.TextWrapping = TextWrapping.NoWrap;
            t.VerticalContentAlignment = VerticalAlignment.Center;
            t.IsTabStop = true;
            return t;
        }

        void ToggleAdvanced()
        {
            bool show = advancedCard.Visibility != Visibility.Visible;
            advancedCard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            advancedToggle.Text = show ? "高级设置 ▲" : "高级设置 ▼";
        }

        // ── 状态与渲染 ─────────────────────────────────────────────

        void SetState(ServerState s)
        {
            state = s;
            busy = s == ServerState.Starting || s == ServerState.Stopping;
            UpdateButtons();
            UpdateHero();
            UpdateModeText();
            HandlePendingClose();

            if (!serviceMode)
            {
                if (s == ServerState.Running)
                {
                    if (!clipTimer.IsEnabled) clipTimer.Start();
                }
                else if (clipTimer.IsEnabled) clipTimer.Stop();
            }
            if (s == ServerState.Running)
            {
                if (!viewerTimer.IsEnabled) viewerTimer.Start();
            }
            else
            {
                if (viewerTimer.IsEnabled) viewerTimer.Stop();
                if (viewerCount != 0)
                {
                    viewerCount = 0;
                    UpdateHero();
                }
            }
        }

        void UpdateHero()
        {
            if (hero == null) return;
            bool viewed = state == ServerState.Running && viewerCount > 0;
            string status;
            string sub;
            Brush dot;
            Brush bg;
            Brush border;
            string hint;
            string action;

            if (state == ServerState.Running && viewed)
            {
                status = string.Format("正在被远程查看（{0}）", viewerCount);
                sub = "对方已连接";
                dot = Theme.Amber;
                bg = Theme.AmberSoft;
                border = Theme.Amber;
                hint = "关闭窗口不会停止协助；可从右下角托盘打开。";
                action = "如非本人操作，请立即停止协助。";
            }
            else if (state == ServerState.Running)
            {
                status = "协助中";
                sub = "等待对方连接";
                dot = Theme.Green;
                bg = Theme.GreenSoft;
                border = Theme.Green;
                hint = serviceMode
                    ? "关闭窗口不会停止协助；可从右下角托盘打开。"
                    : "关闭窗口会最小化到托盘，协助继续；要停止请点「停止协助」或托盘菜单。";
                action = "把上面的地址和密码发给协助人。";
            }
            else if (state == ServerState.Starting)
            {
                status = "正在启动…";
                sub = "首次启动会准备系统服务，约几秒";
                dot = Theme.Amber;
                bg = Brushes.White;
                border = Theme.Border;
                hint = "正在处理，完成后再关闭。";
                action = "请稍候，不要关闭窗口。";
            }
            else if (state == ServerState.Stopping)
            {
                status = "正在停止…";
                sub = "正在断开远程连接";
                dot = Theme.Amber;
                bg = Brushes.White;
                border = Theme.Border;
                hint = "正在处理，完成后再关闭。";
                action = "请稍候。";
            }
            else if (failedState)
            {
                status = "启动失败";
                sub = "远程服务没有启动成功";
                dot = Theme.Red;
                bg = Theme.RedSoft;
                border = Theme.Red;
                hint = serviceMode
                    ? "关闭窗口只关闭控制面板；系统服务保持安装。"
                    : "关闭窗口会最小化到托盘；托盘菜单可退出。";
                action = "可以修改端口后重试。";
            }
            else
            {
                status = "待命";
                sub = "尚未开始远程协助";
                dot = Theme.GrayDot;
                bg = Brushes.White;
                border = Theme.Border;
                hint = serviceMode
                    ? "关闭窗口只关闭控制面板；系统服务保持安装。"
                    : "关闭窗口会最小化到托盘；托盘菜单可退出。";
                action = "启动后对方才能连接，届时可复制。";
            }

            heroStatus.Text = status;
            heroSub.Text = sub;
            heroDot.Fill = dot;
            hero.Background = bg;
            hero.BorderBrush = border;
            heroStatus.Foreground = viewed ? new SolidColorBrush(Color.FromRgb(138, 90, 0))
                : (failedState ? Theme.Red : Theme.Text);
            heroSub.Foreground = viewed ? new SolidColorBrush(Color.FromRgb(138, 90, 0)) : Theme.Muted;
            actionHint.Text = action;
            closeHint.Text = hint;
            progress.Visibility = (state == ServerState.Starting || state == ServerState.Stopping)
                ? Visibility.Visible : Visibility.Collapsed;

            if (tray != null)
            {
                if (viewed) tray.Text = "SpanScreen 被控端 - 正在被远程查看";
                else tray.Text = "SpanScreen 被控端";
            }
        }

        void UpdateModeText()
        {
            if (modeChipText == null) return;
            modeChipText.Text = serviceMode ? "服务模式" : "临时模式";
            modeChip.Background = serviceMode ? Theme.GreenSoft : Theme.AmberSoft;
            modeChip.BorderBrush = serviceMode ? Theme.Green : Theme.Amber;
            modeChipText.Foreground = serviceMode ? Theme.Green : Theme.Amber;
            heroModeHint.Text = serviceMode
                ? "服务模式 · 重启后仍有效"
                : "临时模式 · 重启/注销后失效";
            if (lifeRow != null)
                lifeRow.Visibility = serviceMode ? Visibility.Visible : Visibility.Collapsed;
            if (lifeNormalRow != null)
                lifeNormalRow.Visibility = serviceMode ? Visibility.Collapsed : Visibility.Visible;
        }

        void UpdateButtons()
        {
            if (btnMain == null) return;
            bool running = state == ServerState.Running;
            if (running)
            {
                btnMain.Content = "停止协助";
                btnMain.Background = Brushes.White;
                btnMain.Foreground = Theme.Red;
                btnMain.BorderBrush = Theme.Red;
                btnMain.IsEnabled = !busy;
            }
            else if (state == ServerState.Starting)
            {
                btnMain.Content = "正在启动…";
                btnMain.Background = Theme.SoftGray;
                btnMain.Foreground = Theme.Muted;
                btnMain.BorderBrush = Theme.Border;
                btnMain.IsEnabled = false;
            }
            else if (state == ServerState.Stopping)
            {
                btnMain.Content = "正在停止…";
                btnMain.Background = Theme.SoftGray;
                btnMain.Foreground = Theme.Muted;
                btnMain.BorderBrush = Theme.Border;
                btnMain.IsEnabled = false;
            }
            else
            {
                btnMain.Content = failedState ? "重试启动" : "启动协助";
                btnMain.Background = Theme.Accent;
                btnMain.Foreground = Brushes.White;
                btnMain.BorderBrush = Theme.Accent;
                btnMain.IsEnabled = !busy;
            }

            btnCopy.IsEnabled = !busy && running && primaryIp.Length > 0;

            portBox.IsEnabled = !busy && !running;
            lifetimeCombo.IsEnabled = !busy && !running;
            customHoursBox.IsEnabled = !busy && !running;
            btnPw.IsEnabled = !busy;
            btnViewPw.IsEnabled = !busy;
            if (running)
            {
                portHint.Text = "停止后可改";
                lifetimeHint.Text = "本次有效期已生效";
            }
            else if (busy)
            {
                portHint.Text = "正在处理";
                lifetimeHint.Text = "正在处理";
            }
            else
            {
                portHint.Text = "1024–65525，停止后可改";
                lifetimeHint.Text = serviceMode ? "仅服务模式，下次启动生效" : "普通模式不限期";
            }
            if (trayStopItem != null) trayStopItem.Enabled = !busy && running;
        }

        void SetBusy(bool on)
        {
            busy = on;
            UpdateButtons();
            if (!on) HandlePendingClose();
        }

        void HandlePendingClose()
        {
            if (!pendingClose || busy) return;
            pendingClose = false;
            Dispatcher.BeginInvoke((Action)delegate { Close(); });
        }

        void SetError(string text)
        {
            errorText.Text = text ?? "";
            errorBanner.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        void SetNotice(string text)
        {
            noticeText.Text = text ?? "";
            noticeBanner.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        void SetFooter(string text)
        {
            ShowToast(text);
        }

        void ShowToast(string text)
        {
            if (toast == null || string.IsNullOrEmpty(text)) return;
            toastText.Text = text;
            toast.Visibility = Visibility.Visible;
            if (toastTimer != null)
            {
                toastTimer.Stop();
                toastTimer.Start();
            }
        }

        int CurrentPort()
        {
            if (serviceMode) return RegStore.ReadServicePort();
            return c != null ? c.Port : RegStore.ReadPort();
        }

        void RefreshIps(int port)
        {
            ips.Clear();
            ips.AddRange(NetInfo.ListIpv4());
            otherPanel.Children.Clear();
            primaryIp = "";
            if (ips.Count == 0)
            {
                primaryAddress.Text = "未检测到局域网地址";
                otherToggle.Text = "其他地址（0 个） ▼";
                otherToggle.Foreground = Theme.Muted;
                otherPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                IpInfo first = ips[0];
                primaryIp = first.Ip;
                primaryAddress.Text = first.Ip + ":" + port;
                for (int i = 1; i < ips.Count; i++)
                {
                    TextBox row = MonoValue(12.5);
                    row.Text = ips[i].Ip + (string.IsNullOrEmpty(ips[i].Name) ? "" : "   " + ips[i].Name);
                    row.Margin = new Thickness(0, 2, 0, 2);
                    otherPanel.Children.Add(row);
                }
                otherToggle.Text = string.Format("其他地址（{0} 个） {1}",
                    ips.Count - 1, otherPanel.Visibility == Visibility.Visible ? "▲" : "▼");
                otherToggle.Foreground = ips.Count > 1 ? Theme.Accent : Theme.Muted;
            }
        }

        string CurrentPassword()
        {
            if (serviceMode) return RegStore.ReadServicePassword() ?? "";
            if (c != null && !string.IsNullOrEmpty(c.Password)) return c.Password;
            return PasswordPolicy.EnsureNormal(RegStore.ReadPort());
        }

        void UpdateRemaining()
        {
            if (heroRemain == null) return;
            if (!serviceMode)
            {
                heroRemain.Text = state == ServerState.Running ? "手动停止前有效" : "未启动";
                return;
            }
            AssistState.State st = AssistState.Peek();
            if (st == null) { heroRemain.Text = "未启动"; return; }
            if (st.Unlimited) { heroRemain.Text = "不限期"; return; }
            TimeSpan d = st.ExpireUtc - DateTime.UtcNow;
            if (d.TotalSeconds <= 0) { heroRemain.Text = "已到期"; return; }
            if (d.TotalDays >= 1)
                heroRemain.Text = string.Format("剩余 {0} 天 {1} 小时", (int)d.TotalDays, d.Hours);
            else
                heroRemain.Text = string.Format("剩余 {0} 小时 {1} 分", (int)d.TotalHours, d.Minutes);
        }

        void ShowIdleInfo()
        {
            RefreshIps(CurrentPort());
            primaryPassword.Text = CurrentPassword();
            UpdateRemaining();
            SetError("");
            SetNotice("");
            UpdateButtons();
            UpdateModeText();
            UpdateHero();
        }

        void ShowInfo()
        {
            if (c == null) return;
            failedState = false;
            RefreshIps(c.Port);
            primaryPassword.Text = c.Password;
            UpdateRemaining();
            SetError("");
            SetNotice("");
            UpdateButtons();
            UpdateModeText();
            UpdateHero();
        }

        void ShowServiceInfo()
        {
            failedState = false;
            RefreshIps(RegStore.ReadServicePort());
            primaryPassword.Text = RegStore.ReadServicePassword() ?? "";
            UpdateRemaining();
            SetError("");
            SetNotice("");
            UpdateButtons();
            UpdateModeText();
            UpdateHero();
        }

        // ── 事件 ───────────────────────────────────────────────────

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (serviceMode)
            {
                if (!ServiceInstaller.IsRunning && !HasValidSession())
                    ServiceInstaller.EnsureManualStart();
                if (ServiceInstaller.IsRunning)
                {
                    ShowServiceInfo();
                    SetState(ServerState.Running);
                    SetFooter("协助已开启。");
                }
                else
                {
                    ShowIdleInfo();
                    SetState(ServerState.Idle);
                }
                serviceTimer.Start();
                StartPasswordUpgradeIfNeeded();
                return;
            }
            ShowIdleInfo();
            SetState(ServerState.Idle);
            StartPasswordUpgradeIfNeeded();
        }

        /// <summary>
        /// 弱密码迁移放到窗口显示之后执行：服务模式运行中会重启一次服务，
        /// 不能让用户在窗口出现前等十几秒，误以为程序没启动。
        /// </summary>
        void StartPasswordUpgradeIfNeeded()
        {
            bool need = serviceMode
                ? PasswordPolicy.IsWeak(RegStore.ReadServicePassword())
                : PasswordPolicy.IsWeak(RegStore.ReadPassword());
            if (!need) return;
            bool svc = serviceMode;
            SetBusy(true);
            SetFooter(svc ? "正在升级默认密码，可能会断开一次连接…" : "正在升级默认密码…");
            Task.Run(delegate
            {
                PasswordPolicy.EnsureAtStartup(svc);
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (svc)
                    {
                        bool running = ServiceInstaller.IsRunning;
                        if (running) { ShowServiceInfo(); SetState(ServerState.Running); }
                        else { ShowIdleInfo(); SetState(ServerState.Idle); }
                        SetFooter(running ? "协助已开启。" : "待命。");
                    }
                    else
                    {
                        ShowIdleInfo();
                        SetState(ServerState.Idle);
                        SetFooter("待命。");
                    }
                    ApplyStartupPasswordNotice();
                    SetBusy(false);
                });
            });
        }

        void ApplyStartupPasswordNotice()
        {
            if (!string.IsNullOrEmpty(PasswordPolicy.StartupWarning))
                SetError("自动更换弱密码失败：" + PasswordPolicy.StartupWarning);
            else if (!string.IsNullOrEmpty(PasswordPolicy.StartupNotice))
                SetNotice(PasswordPolicy.StartupNotice);
            PasswordPolicy.StartupWarning = null;
            PasswordPolicy.StartupNotice = null;
        }

        bool HasValidSession()
        {
            AssistState.State s = AssistState.Peek();
            if (s == null) return false;
            if (s.Unlimited) return true;
            return s.ExpireUtc > DateTime.UtcNow;
        }

        void OnEvent(string kind, object payload)
        {
            if (kind == "state")
            {
                SetState((ServerState)payload);
            }
            else if (kind == "started")
            {
                failedState = false;
                ShowInfo();
            }
            else if (kind == "stopped")
            {
                failedState = false;
                DisplayConsent.Clear();
                if (allowExtend != null) allowExtend.IsChecked = false;
                ShowIdleInfo();
                SetState(ServerState.Idle);
                SetError("");
                SetFooter("已停止协助。");
            }
            else if (kind == "failed")
            {
                string msg = (string)payload;
                failedState = true;
                DisplayConsent.Clear();
                if (allowExtend != null) allowExtend.IsChecked = false;
                SetState(ServerState.Idle);
                ShowIdleInfo();
                SetError("启动失败：" + msg);
                SetFooter("启动失败。");
            }
            else if (kind == "password_changed")
            {
                if (state == ServerState.Running) ShowInfo();
                SetFooter("密码已更新。");
            }
            else if (kind == "status")
            {
                SetFooter((string)payload);
            }
        }

        void OnClosing(object sender, CancelEventArgs e)
        {
            if (exiting) return;
            if (busy)
            {
                e.Cancel = true;
                pendingClose = true;
                SetFooter("正在完成当前操作，完成后会自动关闭…");
                return;
            }
            if (serviceMode)
            {
                // 服务模式：只退出控制面板，不停止系统服务/助手托盘。
                exiting = true;
                Cleanup();
                return;
            }
            e.Cancel = true;
            Hide();
            if (tray != null && !trayBalloonShown)
            {
                trayBalloonShown = true;
                try
                {
                    tray.ShowBalloonTip(3000, "仍在协助中",
                        "窗口已最小化到托盘，协助继续；要停止请用托盘菜单。",
                        WinForms.ToolTipIcon.Info);
                }
                catch (Exception) { }
            }
        }

        void OnClosed(object sender, EventArgs e)
        {
            Cleanup();
            if (System.Windows.Application.Current != null)
                System.Windows.Application.Current.Shutdown();
        }

        void Cleanup()
        {
            if (cleaned) return;
            cleaned = true;
            try { clipTimer.Stop(); } catch (Exception) { }
            try { viewerTimer.Stop(); } catch (Exception) { }
            try { serviceTimer.Stop(); } catch (Exception) { }
            try { if (toastTimer != null) toastTimer.Stop(); } catch (Exception) { }
            if (c != null)
            {
                c.EventReceived -= OnEvent;
                c.Chat.FileReceived -= OnChatFileReceived;
            }
            UiDispatcher.SetPoster(null);
            if (showEvent != null)
            {
                try { showEvent.Set(); } catch (Exception) { }
                try { showEvent.Dispose(); } catch (Exception) { }
                showEvent = null;
            }
            DisposeTray();
        }

        // ── 操作 ───────────────────────────────────────────────────

        int? PortValue()
        {
            int v;
            if (!int.TryParse(portBox.Text.Trim(), out v) || v < 1024 || v > 65525)
            {
                portError.Text = "端口需在 1024–65525 之间。";
                portError.Visibility = Visibility.Visible;
                return null;
            }
            portError.Visibility = Visibility.Collapsed;
            return v;
        }

        void CommitPort()
        {
            if (c == null || busy || state == ServerState.Running) return;
            int? v = PortValue();
            if (v == null) return;
            if (serviceMode)
            {
                if (ServiceInstaller.IsRunning || ServiceInstaller.EngineRunning ||
                    c.State != ServerState.Idle)
                {
                    portBox.Text = RegStore.ReadServicePort().ToString();
                    portError.Text = "请先停止协助再修改端口。";
                    portError.Visibility = Visibility.Visible;
                    return;
                }
                if (v.Value != RegStore.ReadServicePort())
                {
                    string svcPw = RegStore.ReadServicePassword();
                    if (PasswordPolicy.IsWeak(svcPw)) svcPw = PasswordPolicy.NewPassword();
                    RegStore.WriteServiceSettings(v.Value, v.Value + 10, svcPw);
                    ShowIdleInfo();
                    SetFooter("端口已改为 " + v.Value + "（已保存），下次启动生效。");
                }
                return;
            }
            if (c.State == ServerState.Starting || c.State == ServerState.Stopping) return;
            if (v.Value != c.Port)
            {
                c.ApplyPort(v.Value);
                SetFooter("正在应用端口 " + v.Value + "…");
            }
        }

        bool CheckPortConflict(int port)
        {
            int? owner = NetInfo.PortOwnerPid(port);
            if (owner != null)
            {
                string path = NetInfo.ProcessImagePath(owner.Value);
                string who = string.IsNullOrEmpty(path)
                    ? "PID " + owner.Value
                    : path + "（PID " + owner.Value + "）";
                SetError("端口 " + port + " 已被其他程序占用：\r\n" + who + "\r\n\r\n" +
                    "如果这是旧版 LAN-VNC，请先退出它，或修改端口后再点「启动协助」。");
                SetFooter("端口 " + port + " 已被占用。");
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
                SetError("内部端口 " + enginePort + " 已被其他程序占用：\r\n" + who +
                    "\r\n\r\n请修改端口或关闭占用程序后再启动。");
                SetFooter("内部端口 " + enginePort + " 已被占用。");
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

        int? LifetimeHours()
        {
            switch (lifetimeCombo.SelectedIndex)
            {
                case 1: return 72;
                case 2: return 168;
                case 3: return 0;
                case 4:
                    {
                        int h;
                        if (int.TryParse(customHoursBox.Text.Trim(), out h) && h > 0 && h <= 8760)
                            return h;
                        SetError("自定义有效期需在 1–8760 小时之间。");
                        return null;
                    }
                default: return 24;
            }
        }

        void MainClick()
        {
            if (busy) return;
            if (state == ServerState.Running) StopClick();
            else StartClick();
        }

        void StartClick()
        {
            if (c == null) return;
            // 扩展屏授权只对本次协助有效：每次启动重新确认，避免上次勾选残留。
            DisplayConsent.Clear();
            if (allowExtend != null) allowExtend.IsChecked = false;
            int? pv = PortValue();
            if (pv == null) return;
            int port = pv.Value;
            if (!CheckPortConflict(port)) return;
            failedState = false;
            SetError("");
            SetNotice("");
            viewerBalloonShown = false;

            if (serviceMode)
            {
                StartServiceAssistance(port);
                return;
            }

            if (!Program.NoElevate && Program.IsAdmin() && !serviceInstallTried)
            {
                int? hours = LifetimeHours();
                if (hours == null) return;
                serviceInstallTried = true;
                SetState(ServerState.Starting);
                string pw = PasswordPolicy.EnsureNormal(port);
                Task.Run(delegate
                {
                    string error = ServiceInstaller.Install(port, pw, hours.Value);
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        if (error == null)
                        {
                            serviceMode = true;
                            DisposeTray();
                            if (!serviceTimer.IsEnabled) serviceTimer.Start();
                            portBox.Text = RegStore.ReadServicePort().ToString();
                            ShowServiceInfo();
                            SetState(ServerState.Running);
                            SetFooter("协助已开启。");
                        }
                        else
                        {
                            Log.Info("service install failed, use normal mode: " + error);
                            c.Start(port, null);
                            SetFooter("系统服务不可用，已退回普通模式。");
                        }
                    });
                });
                return;
            }
            c.Start(port, null);
        }

        void StartServiceAssistance(int port)
        {
            int? hours = LifetimeHours();
            if (hours == null) return;
            SetState(ServerState.Starting);
            Task.Run(delegate
            {
                string error;
                if (ServiceInstaller.NeedsUpdate)
                {
                    string pw = PasswordPolicy.EnsureService(port);
                    error = ServiceInstaller.Install(port, pw, hours.Value);
                }
                else
                {
                    error = ServiceInstaller.StartService(port, hours.Value);
                }
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (error == null)
                    {
                        if (!serviceTimer.IsEnabled) serviceTimer.Start();
                        ShowServiceInfo();
                        SetState(ServerState.Running);
                        SetFooter("协助已开启。");
                    }
                    else
                    {
                        failedState = true;
                        ShowIdleInfo();
                        SetState(ServerState.Idle);
                        SetError("启动失败：" + error);
                        SetFooter("启动失败。");
                    }
                });
            });
        }

        void StopClick()
        {
            if (c == null || busy || state != ServerState.Running) return;
            if (MessageBox.Show(this, "停止协助会立即断开所有远程连接，确定吗？",
                "停止协助", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            SetError("");
            SetNotice("");
            if (serviceMode)
            {
                SetState(ServerState.Stopping);
                Task.Run(delegate
                {
                    string error = ServiceInstaller.StopService();
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        failedState = false;
                        ShowIdleInfo();
                        SetState(ServerState.Idle);
                        SetFooter(error == null ? "已停止协助。" : "停止失败：" + error);
                        if (error != null) SetError("停止失败：" + error);
                    });
                });
            }
            else
            {
                c.Stop(null);
            }
        }

        void ChangePw()
        {
            if (c == null || busy) return;
            string current = CurrentPassword();
            PasswordDialogWpf dlg = new PasswordDialogWpf(current);
            dlg.Owner = this;
            if (dlg.ShowDialog() != true) return;
            SetError("");
            if (serviceMode)
            {
                SetBusy(true);
                Task.Run(delegate
                {
                    string error = ServiceInstaller.SetPassword(dlg.Password);
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        if (error == null)
                        {
                            if (ServiceInstaller.IsRunning) ShowServiceInfo();
                            else ShowIdleInfo();
                            SetFooter("密码已更新。");
                        }
                        else
                        {
                            SetState(ServiceInstaller.IsRunning ? ServerState.Running : ServerState.Idle);
                            SetError("修改密码失败：" + error);
                            SetFooter("修改密码失败。");
                        }
                        SetBusy(false);
                    });
                });
            }
            else
            {
                c.ChangePassword(dlg.Password);
            }
        }

        void ChangeViewPw()
        {
            if (busy) return;
            string current = RegStore.ReadViewOnlyPassword();
            PasswordDialogWpf dlg = new PasswordDialogWpf(current, "仅查看密码",
                "仅查看密码（6–8 位字母/数字；留空=关闭）：", true);
            dlg.Owner = this;
            if (dlg.ShowDialog() != true) return;
            string pw = dlg.Password ?? "";
            if (pw.Length > 0 && string.Equals(pw, CurrentPassword(), StringComparison.Ordinal))
            {
                MessageBox.Show(this, "仅查看密码不能与主密码相同，否则无法区分权限。",
                    "密码无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            RegStore.WriteViewOnlyPassword(pw);
            if (serviceMode) RegStore.SyncViewOnlyToService();
            bool running = serviceMode ? ServiceInstaller.IsRunning
                : (c != null && c.State == ServerState.Running);
            if (running)
            {
                if (serviceMode) ServiceInstaller.ReloadEngineConfig();
                else c.ReloadConfig();
            }
            UpdateViewPwButton();
            SetFooter(pw.Length == 0
                ? "仅查看密码已关闭。"
                : (running ? "仅查看密码已生效：用该密码登录只能看屏，不能操作。"
                           : "仅查看密码已设置，启动协助后生效。"));
        }

        void UpdateViewPwButton()
        {
            if (viewPwState == null) return;
            bool set = !string.IsNullOrEmpty(RegStore.ReadViewOnlyPassword());
            viewPwState.Text = set ? "已设" : "未设";
            if (btnViewPw != null) btnViewPw.Content = "设置…";
        }

        void Copy()
        {
            if (busy || state != ServerState.Running || primaryIp.Length == 0) return;
            string invite = "newlanvnc://connect?addr=" + Uri.EscapeDataString(primaryAddress.Text) +
                "&pw=" + Uri.EscapeDataString(primaryPassword.Text) +
                "&exp=" + Uri.EscapeDataString(heroRemain.Text);
            string text = "SpanScreen 远程协助\r\n地址：" + primaryAddress.Text +
                "\r\n密码：" + primaryPassword.Text +
                "\r\n有效期：" + heroRemain.Text +
                "\r\n\r\n" + invite;
            CopyText(text);
            SetFooter("已复制：地址、密码、有效期。");
        }

        void CopyText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    Clipboard.SetText(text);
                    return;
                }
                catch (Exception)
                {
                    System.Threading.Thread.Sleep(60);
                }
            }
            SetFooter("复制失败：剪贴板可能被其他程序占用。");
        }

        void OpenReceiveFolder()
        {
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Downloads", "LAN-VNC接收");
                Directory.CreateDirectory(dir);
                ShellLauncher.OpenFolder(dir);
            }
            catch (Exception) { }
        }

        void OnChatFileReceived(string name, string path)
        {
            SetFooter("已接收文件：" + name);
            if (tray != null)
            {
                try
                {
                    tray.ShowBalloonTip(5000, "文件已接收", name + "\r\n" + path,
                        WinForms.ToolTipIcon.Info);
                }
                catch (Exception) { }
            }
        }

        // ── 轮询 ───────────────────────────────────────────────────

        void PollService()
        {
            if (!serviceMode || busy) return;
            bool running = ServiceInstaller.IsRunning;
            if (running && state != ServerState.Running)
            {
                ShowServiceInfo();
                SetState(ServerState.Running);
                SetFooter("协助已开启。");
            }
            else if (!running && state == ServerState.Running)
            {
                failedState = false;
                ShowIdleInfo();
                SetState(ServerState.Idle);
                SetNotice("协助已停止。如果到了有效期，请重新点「启动协助」。");
                SetFooter("协助已停止。");
            }
            UpdateRemaining();
        }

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
            int count = NetInfo.CountEstablished(port + 10);
            if (count == viewerCount) return;
            viewerCount = count;
            UpdateHero();
            if (count > 0 && !viewerBalloonShown)
            {
                viewerBalloonShown = true;
                if (tray != null)
                {
                    try
                    {
                        tray.ShowBalloonTip(5000, "正在被远程查看",
                            "有远程连接已接入本机屏幕。", WinForms.ToolTipIcon.Warning);
                    }
                    catch (Exception) { }
                }
            }
        }

        // ── 托盘 ───────────────────────────────────────────────────

        void CreateTray()
        {
            tray = new WinForms.NotifyIcon();
            tray.Icon = System.Drawing.SystemIcons.Application;
            tray.Text = "SpanScreen 被控端";
            tray.Visible = true;
            WinForms.ContextMenuStrip menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("显示主窗口", null, delegate { ShowFromTray(); });
            menu.Items.Add("打开接收文件夹", null, delegate { OpenReceiveFolder(); });
            trayStopItem = new WinForms.ToolStripMenuItem("停止协助");
            trayStopItem.Click += delegate { StopClick(); };
            menu.Items.Add(trayStopItem);
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("退出（停止协助）", null, delegate { ExitApp(); });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { ShowFromTray(); };
            trayHook = new TaskbarHook(delegate
            {
                try { tray.Visible = false; tray.Visible = true; } catch (Exception) { }
            });
        }

        void DisposeTray()
        {
            if (trayHook != null)
            {
                try { trayHook.DestroyHandle(); } catch (Exception) { }
                trayHook = null;
            }
            if (tray != null)
            {
                try { tray.Visible = false; tray.Dispose(); } catch (Exception) { }
                tray = null;
            }
            trayStopItem = null;
        }

        void ShowFromTray()
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        }

        void ExitApp()
        {
            if (busy) return;
            if (serviceMode)
            {
                Close();
                return;
            }
            if (MessageBox.Show(this, "退出将停止协助并断开所有远程连接，确定吗？",
                "退出", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            exiting = true;
            SetBusy(true);
            Task.Run(delegate
            {
                try { if (c != null) c.ShutdownForExit(); } catch (Exception) { }
                Dispatcher.BeginInvoke((Action)delegate
                {
                    Cleanup();
                    if (System.Windows.Application.Current != null)
                        System.Windows.Application.Current.Shutdown();
                });
            });
        }
    }
}
