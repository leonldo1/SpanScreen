using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using NewLanVnc;

namespace NewLanVnc.Entry
{
    /// <summary>
    /// 合并工作台：一个窗口同时管"让别人连我"和"我连别人"。
    ///
    /// 方案 B：界面永远是普通权限。
    /// - 协助侧：状态只读；启动/停止拉提权子进程。
    /// - 连接侧：直接调用控制端的 RFB 连接，不需要提权。
    /// </summary>
    internal sealed class WorkbenchWindow : Window
    {
        internal const string TitleText = "SpanScreen 跨屏";
        const string ShowEventName = "Local\\NewLanVncShowWorkbench";
        const string ShowMessageName = "NewLanVncShowWorkbench";
        internal const string QuitEventName = @"Local\NewLanVncQuit";

        // ---- 状态 ----
        readonly Dictionary<string, NewLanVncViewer.ViewerWindow> openViews =
            new Dictionary<string, NewLanVncViewer.ViewerWindow>();
        Collab.CollabSession activeCollab;
        string activeCollabAddr;
        AppShare.AppShareClientSession activeAppShare;
        string activeAppShareAddr;
        readonly AppShare.AppSharePermissions appSharePerms = new AppShare.AppSharePermissions
        {
            WorkDir = AppShare.AppSharePermissions.DefaultWorkDir(),
            AllowFs = true,
            AllowGui = true,
            AllowExec = false,
            ConfirmHighRisk = true
        };
        int connectMode; // 0=远程控制, 1=多屏协同, 2=应用共享
        Collab.CollabEdge collabEdge = Collab.CollabEdge.Right;
        StackPanel collabEdgeRow;
        Grid appShareDirRow;
        TextBlock appShareDirLabel;
        TextBlock connectNote;
        Button appSharePill;
        StackPanel appSharePillRow;
        bool appShareVisualKnown;
        bool appShareVisualAllowed;
        // 同一地址只允许一个"正在连接"的请求；否则握手慢时连点会开两个窗（W7）。
        readonly HashSet<string> connecting = new HashSet<string>();
        // UI-03: 协同与应用共享均为全局单会话，最长 50s 授权等待期必须全局单飞互斥
        bool collabConnecting;
        bool appShareConnecting;
        readonly List<NewLanVncViewer.HostCard> cards = new List<NewLanVncViewer.HostCard>();
        NewLanVncViewer.HostCard selectedCard;
        AssistService.Status lastStatus;
        bool firstAssistRefresh = true;
        bool lastAssistRunning;
        bool busy;
        bool exiting;
        DateTime lastInviteSeqTime = DateTime.MinValue;
        uint lastInviteSeq;
        string lastSelfCopiedText;
        string shownPendingPw;

        // ---- 控件 ----
        Grid root;
        TextBlock pillText;
        Border pill;
        Ellipse pillDot;
        Border sessionPill;
        TextBlock sessionText;
        Canvas sessionLayer;
        UiKit.Menu sessionMenu;

        Border assistCard;
        Ellipse stDot;
        TextBlock stText;
        WrapPanel stChips;
        Border viewerChip;
        Border expiryChip;
        TextBlock viewerChipText;
        TextBlock expiryChipText;
        Button btnExtend;
        TextBlock addrText;
        TextBox portBox;
        Border addrBox;
        TextBlock addrError;
        TextBox pwText;
        Border pwBox;
        TextBlock pwError;
        Button btnRand;
        Button btnCopy;
        Button btnMain;
        TextBlock assistNote;
        bool extendUsed;
        TextBlock connectText;
        FrameworkElement connectLinkIcon;
        Ellipse connectSpinner;
        RotateTransform connectSpin;
        Grid toastLayer;
        Border toast;
        TextBlock toastText;
        DispatcherTimer toastTimer;

        TextBox cAddr;
        PasswordBox cPw;
        TextBox cPlain;              // 密码明文（与 cPw 同步，眼睛按钮切换）
        bool pwVisible;              // 当前是否显示明文
        bool inviteDialogOpen;       // 自动识别确认框是否已打开（防重入）
        Button pwEye;                // 密码框右侧的眼睛按钮
        Button btnConnect;           // 右卡「连接」
        Button btnSettings;          // 顶栏齿轮
        Border pasteBox;             // 右卡粘贴区
        Border connectCard;          // 右卡整体
        // 文档截图（--docshot）专用：构造前注入假状态/假设备，全程不读真实数据。
        internal static AssistService.Status DebugConstructionStatus;
        internal static List<NewLanVncViewer.HostEntry> DebugConstructionHosts;
        AssistService.Status debugStatus;
        bool debugUseStatus;
        List<NewLanVncViewer.HostEntry> debugHosts;
        Button extPill;              // 「扩展屏」授权药丸（淡红=未允许，淡绿=已允许）
        TextBlock extPillText;
        StackPanel extPillRow;
        bool extVisualKnown;         // 药丸当前外观对应的授权状态（避免每 3 秒重建、压掉悬停）
        bool extVisualAllowed;
        EventWaitHandle quitEvent;
        EventWaitHandle showEvent;

        WrapPanel hostGrid;
        TextBlock listCount;
        Border emptyState;
        TextBlock emptyTitle;
        TextBlock emptyDesc;
        Button sortBtn;
        TextBlock sortText;
        UiKit.Menu sortMenu;
        int hostFilter;              // 0 全部 / 1 在线 / 2 离线
        int hostSort;                // 0 最近连接 / 1 名称 / 2 地址
        TextBlock statusMsg;
        StackPanel bodyPanel;
        ScrollViewer bodyScroll;
        DispatcherTimer assistTimer;
        DispatcherTimer probeTimer;
        DispatcherTimer clipTimer;

        public WorkbenchWindow()
        {
            Title = TitleText;
            Width = 1040;
            Height = 660;
            MinWidth = 900;
            MinHeight = 600;
            double workH = SystemParameters.WorkArea.Height;
            Height = Math.Max(MinHeight, Math.Min(720, workH - 80));
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = Theme.Font;
            FontSize = Theme.FsBody;
            Background = Theme.Brush("bg");
            Theme.ApplyWindowChrome(this);
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            BuildAll();

            Loaded += OnLoaded;
            SourceInitialized += OnSourceInitialized;
            Closing += OnClosing;
            Closed += OnClosed;
            Theme.Changed += OnThemeChanged;
        }

        // ------------------------------------------------------------------
        // 布局
        // ------------------------------------------------------------------
        void BuildAll()
        {
            root = new Grid();
            root.Background = Theme.Brush("bg");
            // 防止任何子元素（超宽文本/卡片）画到窗口边缘之外。
            root.ClipToBounds = true;
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Content = root;

            root.Children.Add(BuildHeader());

            bodyScroll = new ScrollViewer();
            bodyScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            bodyScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            bodyScroll.Padding = new Thickness(18, 6, 18, 8);
            bodyScroll.ClipToBounds = true;
            Grid.SetRow(bodyScroll, 1);

            bodyPanel = new StackPanel();
            bodyPanel.Children.Add(BuildTip());
            bodyPanel.Children.Add(BuildTopCards());
            bodyPanel.Children.Add(BuildDeviceSection());
            bodyScroll.Content = bodyPanel;
            root.Children.Add(bodyScroll);

            root.Children.Add(BuildStatusBar());

            // Toast 浮层：成功反馈不再只塞进 32px 状态栏。
            toastLayer = new Grid();
            toastLayer.IsHitTestVisible = false;
            Grid.SetRowSpan(toastLayer, 3);
            Panel.SetZIndex(toastLayer, 200);
            toast = new Border();
            toast.Background = new SolidColorBrush(Color.FromArgb(0xF0, 0x18, 0x1B, 0x20));
            toast.CornerRadius = new CornerRadius(Theme.RPill);
            toast.Padding = new Thickness(14, 7, 14, 7);
            toast.HorizontalAlignment = HorizontalAlignment.Center;
            toast.VerticalAlignment = VerticalAlignment.Bottom;
            toast.Margin = new Thickness(0, 0, 0, 48);
            toast.Visibility = Visibility.Collapsed;
            toastText = UiKit.Text("", Theme.FsSub, "onAccent");
            toast.Child = toastText;
            toastLayer.Children.Add(toast);
            root.Children.Add(toastLayer);
            toastTimer = new DispatcherTimer();
            toastTimer.Interval = TimeSpan.FromMilliseconds(1800);
            toastTimer.Tick += delegate { toastTimer.Stop(); toast.Visibility = Visibility.Collapsed; };

            // 会话 Popover 的浮层：平时 Background=null 穿透，菜单打开时才由 UiKit.Menu 拦截。
            sessionLayer = new Canvas();
            sessionLayer.Background = null;
            Grid.SetRowSpan(sessionLayer, 3);
            Panel.SetZIndex(sessionLayer, 300);
            root.Children.Add(sessionLayer);
            sessionMenu = new UiKit.Menu(sessionLayer);
            // UI-10: 主题重建替换了 sessionLayer，必须清掉挂在旧 Canvas 上的 sortMenu，否则排序按钮永久失灵。
            sortMenu = null;

            // UIA 冒烟脚本依赖这些 Id（tests/workbench_smoke.ps1）。
            Theme.Id(this, "WorkbenchWindow");
            Theme.Id(btnMain, "StartButton");
            Theme.Id(addrText, "PrimaryAddress");
            Theme.Id(pwText, "PrimaryPassword");
            Theme.Id(portBox, "PrimaryPort");
            Theme.Id(cAddr, "ConnectAddress");
            Theme.Id(cPw, "ConnectPassword");
            Theme.Id(cPlain, "ConnectPasswordPlain");
            if (pwEye != null) Theme.Id(pwEye, "ConnectPasswordEye");
            Theme.Id(btnCopy, "CopyButton");
            Theme.Id(extPill, "ExtPill");
            Theme.Id(btnConnect, "ConnectButton");
            Theme.Id(btnSettings, "SettingsButton");
            Theme.Id(pasteBox, "PasteInvite");

            // 供远程控制窗「模式 → 多屏协同」直接复用同一套生命周期管理（VS-02: 透传 owner 并在建连后关闭原远控窗防冲突）。
            NewLanVncViewer.ViewerWindow.OpenCollabHandler = delegate(string h, int p, string pw, Window owner)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    ConnectCollab(h, p, pw, collabEdge, true, null, owner);
                });
            };
            RefreshAssist();
            ReloadHosts();
        }

        UIElement BuildHeader()
        {
            Border bar = new Border();
            bar.Background = Theme.Brush("surface");
            bar.BorderBrush = Theme.Brush("border");
            bar.BorderThickness = new Thickness(0, 0, 0, 1);
            bar.Padding = new Thickness(18, 0, 18, 0);
            bar.Height = 56;

            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel brand = new StackPanel();
            brand.Orientation = Orientation.Horizontal;
            brand.VerticalAlignment = VerticalAlignment.Center;
            Border logo = new Border();
            logo.Width = 26;
            logo.Height = 26;
            logo.CornerRadius = new CornerRadius(7);
            logo.Background = Theme.Brush("accent");
            FrameworkElement li = Icons.Create("monitor", 15, "onAccent");
            li.HorizontalAlignment = HorizontalAlignment.Center;
            li.VerticalAlignment = VerticalAlignment.Center;
            logo.Child = li;
            logo.Margin = new Thickness(0, 0, 9, 0);
            brand.Children.Add(logo);
            brand.Children.Add(UiKit.Text("SpanScreen 跨屏", 15, "text", true));
            Grid.SetColumn(brand, 0);
            g.Children.Add(brand);

            StackPanel right = new StackPanel();
            right.Orientation = Orientation.Horizontal;
            right.HorizontalAlignment = HorizontalAlignment.Right;
            right.VerticalAlignment = VerticalAlignment.Center;

            pillDot = UiKit.Dot("faint", 9);
            pillDot.Margin = new Thickness(0, 0, 7, 0);
            pillText = UiKit.Text("未开启协助", Theme.FsSub, "muted");
            StackPanel pillRow = new StackPanel();
            pillRow.Orientation = Orientation.Horizontal;
            pillRow.VerticalAlignment = VerticalAlignment.Center;
            pillRow.Children.Add(pillDot);
            pillRow.Children.Add(pillText);
            pill = new Border();
            pill.Background = Theme.Brush("surface3");
            pill.BorderBrush = Theme.Brush("border");
            pill.BorderThickness = new Thickness(1);
            pill.CornerRadius = new CornerRadius(Theme.RPill);
            pill.Padding = new Thickness(10, 5, 10, 5);
            pill.Margin = new Thickness(0, 0, 6, 0);
            pill.Child = pillRow;
            pill.Cursor = Cursors.Hand;
            pill.ToolTip = "点击回到「让别人连我」面板";
            pill.MouseLeftButtonUp += delegate { bodyScroll.ScrollToTop(); if (btnMain != null) btnMain.Focus(); };
            right.Children.Add(pill);

            sessionText = UiKit.Text("", Theme.FsSub, "accent");
            StackPanel spRow = new StackPanel();
            spRow.Orientation = Orientation.Horizontal;
            spRow.VerticalAlignment = VerticalAlignment.Center;
            FrameworkElement si = Icons.Create("window", 13, "accent");
            si.Margin = new Thickness(0, 0, 6, 0);
            spRow.Children.Add(si);
            spRow.Children.Add(sessionText);
            FrameworkElement schev = Icons.Create("chevron-down", 12, "accent");
            schev.Margin = new Thickness(5, 0, 0, 0);
            spRow.Children.Add(schev);
            sessionPill = new Border();
            sessionPill.Background = Theme.Brush("accentSoft");
            sessionPill.BorderBrush = Theme.Brush("accentBorder");
            sessionPill.BorderThickness = new Thickness(1);
            sessionPill.CornerRadius = new CornerRadius(Theme.RPill);
            sessionPill.Padding = new Thickness(10, 5, 10, 5);
            sessionPill.Margin = new Thickness(0, 0, 8, 0);
            sessionPill.Child = spRow;
            sessionPill.Cursor = Cursors.Hand;
            sessionPill.Visibility = Visibility.Collapsed;
            sessionPill.ToolTip = "点击选择要切换的远程会话";
            sessionPill.MouseLeftButtonUp += delegate { ShowSessionMenu(); };
            right.Children.Add(sessionPill);

            Button set = UiKit.IconButton("settings", "设置", BtnKind.Ghost, BtnSize.Md);
            btnSettings = set;
            set.Click += delegate { OpenSettings(); };
            right.Children.Add(set);

            Grid.SetColumn(right, 2);
            g.Children.Add(right);
            bar.Child = g;
            return bar;
        }

        UIElement BuildTip()
        {
            Border tip = new Border();
            tip.Background = Theme.Brush("accentSoft");
            tip.BorderBrush = Theme.Brush("accentBorder");
            tip.BorderThickness = new Thickness(1);
            tip.CornerRadius = new CornerRadius(Theme.RCard);
            tip.Padding = new Thickness(12, 6, 12, 6);
            tip.Margin = new Thickness(0, 0, 0, 10);
            tip.Visibility = NewLanVncViewer.ViewerSettings.RaiseTipSeen()
                ? Visibility.Collapsed : Visibility.Visible;

            Grid row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            FrameworkElement ic = Icons.Create("info", 16, "accent");
            ic.Margin = new Thickness(0, 0, 10, 0);
            ic.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(ic, 0);
            row.Children.Add(ic);

            StackPanel s1 = TipSegment("1",
                "让同事远程帮你：点左边「启动协助」，把地址和密码发给对方");
            Grid.SetColumn(s1, 1);
            row.Children.Add(s1);

            StackPanel s2 = TipSegment("2", "远程帮同事：在右边填地址和密码，点「连接」");
            s2.Margin = new Thickness(18, 0, 0, 0);
            Grid.SetColumn(s2, 2);
            row.Children.Add(s2);

            Button close = UiKit.Button("知道了", BtnKind.Ghost, BtnSize.Sm);
            close.Margin = new Thickness(12, 0, 0, 0);
            close.VerticalAlignment = VerticalAlignment.Center;
            close.Click += delegate { tip.Visibility = Visibility.Collapsed; };
            Grid.SetColumn(close, 4);
            row.Children.Add(close);
            tip.Child = row;
            return tip;
        }

        static StackPanel TipSegment(string num, string text)
        {
            StackPanel sp = new StackPanel();
            sp.Orientation = Orientation.Horizontal;
            sp.VerticalAlignment = VerticalAlignment.Center;
            Border n = new Border();
            n.Width = 16;
            n.Height = 16;
            n.CornerRadius = new CornerRadius(8);
            n.Background = Theme.Brush("accentBtn");
            n.Margin = new Thickness(0, 0, 6, 0);
            TextBlock nt = UiKit.Text(num, 10, "onAccent", true);
            nt.HorizontalAlignment = HorizontalAlignment.Center;
            nt.VerticalAlignment = VerticalAlignment.Center;
            n.Child = nt;
            sp.Children.Add(n);
            sp.Children.Add(UiKit.Text(text, Theme.FsSub, "text2"));
            return sp;
        }

        UIElement BuildTopCards()
        {
            Grid grid = new Grid();
            grid.Margin = new Thickness(0, 0, 0, 4);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            assistCard = (Border)BuildAssistCard();
            Grid.SetColumn(assistCard, 0);
            grid.Children.Add(assistCard);

            Border connect = (Border)BuildConnectCard();
            connectCard = connect;
            Grid.SetColumn(connect, 2);
            grid.Children.Add(connect);
            return grid;
        }

        // ---------------- 左卡：让别人连我 ----------------
        UIElement BuildAssistCard()
        {
            StackPanel col = new StackPanel();

            // 标题行使用 DockPanel + WrapPanel：900px 以上单行精致对齐，640px 超窄屏自动折行不裁切「应用共享」。
            WrapPanel head = new WrapPanel();
            head.Orientation = Orientation.Horizontal;
            head.VerticalAlignment = VerticalAlignment.Center;
            StackPanel titleRow = new StackPanel();
            titleRow.Orientation = Orientation.Horizontal;
            titleRow.VerticalAlignment = VerticalAlignment.Center;
            titleRow.Margin = new Thickness(0, 0, 12, 2);
            FrameworkElement sh = Icons.Create("shield", 16, "accent");
            sh.Margin = new Thickness(0, 0, 7, 0);
            titleRow.Children.Add(sh);
            titleRow.Children.Add(UiKit.Text("让别人连我", Theme.FsStrong, "text", true));
            head.Children.Add(titleRow);

            WrapPanel hb = new WrapPanel();
            hb.Orientation = Orientation.Horizontal;
            hb.VerticalAlignment = VerticalAlignment.Center;
            Button sec = UiKit.Button(null, BtnKind.Ghost, BtnSize.Sm);
            sec.Content = UiKit.IconText("info", "安全说明", 13);
            sec.Margin = new Thickness(0, 0, 4, 2);
            sec.Click += delegate { ShowSecurity(); };
            hb.Children.Add(sec);
            // 「扩展屏」授权药丸：默认淡红；允许后淡绿。首次点击弹确认（可勾选以后不再提醒）。
            extPill = UiKit.FlatButton(BtnSize.Sm);
            extPill.Height = Theme.HS;
            extPill.MinHeight = Theme.HS;
            extPill.Padding = new Thickness(9, 0, 9, 0);
            UiKit.MakePill(extPill);
            extPillRow = new StackPanel();
            extPillRow.Orientation = Orientation.Horizontal;
            extPillRow.VerticalAlignment = VerticalAlignment.Center;
            extPill.Content = extPillRow;
            extPill.Margin = new Thickness(0, 0, 4, 2);
            extPill.ToolTip = "允许对方把本机当作扩展屏：默认不允许，点一下确认授权";
            extPill.Click += delegate { OnExtPillClick(); };
            // 悬停只改透明度：不再走 Ghost 的"底色变 surface"，也就不会白一下再恢复。
            extPill.MouseEnter += delegate { extPill.Opacity = 0.86; };
            extPill.MouseLeave += delegate { extPill.Opacity = 1.0; };
            extVisualKnown = false;
            hb.Children.Add(extPill);

            // 「应用共享」授权药丸（出借单个应用如 WorkBuddy + MCP 接入配置）
            appSharePill = UiKit.FlatButton(BtnSize.Sm);
            appSharePill.Height = Theme.HS;
            appSharePill.MinHeight = Theme.HS;
            appSharePill.Padding = new Thickness(9, 0, 9, 0);
            UiKit.MakePill(appSharePill);
            appSharePillRow = new StackPanel();
            appSharePillRow.Orientation = Orientation.Horizontal;
            appSharePillRow.VerticalAlignment = VerticalAlignment.Center;
            appSharePill.Content = appSharePillRow;
            appSharePill.Margin = new Thickness(0, 0, 0, 2);
            appSharePill.ToolTip = "点对点出借单个应用（如 WorkBuddy）并配置标准 MCP 接入，不暴露本机桌面";
            appSharePill.Click += delegate
            {
                if (AppShare.AppShareHostDialog.Show(this)) RefreshAssist();
            };
            appSharePill.MouseEnter += delegate { appSharePill.Opacity = 0.86; };
            appSharePill.MouseLeave += delegate { appSharePill.Opacity = 1.0; };
            appShareVisualKnown = false;
            hb.Children.Add(appSharePill);
            head.Children.Add(hb);
            col.Children.Add(head);
            TextBlock sub = UiKit.Text("开启后，别人可以连接这台电脑", Theme.FsSub, "muted");
            sub.Margin = new Thickness(0, 3, 0, 8);
            col.Children.Add(sub);

            // 状态条：固定两行（状态 + 延长 / 胶囊），不再随胶囊数量跳高度。
            Grid stateTop = new Grid();
            stateTop.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            stateTop.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            stateTop.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            stDot = UiKit.Dot("faint", 9);
            stText = UiKit.Text("未开启", Theme.FsStrong, "text", true);
            StackPanel stateLeft = new StackPanel();
            stateLeft.Orientation = Orientation.Horizontal;
            stateLeft.VerticalAlignment = VerticalAlignment.Center;
            stDot.Margin = new Thickness(0, 0, 9, 0);
            stateLeft.Children.Add(stDot);
            stateLeft.Children.Add(stText);
            Grid.SetColumn(stateLeft, 0);
            stateTop.Children.Add(stateLeft);

            btnExtend = UiKit.Button("延长 24 小时", BtnKind.Ghost, BtnSize.Sm);
            btnExtend.Margin = new Thickness(8, 0, 0, 0);
            btnExtend.Visibility = Visibility.Collapsed;
            btnExtend.Click += delegate { ExtendAssist(); };
            Grid.SetColumn(btnExtend, 2);
            stateTop.Children.Add(btnExtend);

            stChips = new WrapPanel();
            stChips.Orientation = Orientation.Horizontal;
            stChips.Margin = new Thickness(0, 6, 0, 0);
            stChips.Visibility = Visibility.Collapsed;
            viewerChip = UiKit.Chip("来自 —", "amber");
            viewerChip.Margin = new Thickness(0, 0, 6, 0);
            viewerChip.Visibility = Visibility.Collapsed;
            viewerChipText = viewerChip.Child as TextBlock;
            expiryChip = UiKit.Chip("剩余 —", "green");
            expiryChipText = expiryChip.Child as TextBlock;
            stChips.Children.Add(viewerChip);
            stChips.Children.Add(expiryChip);

            StackPanel stateCol = new StackPanel();
            stateCol.Children.Add(stateTop);
            stateCol.Children.Add(stChips);
            Border stateBox = new Border();
            stateBox.Background = Theme.Brush("surface2");
            stateBox.BorderBrush = Theme.Brush("border");
            stateBox.BorderThickness = new Thickness(1);
            stateBox.CornerRadius = new CornerRadius(Theme.RBtn);
            stateBox.Padding = new Thickness(11, 8, 11, 8);
            stateBox.Child = stateCol;
            col.Children.Add(stateBox);

            // 地址 + 端口：合成一个可整体复制的单元；端口保持独立 TextBox（PrimaryPort）。
            StackPanel af = new StackPanel();
            af.Margin = new Thickness(0, 9, 0, 0);
            TextBlock ak = UiKit.Text("地址（对方连这里）", Theme.FsSub, "muted");
            ak.Margin = new Thickness(0, 0, 0, 4);
            af.Children.Add(ak);
            addrBox = new Border();
            addrBox.Height = 32;
            addrBox.Background = Theme.Brush("surface");
            addrBox.BorderBrush = Theme.Brush("borderStrong");
            addrBox.BorderThickness = new Thickness(1);
            addrBox.CornerRadius = new CornerRadius(Theme.RCtl);
            addrBox.Padding = new Thickness(10, 0, 6, 0);
            addrBox.VerticalAlignment = VerticalAlignment.Center;
            Grid ag = new Grid();
            ag.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ag.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ag.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ag.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            addrText = UiKit.Text("—", 15, "text");
            addrText.FontFamily = Theme.Mono;
            addrText.TextTrimming = TextTrimming.CharacterEllipsis;
            addrText.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(addrText, 0);
            ag.Children.Add(addrText);
            TextBlock colon = UiKit.Text(":", 15, "muted");
            colon.FontFamily = Theme.Mono;
            colon.Margin = new Thickness(2, 0, 2, 0);
            colon.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(colon, 1);
            ag.Children.Add(colon);
            portBox = UiKit.Input(true, 26);
            // 5 位端口（16000）必须完整显示，且保持 PrimaryPort 的纯数字值。
            portBox.Width = 62;
            portBox.Padding = new Thickness(0);
            portBox.FontSize = 14;
            portBox.TextAlignment = TextAlignment.Center;
            portBox.MaxLength = 5;
            portBox.BorderThickness = new Thickness(0);
            portBox.Background = null;
            portBox.ToolTip = "服务端口（1024–65525），停止协助后可改";
            portBox.LostFocus += delegate { CommitPort(); };
            portBox.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter) { CommitPort(); e.Handled = true; }
            };
            portBox.GotKeyboardFocus += delegate { addrBox.BorderBrush = Theme.Brush("accent"); };
            portBox.LostKeyboardFocus += delegate
            {
                if (addrError == null || addrError.Visibility != Visibility.Visible)
                    addrBox.BorderBrush = Theme.Brush("borderStrong");
            };
            portBox.TextChanged += delegate
            {
                if (addrError != null && addrError.Visibility == Visibility.Visible)
                    SetPortError(false);
            };
            Grid.SetColumn(portBox, 2);
            ag.Children.Add(portBox);
            Button copyAddr = UiKit.IconButton("copy", "复制地址和端口", BtnKind.Ghost, BtnSize.Sm);
            copyAddr.Margin = new Thickness(4, 0, 0, 0);
            copyAddr.Click += delegate { CopyText(addrText.Text + ":" + (portBox.Text ?? "")); };
            Grid.SetColumn(copyAddr, 3);
            ag.Children.Add(copyAddr);
            addrBox.Child = ag;
            af.Children.Add(addrBox);
            addrError = UiKit.Text("端口需在 1024–65525 之间", Theme.FsHint, "redInk");
            addrError.Margin = new Thickness(0, 4, 0, 0);
            addrError.Visibility = Visibility.Collapsed;
            af.Children.Add(addrError);
            col.Children.Add(af);

            // 密码 + 随机 + 复制
            StackPanel pf = new StackPanel();
            pf.Margin = new Thickness(0, 8, 0, 0);
            TextBlock pk = UiKit.Text("密码", Theme.FsSub, "muted");
            pk.Margin = new Thickness(0, 0, 0, 4);
            pf.Children.Add(pk);
            pwBox = new Border();
            pwBox.Height = 32;
            pwBox.Background = Theme.Brush("surface");
            pwBox.BorderBrush = Theme.Brush("borderStrong");
            pwBox.BorderThickness = new Thickness(1);
            pwBox.CornerRadius = new CornerRadius(Theme.RCtl);
            pwBox.Padding = new Thickness(10, 0, 6, 0);
            Grid pg = new Grid();
            pg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            pg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            pwText = UiKit.Input(true, 26);
            pwText.Text = "—";
            pwText.FontFamily = Theme.Mono;
            pwText.FontSize = 16;
            pwText.FontWeight = FontWeights.Bold;
            pwText.MaxLength = PasswordPolicy.Length;
            pwText.Padding = new Thickness(0);
            pwText.BorderThickness = new Thickness(0);
            pwText.Background = null;
            pwText.VerticalAlignment = VerticalAlignment.Center;
            pwText.VerticalContentAlignment = VerticalAlignment.Center;
            pwText.ToolTip = "连接密码（8 位可见英文/数字/符号，不可纯数字或全同字符），停止协助后可改";
            pwText.LostFocus += delegate { CommitPassword(false); };
            pwText.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter)
                {
                    CommitPassword(false);
                    Keyboard.ClearFocus();
                    e.Handled = true;
                }
            };
            pwText.GotKeyboardFocus += delegate
            {
                if (!pwText.IsReadOnly)
                {
                    pwBox.BorderBrush = Theme.Brush("accent");
                    if (pwText.Text == "—")
                    {
                        pwText.Text = "";
                        pwText.FontFamily = Theme.Mono;
                        pwText.FontSize = 16;
                        pwText.FontWeight = FontWeights.Bold;
                    }
                }
            };
            pwText.LostKeyboardFocus += delegate
            {
                if (pwError == null || pwError.Visibility != Visibility.Visible)
                    pwBox.BorderBrush = Theme.Brush("borderStrong");
            };
            pwText.TextChanged += delegate
            {
                if (pwError != null && pwError.Visibility == Visibility.Visible)
                    SetPasswordError(false, null);
            };
            Grid.SetColumn(pwText, 0);
            pg.Children.Add(pwText);
            btnRand = UiKit.Button(null, BtnKind.Ghost, BtnSize.Sm);
            btnRand.Content = UiKit.IconText("refresh", "随机", 12);
            btnRand.ToolTip = "生成一个随机密码，下次启动协助时生效";
            btnRand.Height = 24;
            btnRand.MinHeight = 24;
            btnRand.Padding = new Thickness(6, 0, 6, 0);
            btnRand.Margin = new Thickness(4, 0, 0, 0);
            btnRand.Click += delegate { RandomizePassword(); };
            Grid.SetColumn(btnRand, 1);
            pg.Children.Add(btnRand);
            Button copyPw = UiKit.IconButton("copy", "复制密码", BtnKind.Ghost, BtnSize.Sm);
            copyPw.Margin = new Thickness(4, 0, 0, 0);
            copyPw.Click += delegate { CopyAssistPassword(); };
            Grid.SetColumn(copyPw, 2);
            pg.Children.Add(copyPw);
            pwBox.Child = pg;
            pf.Children.Add(pwBox);
            pwError = UiKit.Text("密码需 8 位可见字符，不可纯数字或全同字符", Theme.FsHint, "redInk");
            pwError.Margin = new Thickness(0, 4, 0, 0);
            pwError.Visibility = Visibility.Collapsed;
            pf.Children.Add(pwError);
            col.Children.Add(pf);

            assistNote = UiKit.Text("端口和密码现在可以修改；开启后把地址和密码发给对方。", Theme.FsHint, "muted", false, true);
            assistNote.Margin = new Thickness(0, 8, 0, 0);
            col.Children.Add(assistNote);

            // 动作：两按钮等宽，主按钮在右。
            Grid acts = new Grid();
            acts.Margin = new Thickness(0, 9, 0, 0);
            acts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            acts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            btnCopy = UiKit.Button(null, BtnKind.Normal, BtnSize.Md);
            btnCopy.Content = UiKit.IconText("copy", "复制邀请信息");
            btnCopy.HorizontalAlignment = HorizontalAlignment.Stretch;
            btnCopy.Margin = new Thickness(0, 0, 8, 0);
            btnCopy.Click += delegate { CopyAll(); };
            Grid.SetColumn(btnCopy, 0);
            acts.Children.Add(btnCopy);
            btnMain = UiKit.Button("启动协助", BtnKind.Primary, BtnSize.Md);
            btnMain.HorizontalAlignment = HorizontalAlignment.Stretch;
            btnMain.Click += delegate { OnMainClick(); };
            Grid.SetColumn(btnMain, 1);
            acts.Children.Add(btnMain);
            col.Children.Add(acts);

            Border card = UiKit.Card(col, new Thickness(16, 12, 16, 12));
            return card;
        }

        // ---------------- 右卡：发起远程协助 ----------------
        UIElement BuildConnectCard()
        {
            StackPanel col = new StackPanel();
            StackPanel titleRow = new StackPanel();
            titleRow.Orientation = Orientation.Horizontal;
            FrameworkElement mi = Icons.Create("monitor", 16, "accent");
            mi.Margin = new Thickness(0, 0, 7, 0);
            titleRow.Children.Add(mi);
            titleRow.Children.Add(UiKit.Text("我连别人", Theme.FsStrong, "text", true));
            col.Children.Add(titleRow);
            TextBlock sub = UiKit.Text("连接别人的电脑", Theme.FsSub, "muted");
            sub.Margin = new Thickness(0, 3, 0, 10);
            col.Children.Add(sub);

            Grid fields = new Grid();
            fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });
            fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            cAddr = UiKit.Input(true, Theme.HMd);
            cAddr.ToolTip = "IP:端口，例如 10.1.2.3:16000；不写端口默认 16000";
            cAddr.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter) { ConnectFromInput(); e.Handled = true; }
            };
            StackPanel af = new StackPanel();
            TextBlock al = UiKit.Text("地址", Theme.FsSub, "muted");
            al.Margin = new Thickness(0, 0, 0, 5);
            af.Children.Add(al);
            af.Children.Add(cAddr);
            Grid.SetColumn(af, 0);
            fields.Children.Add(af);

            // 密码框 + 右侧"眼睛"：切换明文/掩码（PasswordBox 不能直接显示明文，
            // 所以叠一个 TextBox，切换时互相同步）。
            Grid pwHost = new Grid();
            cPw = UiKit.Password(false, Theme.HMd);
            cPw.Padding = new Thickness(10, 0, 34, 0);
            cPw.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter) { ConnectFromInput(); e.Handled = true; }
            };
            cPlain = UiKit.Input(false, Theme.HMd);
            cPlain.Padding = new Thickness(10, 0, 34, 0);
            cPlain.Visibility = Visibility.Collapsed;
            cPlain.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter) { ConnectFromInput(); e.Handled = true; }
            };
            pwHost.Children.Add(cPw);
            pwHost.Children.Add(cPlain);
            Button eye = UiKit.IconButton("eye", "显示密码", BtnKind.Ghost, BtnSize.Sm);
            pwEye = eye;
            eye.Width = 24;
            eye.Height = 24;
            eye.HorizontalAlignment = HorizontalAlignment.Right;
            eye.VerticalAlignment = VerticalAlignment.Center;
            eye.Margin = new Thickness(0, 0, 3, 0);
            eye.Click += delegate
            {
                bool show = cPlain.Visibility != Visibility.Visible;
                if (show)
                {
                    cPlain.Text = cPw.Password ?? "";
                    cPw.Visibility = Visibility.Collapsed;
                    cPlain.Visibility = Visibility.Visible;
                    eye.Content = Icons.Create("eye-off", 16, "accent");
                    eye.ToolTip = "隐藏密码";
                    cPlain.Focus();
                    cPlain.CaretIndex = cPlain.Text.Length;
                }
                else
                {
                    cPw.Password = cPlain.Text ?? "";
                    cPlain.Visibility = Visibility.Collapsed;
                    cPw.Visibility = Visibility.Visible;
                    eye.Content = Icons.Create("eye", 16, "text2");
                    eye.ToolTip = "显示密码";
                    cPw.Focus();
                }
                pwVisible = show;
            };
            pwHost.Children.Add(eye);
            StackPanel pf = new StackPanel();
            TextBlock pl = UiKit.Text("密码", Theme.FsSub, "muted");
            pl.Margin = new Thickness(0, 0, 0, 5);
            pf.Children.Add(pl);
            pf.Children.Add(pwHost);
            Grid.SetColumn(pf, 2);
            fields.Children.Add(pf);
            col.Children.Add(fields);

            // 连接模式选择：远程控制 | 多屏协同 | 应用共享
            StackPanel modeRow = new StackPanel();
            modeRow.Orientation = Orientation.Horizontal;
            modeRow.Margin = new Thickness(0, 9, 0, 0);

            TextBlock ml = UiKit.Text("模式", Theme.FsSub, "muted");
            ml.VerticalAlignment = VerticalAlignment.Center;
            ml.Margin = new Thickness(0, 0, 8, 0);
            modeRow.Children.Add(ml);

            Border modeSeg = UiKit.Segmented(new string[] { "远程控制", "多屏协同", "应用共享" }, connectMode,
                delegate(int idx)
                {
                    connectMode = idx;
                    SyncConnectModeUi();
                });
            Theme.Id(modeSeg, "ConnectModeSwitch");
            modeRow.Children.Add(modeSeg);
            col.Children.Add(modeRow);

            collabEdgeRow = new StackPanel();
            collabEdgeRow.Orientation = Orientation.Horizontal;
            collabEdgeRow.VerticalAlignment = VerticalAlignment.Center;
            collabEdgeRow.Margin = new Thickness(0, 7, 0, 0);
            collabEdgeRow.Visibility = connectMode == 1 ? Visibility.Visible : Visibility.Collapsed;
            TextBlock el = UiKit.Text("对方屏幕位于本机", Theme.FsHint, "muted");
            el.VerticalAlignment = VerticalAlignment.Center;
            el.Margin = new Thickness(0, 0, 8, 0);
            collabEdgeRow.Children.Add(el);
            Border edgeSeg = UiKit.Segmented(new string[] { "左侧", "右侧" },
                collabEdge == Collab.CollabEdge.Left ? 0 : 1,
                delegate(int idx)
                {
                    collabEdge = idx == 0 ? Collab.CollabEdge.Left : Collab.CollabEdge.Right;
                });
            collabEdgeRow.Children.Add(edgeSeg);
            col.Children.Add(collabEdgeRow);

            // 应用共享（借用 AI）模式下的本机工作目录与权限摘要行
            appShareDirRow = new Grid();
            appShareDirRow.Margin = new Thickness(0, 7, 0, 0);
            appShareDirRow.Visibility = connectMode == 2 ? Visibility.Visible : Visibility.Collapsed;
            appShareDirRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            appShareDirRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            appShareDirLabel = UiKit.Text("工作目录：" + appSharePerms.WorkDir, Theme.FsHint, "text2");
            appShareDirLabel.VerticalAlignment = VerticalAlignment.Center;
            appShareDirLabel.TextTrimming = TextTrimming.CharacterEllipsis;
            appShareDirLabel.ToolTip = "AI 仅能读写此目录内文件，受本机终端加密/安全软件原样约束";
            Grid.SetColumn(appShareDirLabel, 0);
            appShareDirRow.Children.Add(appShareDirLabel);
            Button btnPerm = UiKit.Button("目录与权限…", BtnKind.Normal, BtnSize.Sm);
            btnPerm.Margin = new Thickness(8, 0, 0, 0);
            btnPerm.Click += delegate
            {
                if (AppShare.AppShareBorrowerOptionsDialog.Show(this, appSharePerms))
                    SyncConnectModeUi();
            };
            Grid.SetColumn(btnPerm, 1);
            appShareDirRow.Children.Add(btnPerm);
            col.Children.Add(appShareDirRow);

            Button connect = UiKit.Button(null, BtnKind.Primary, BtnSize.Md);
            btnConnect = connect;
            StackPanel connectRow = new StackPanel();
            connectRow.Orientation = Orientation.Horizontal;
            connectRow.HorizontalAlignment = HorizontalAlignment.Center;
            FrameworkElement li = Icons.Create("link", 16, "onAccent");
            li.Margin = new Thickness(0, 0, 6, 0);
            connectLinkIcon = li;
            connectRow.Children.Add(li);
            connectSpinner = new Ellipse();
            connectSpinner.Width = 14;
            connectSpinner.Height = 14;
            connectSpinner.Stroke = Theme.Brush("onAccent");
            connectSpinner.StrokeThickness = 2;
            connectSpinner.StrokeDashArray = new DoubleCollection { 2, 2 };
            connectSpinner.Margin = new Thickness(0, 0, 6, 0);
            connectSpinner.RenderTransformOrigin = new Point(0.5, 0.5);
            connectSpin = new RotateTransform();
            connectSpinner.RenderTransform = connectSpin;
            connectSpinner.Visibility = Visibility.Collapsed;
            connectRow.Children.Add(connectSpinner);
            connectText = UiKit.Text(ConnectButtonLabel(), Theme.FsBody, "onAccent", true);
            connectRow.Children.Add(connectText);
            connect.Content = connectRow;
            connect.HorizontalAlignment = HorizontalAlignment.Stretch;
            connect.Margin = new Thickness(0, 10, 0, 0);
            connect.Click += delegate { ConnectFromInput(); };
            col.Children.Add(connect);

            // 粘贴区
            Border paste = new Border();
            pasteBox = paste;
            paste.BorderBrush = Theme.Brush("borderStrong");
            paste.BorderThickness = new Thickness(1);
            paste.CornerRadius = new CornerRadius(Theme.RBtn);
            paste.Background = Theme.Brush("surface2");
            paste.Padding = new Thickness(12, 10, 12, 10);
            paste.Margin = new Thickness(0, 12, 0, 0);
            paste.Cursor = Cursors.Hand;
            Grid pg = new Grid();
            pg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            pg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            FrameworkElement pi = Icons.Create("clipboard", 18, "muted");
            pi.Margin = new Thickness(0, 0, 10, 0);
            Grid.SetColumn(pi, 0);
            pg.Children.Add(pi);
            StackPanel pc = new StackPanel();
            TextBlock pt = UiKit.Text("粘贴对方发来的连接信息", Theme.FsSub, "text2", true);
            pt.TextTrimming = TextTrimming.CharacterEllipsis;
            pc.Children.Add(pt);
            TextBlock pd = UiKit.Text("地址、密码、有效期会自动填好", Theme.FsHint, "muted");
            pd.TextTrimming = TextTrimming.CharacterEllipsis;
            pc.Children.Add(pd);
            Grid.SetColumn(pc, 1);
            pg.Children.Add(pc);
            Button pb = UiKit.Button("粘贴", BtnKind.Normal, BtnSize.Sm);
            pb.Margin = new Thickness(10, 0, 0, 0);
            pb.Click += delegate(object s2, RoutedEventArgs e2) { PasteInvite(); e2.Handled = true; };
            Grid.SetColumn(pb, 2);
            pg.Children.Add(pb);
            paste.Child = pg;
            paste.MouseLeftButtonUp += delegate(object s3, MouseButtonEventArgs e3)
            {
                if (e3.OriginalSource is Button) return;   // 内层按钮已处理
                PasteInvite();
                e3.Handled = true;
            };
            col.Children.Add(paste);

            TextBlock note = UiKit.Text(ConnectNoteText(),
                Theme.FsHint, "muted", false, true);
            connectNote = note;
            note.Margin = new Thickness(0, 10, 0, 0);
            col.Children.Add(note);

            Border card = UiKit.Card(col, new Thickness(16, 12, 16, 12));
            return card;
        }

        // ---------------- 设备区 ----------------
        UIElement BuildDeviceSection()
        {
            StackPanel sec = new StackPanel();
            sec.Margin = new Thickness(0, 2, 0, 0);

            Grid head = new Grid();
            head.Margin = new Thickness(0, 0, 0, 2);
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            StackPanel left = new StackPanel();
            left.Orientation = Orientation.Horizontal;
            left.VerticalAlignment = VerticalAlignment.Center;
            left.Children.Add(UiKit.Text("常用设备", Theme.FsBody, "text2", true));
            listCount = UiKit.Text("", Theme.FsHint, "muted");
            listCount.Margin = new Thickness(8, 0, 0, 0);
            left.Children.Add(listCount);
            Grid.SetColumn(left, 0);
            head.Children.Add(left);

            Border filter = UiKit.Segmented(new string[] { "全部", "在线", "离线" }, hostFilter,
                delegate(int idx) { hostFilter = idx; ApplyHostView(); });
            filter.Margin = new Thickness(8, 0, 8, 0);
            Grid.SetColumn(filter, 2);
            head.Children.Add(filter);

            sortBtn = UiKit.Button(null, BtnKind.Ghost, BtnSize.Sm);
            sortBtn.Padding = new Thickness(9, 0, 9, 0);
            StackPanel sortRow = new StackPanel();
            sortRow.Orientation = Orientation.Horizontal;
            sortRow.VerticalAlignment = VerticalAlignment.Center;
            FrameworkElement sortIc = Icons.Create("list", 13, "text2");
            sortIc.Margin = new Thickness(0, 0, 5, 0);
            sortRow.Children.Add(sortIc);
            sortText = UiKit.Text(SortLabel(), Theme.FsSub, "text2");
            sortRow.Children.Add(sortText);
            FrameworkElement sortChev = Icons.Create("chevron-down", 11, "textDim");
            sortChev.Margin = new Thickness(4, 0, 0, 0);
            sortRow.Children.Add(sortChev);
            sortBtn.Content = sortRow;
            sortBtn.ToolTip = "排序方式";
            sortBtn.Click += delegate { ShowSortMenu(); };
            Grid.SetColumn(sortBtn, 3);
            head.Children.Add(sortBtn);

            Button add = UiKit.Button(null, BtnKind.Normal, BtnSize.Sm);
            add.Content = UiKit.IconText("plus", "添加设备", 13);
            add.Margin = new Thickness(8, 0, 0, 0);
            add.Click += delegate { AddHost(); };
            Grid.SetColumn(add, 4);
            head.Children.Add(add);
            sec.Children.Add(head);

            hostGrid = new WrapPanel();
            hostGrid.Orientation = Orientation.Horizontal;
            sec.Children.Add(hostGrid);

            emptyState = new Border();
            emptyState.Background = Theme.Brush("surface");
            emptyState.BorderBrush = Theme.Brush("border");
            emptyState.BorderThickness = new Thickness(1);
            emptyState.CornerRadius = new CornerRadius(Theme.RCard);
            emptyState.Padding = new Thickness(18, 16, 18, 16);
            emptyState.Margin = new Thickness(8, 0, 8, 8);
            emptyState.Visibility = Visibility.Collapsed;
            StackPanel emptyCol = new StackPanel();
            emptyCol.Orientation = Orientation.Vertical;
            emptyTitle = UiKit.Text("还没有常用设备", Theme.FsBody, "text", true);
            emptyTitle.HorizontalAlignment = HorizontalAlignment.Center;
            emptyCol.Children.Add(emptyTitle);
            emptyDesc = UiKit.Text("", Theme.FsHint, "muted", false, true);
            emptyDesc.TextAlignment = TextAlignment.Center;
            emptyDesc.Margin = new Thickness(0, 4, 0, 10);
            emptyCol.Children.Add(emptyDesc);
            Button emptyAdd = UiKit.Button(null, BtnKind.Normal, BtnSize.Sm);
            emptyAdd.Content = UiKit.IconText("plus", "添加设备", 13);
            emptyAdd.HorizontalAlignment = HorizontalAlignment.Center;
            emptyAdd.Click += delegate { AddHost(); };
            emptyCol.Children.Add(emptyAdd);
            emptyState.Child = emptyCol;
            sec.Children.Add(emptyState);
            return sec;
        }

        string SortLabel()
        {
            return hostSort == 1 ? "名称" : hostSort == 2 ? "地址" : "最近连接";
        }

        void ShowSortMenu()
        {
            if (sortMenu == null) sortMenu = new UiKit.Menu(sessionLayer);
            if (sortMenu.IsOpenFor(sortBtn)) { sortMenu.Hide(); return; }
            sortMenu.Clear();
            sortMenu.AddTitle("排序方式");
            sortMenu.AddItem("clock", "最近连接", delegate { SetHostSort(0); }, false, false, null, hostSort == 0);
            sortMenu.AddItem("tag", "名称", delegate { SetHostSort(1); }, false, false, null, hostSort == 1);
            sortMenu.AddItem("monitor", "地址", delegate { SetHostSort(2); }, false, false, null, hostSort == 2);
            sortMenu.Show(sortBtn);
        }

        void SetHostSort(int sort)
        {
            hostSort = sort;
            if (sortText != null) sortText.Text = SortLabel();
            ApplyHostView();
        }

        UIElement BuildStatusBar()
        {
            Border bar = new Border();
            bar.Background = Theme.Brush("surface");
            bar.BorderBrush = Theme.Brush("border");
            bar.BorderThickness = new Thickness(0, 1, 0, 0);
            bar.Height = 32;
            bar.Padding = new Thickness(16, 0, 16, 0);
            Grid.SetRow(bar, 2);

            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            statusMsg = UiKit.Text("就绪", Theme.FsHint, "muted");
            statusMsg.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(statusMsg, 0);
            g.Children.Add(statusMsg);

            StackPanel hints = new StackPanel();
            hints.Orientation = Orientation.Horizontal;
            hints.VerticalAlignment = VerticalAlignment.Center;
            hints.Children.Add(KeyHint("Enter", "连接（输入框内）"));
            hints.Children.Add(KeyHint("F2", "重命名"));
            hints.Children.Add(KeyHint("Del", "删除"));
            hints.Children.Add(KeyHint("右键", "设备卡更多"));
            TextBlock ver = UiKit.Text("v" + typeof(WorkbenchWindow).Assembly.GetName().Version.ToString(3),
                Theme.FsHint, "faint");
            ver.Margin = new Thickness(10, 0, 0, 0);
            hints.Children.Add(ver);
            Grid.SetColumn(hints, 1);
            g.Children.Add(hints);
            bar.Child = g;
            return bar;
        }

        UIElement KeyHint(string key, string text)
        {
            StackPanel sp = new StackPanel();
            sp.Orientation = Orientation.Horizontal;
            sp.VerticalAlignment = VerticalAlignment.Center;
            sp.Margin = new Thickness(0, 0, 10, 0);
            Border k = new Border();
            k.Background = Theme.Brush("surface2");
            k.BorderBrush = Theme.Brush("borderStrong");
            k.BorderThickness = new Thickness(1);
            k.CornerRadius = new CornerRadius(5);
            k.Padding = new Thickness(5, 1, 5, 1);
            k.Margin = new Thickness(0, 0, 5, 0);
            TextBlock kt = UiKit.Text(key, 12, "text2");
            kt.FontFamily = Theme.Mono;
            k.Child = kt;
            sp.Children.Add(k);
            sp.Children.Add(UiKit.Text(text, Theme.FsHint, "muted"));
            return sp;
        }

        // ------------------------------------------------------------------
        // 协助侧
        // ------------------------------------------------------------------
        static void SetChip(Border chip, TextBlock text, bool visible, string value, string tone)
        {
            if (chip == null) return;
            chip.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (!visible) return;
            if (text != null) text.Text = value ?? "";
            string bg, border, fg;
            switch (tone)
            {
                case "amber": bg = "amberSoft"; border = "amberBorder"; fg = "amberInk"; break;
                case "red": bg = "redSoft"; border = "redBorder"; fg = "redInk"; break;
                case "accent": bg = "accentSoft"; border = "accentBorder"; fg = "accentInk"; break;
                case "green": bg = "greenSoft"; border = "greenBorder"; fg = "greenInk"; break;
                default: bg = "surface3"; border = "border"; fg = "muted"; break;
            }
            chip.Background = Theme.Brush(bg);
            chip.BorderBrush = Theme.Brush(border);
            if (text != null) text.Foreground = Theme.Brush(fg);
        }

        void RefreshAssist()
        {
            AssistService.Status s;
            if (debugUseStatus)
            {
                s = debugStatus;
            }
            else if (DebugConstructionStatus != null)
            {
                s = DebugConstructionStatus;
            }
            else
            {
                try { s = AssistService.Read(); }
                catch (Exception) { return; }
            }
            lastStatus = s;

            // 服务已停止（手动停止或自然到期）：上一场「仅本次」的扩展屏授权作废（W1）。
            // 只在"开机首轮"和"运行→停止"这两个时刻清：
            // 用户可能在停止状态下先点「允许扩展屏」再启动协助，不能每轮轮询都抹掉。
            bool wasRunning = lastAssistRunning;
            bool firstPoll = firstAssistRefresh;
            firstAssistRefresh = false;
            lastAssistRunning = s.Running;
            if (!debugUseStatus && DebugConstructionStatus == null &&
                !s.Running && (firstPoll || wasRunning))
            {
                try
                {
                    if (DisplayConsent.Allow)
                    {
                        NewLanVnc.Log.Info("ext consent cleared (firstPoll=" + firstPoll +
                            " wasRunning=" + wasRunning + " running=" + s.Running + ")");
                        DisplayConsent.Clear();
                    }
                    if (Collab.CollabConsent.Allow)
                    {
                        Collab.CollabConsent.Clear();
                    }
                    if (AppShare.AppShareConsent.Allow)
                    {
                        AppShare.AppShareConsent.Clear();
                    }
                }
                catch (Exception) { }
            }

            bool running = s.Running;
            // 延长标记持久化在 assist.info：重启软件后按钮仍然是「本次已延长」。
            if (running) extendUsed = extendUsed || s.Extended;
            bool busyNow = busy;
            string stateText;
            string dot = "faint";

            if (busyNow) { stateText = "正在处理…"; dot = "amber"; }
            else if (running && s.Viewers > 0) { stateText = "正在被远程查看（" + s.Viewers + "）"; dot = "amber"; }
            else if (running && !s.EngineRunning) { stateText = "引擎未运行"; dot = "red"; }
            else if (running) { stateText = "等待对方连接"; dot = "green"; }
            else if (s.NeedsUpdate) { stateText = "需要更新"; dot = "amber"; }
            else if (s.Installed) { stateText = "已停止"; }
            else { stateText = "未开启"; }

            if (stText != null) stText.Text = stateText;
            if (stDot != null) stDot.Fill = Theme.Brush(dot);
            if (assistCard != null)
            {
                if (running && s.Viewers > 0)
                {
                    assistCard.Background = Theme.Brush("amberSoft");
                    assistCard.BorderBrush = Theme.Brush("amberBorder");
                }
                else if (running)
                {
                    assistCard.Background = Theme.Brush("greenSoft");
                    assistCard.BorderBrush = Theme.Brush("greenBorder");
                }
                else
                {
                    assistCard.Background = Theme.Brush("surface");
                    assistCard.BorderBrush = Theme.Brush("border");
                }
            }

            // 胶囊常驻，只更新文字/色调/可见性；不再每 3 秒 Clear() 重建按钮。
            if (stChips != null)
            {
                bool unlimited = running && AssistService.IsUnlimited(s.ExpireUtc);
                string exp = running ? AssistService.ExpiryText(s.ExpireUtc) : "";
                bool showViewer = running && s.Viewers > 0;
                string viewerIp = string.IsNullOrEmpty(s.ViewerIp) ? "对方" : s.ViewerIp;
                SetChip(viewerChip, viewerChipText, showViewer, "来自 " + viewerIp, "amber");
                bool showExp = running && !string.IsNullOrEmpty(exp);
                string expTone = exp == "已到期" ? "red" : (s.Viewers > 0 ? "amber" : "green");
                SetChip(expiryChip, expiryChipText, showExp, exp, expTone);
                stChips.Visibility = (showViewer || showExp) ? Visibility.Visible : Visibility.Collapsed;
                if (btnExtend != null)
                {
                    btnExtend.Visibility = running && !unlimited ? Visibility.Visible : Visibility.Collapsed;
                    btnExtend.IsEnabled = running && !busyNow && !extendUsed;
                    btnExtend.Content = extendUsed ? "本次已延长" : "延长 24 小时";
                }
            }
            if (!running) extendUsed = false;

            // 地址 / 端口 / 密码
            if (addrText != null)
            {
                addrText.Text = string.IsNullOrEmpty(s.PrimaryIp) ? "（未检测到局域网地址）" : s.PrimaryIp;
            }
            if (portBox != null && !portBox.IsFocused)
            {
                portBox.Text = s.Port.ToString();
                portBox.IsEnabled = !running && !busyNow;
            }
            if (pwText != null)
            {
                bool locked = running || busyNow;
                pwText.IsReadOnly = locked;
                pwText.Cursor = locked ? Cursors.Arrow : Cursors.IBeam;
                if (locked && pwError != null && pwError.Visibility == Visibility.Visible)
                    SetPasswordError(false, null);
                bool keepDraft = !locked && (pwText.IsFocused || (pwError != null && pwError.Visibility == Visibility.Visible));
                if (!keepDraft)
                {
                    string pw = CurrentAssistPassword();
                    if (string.IsNullOrEmpty(pw))
                    {
                        // 跨管理员账号提权时读不到（结果写在那个账户的目录里）。
                        pwText.Text = running ? "由管理员账户保管" : "—";
                        pwText.FontFamily = Theme.Font;
                        pwText.FontSize = Theme.FsSub;
                        pwText.FontWeight = FontWeights.Normal;
                    }
                    else
                    {
                        pwText.Text = pw;
                        pwText.FontFamily = Theme.Mono;
                        pwText.FontSize = 16;
                        pwText.FontWeight = FontWeights.Bold;
                    }
                }
            }

            if (btnMain != null)
            {
                btnMain.Content = running ? "停止协助" : "启动协助";
                btnMain.Background = Theme.Brush(running ? "surface" : "accentBtn");
                btnMain.Foreground = Theme.Brush(running ? "red" : "onAccent");
                btnMain.BorderBrush = Theme.Brush(running ? "red" : "accentBtn");
                btnMain.IsEnabled = !busyNow;
            }
            if (btnCopy != null) btnCopy.IsEnabled = running || !string.IsNullOrEmpty(CurrentAssistPassword());
            if (btnRand != null) btnRand.IsEnabled = !running && !busyNow;
            if (assistNote != null)
            {
                assistNote.Text = busyNow ? "正在等待管理员授权…"
                    : (running && s.Viewers > 0) ? "对方正在操作这台电脑；点「停止协助」立即断开。"
                    : running ? "把地址和密码发给对方；停止协助后可以修改端口和密码。"
                    : "端口和密码现在可以修改；开启后把地址和密码发给对方。";
                assistNote.Foreground = Theme.Brush(running ? "text2" : "muted");
            }

            // 扩展屏授权药丸：淡红=未允许，淡绿=已允许
            if (extPill != null)
            {
                bool allowed = false;
                // 文档截图：不读取本机真实授权状态，统一显示“未允许”。
                if (!debugUseStatus && DebugConstructionStatus == null)
                {
                    try { allowed = DisplayConsent.Allow; } catch (Exception) { }
                }
                string tone = allowed ? "greenInk" : "redInk";
                // 只在授权状态变化时重建：每 3 秒重建会把鼠标悬停的透明度压回 1.0。
                if (!extVisualKnown || extVisualAllowed != allowed)
                {
                    extVisualKnown = true;
                    extVisualAllowed = allowed;
                    extPill.Background = Theme.Brush(allowed ? "greenSoft" : "redSoft");
                    extPill.BorderBrush = Theme.Brush(allowed ? "greenBorder" : "redBorder");
                    // 图标颜色在创建时固定，状态变化时整块内容重建。
                    if (extPillRow != null)
                    {
                        extPillRow.Children.Clear();
                        FrameworkElement ic = Icons.Create("displays", 13, tone);
                        ic.Margin = new Thickness(0, 0, 6, 0);
                        extPillRow.Children.Add(ic);
                        extPillText = UiKit.Text(allowed ? "已允许扩展屏" : "扩展屏", Theme.FsSub, tone, true);
                        extPillRow.Children.Add(extPillText);
                    }
                }
                extPill.ToolTip = allowed
                    ? "已允许对方把本机当作扩展屏；再点一下可取消"
                    : "允许对方把本机当作扩展屏：默认不允许，点一下确认授权";
            }

            // 应用共享药丸：淡红=未开启，淡绿=已允许借用所选应用
            if (appSharePill != null)
            {
                bool asAllow = false;
                if (!debugUseStatus && DebugConstructionStatus == null)
                {
                    try { asAllow = AppShare.AppShareConsent.Allow; } catch (Exception) { }
                }
                string asTone = asAllow ? "greenInk" : "redInk";
                if (!appShareVisualKnown || appShareVisualAllowed != asAllow)
                {
                    appShareVisualKnown = true;
                    appShareVisualAllowed = asAllow;
                    appSharePill.Background = Theme.Brush(asAllow ? "greenSoft" : "redSoft");
                    appSharePill.BorderBrush = Theme.Brush(asAllow ? "greenBorder" : "redBorder");
                    if (appSharePillRow != null)
                    {
                        appSharePillRow.Children.Clear();
                        FrameworkElement aic = Icons.Create("window", 13, asTone);
                        aic.Margin = new Thickness(0, 0, 5, 0);
                        appSharePillRow.Children.Add(aic);
                        appSharePillRow.Children.Add(UiKit.Text(asAllow ? "已共享应用" : "应用共享", Theme.FsSub, asTone, true));
                    }
                }
            }

            // 顶栏胶囊
            if (pillText != null)
            {
                pillText.Text = busyNow ? "正在处理…" : running ? stateText : s.Installed ? "已停止" : "未开启协助";
                pillDot.Fill = Theme.Brush(dot);
                string pillBg = dot == "red" ? "redSoft"
                    : dot == "amber" ? "amberSoft"
                    : dot == "green" ? "greenSoft" : "surface3";
                string pillBorder = dot == "red" ? "redBorder"
                    : dot == "amber" ? "amberBorder"
                    : dot == "green" ? "greenBorder" : "border";
                pill.Background = Theme.Brush(pillBg);
                pill.BorderBrush = Theme.Brush(pillBorder);
            }

            // 会话胶囊
            if (sessionPill != null)
            {
                int n = openViews.Count;
                bool hasCollab = activeCollab != null && activeCollab.Active;
                bool hasAppShare = activeAppShare != null && activeAppShare.Active;
                if (n > 0 || hasCollab || hasAppShare)
                {
                    if (hasAppShare)
                        sessionText.Text = n > 0 ? ("控制 " + n + " 台 · 应用共享") : "应用共享中";
                    else if (n > 0 && hasCollab)
                        sessionText.Text = "控制 " + n + " 台 · 多屏协同";
                    else if (hasCollab)
                        sessionText.Text = "多屏协同中";
                    else
                        sessionText.Text = "正在控制 " + n + " 台";
                    sessionPill.Visibility = Visibility.Visible;
                }
                else
                {
                    sessionPill.Visibility = Visibility.Collapsed;
                    if (sessionMenu != null) sessionMenu.Hide();
                }
            }
        }

        static Border Pad(UIElement child, double left)
        {
            Border b = new Border();
            b.Margin = new Thickness(left, 0, 0, 0);
            b.Child = child;
            return b;
        }

        void OnMainClick()
        {
            if (busy || lastStatus == null) return;
            if (lastStatus.Running) StopAssist();
            else StartAssist();
        }

        void StartAssist()
        {
            if (!NewLanVnc.Program.IsAdmin() && !UiKit.Confirm(this,
                    "开启协助需要管理员权限",
                    "开启协助将：\r\n"
                    + "· 安装/启动系统服务，让对方在没人登录时也能连上这台电脑\r\n"
                    + "· 允许对方查看登录屏和 UAC 安全桌面\r\n"
                    + "· 添加防火墙规则，让局域网内的同事能连进来\r\n\r\n"
                    + "「我连别人」不需要管理员权限。",
                    "继续", false, "取消", true, 480))
                return;

            int port;
            if (!int.TryParse((portBox.Text ?? "").Trim(), out port) || port < 1024 || port > 65525)
            {
                SetStatus("端口需在 1024–65525 之间。", true);
                return;
            }
            if (!CommitPassword(true))
                return;
            int hours = 168;   // 有效期默认 7 天，设置里可改
            try { hours = SettingsWindow.ReadLifetimeHours(); } catch (Exception) { }

            RunElevated(Elevation.Role.AssistStart, port + " " + hours, 120000,
                "协助已开启。", "启动失败：");
        }

        void StopAssist()
        {
            if (!UiKit.Confirm(this, "停止协助",
                    "停止协助会立即断开所有远程连接，确定吗？",
                    "停止协助", true, "取消", false, 420))
                return;
            RunElevated(Elevation.Role.AssistStop, null, 45000, "已停止协助。", "停止失败：");
        }

        void RunElevated(Elevation.Role role, string extra, int timeout, string ok, string failPrefix)
        {
            busy = true;
            AssistService.ClearResult();
            RefreshAssist();

            // 启动即提权后，界面本来就在管理员上下文里：直接做，不再弹第二次 UAC。
            if (NewLanVnc.Program.IsAdmin())
            {
                Task.Run(delegate
                {
                    string error;
                    if (role == Elevation.Role.AssistStart)
                    {
                        int port = 0, hours = 168;
                        string[] parts = (extra ?? "").Split(' ');
                        if (parts.Length >= 1) int.TryParse(parts[0], out port);
                        if (parts.Length >= 2) int.TryParse(parts[1], out hours);
                        error = AssistService.Start(port, hours);
                    }
                    else if (role == Elevation.Role.AssistStop)
                    {
                        error = AssistService.Stop();
                    }
                    else error = "不支持的操作";

                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        busy = false;
                        if (role == Elevation.Role.AssistStart) shownPendingPw = null;
                        SetStatus(error == null ? ok : failPrefix + error, error != null);
                        RefreshAssist();
                    }));
                });
                return;
            }
            Task.Run(delegate
            {
                int exit;
                string error;
                Elevation.Result r = Elevation.RunSelfAndWait(role, extra, timeout, out exit, out error);
                string resultError = null;
                bool readable = false;
                if (r == Elevation.Result.Started) readable = AssistService.TryReadResult(out resultError);
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    busy = false;
                    if (role == Elevation.Role.AssistStart) shownPendingPw = null;
                    SetStatus(Describe(r, exit, error, readable, resultError, ok, failPrefix),
                        r != Elevation.Result.Started || !readable || resultError != null);
                    RefreshAssist();
                }));
            });
        }

        static string Describe(Elevation.Result r, int exit, string error,
            bool readable, string resultError, string ok, string failPrefix)
        {
            if (r == Elevation.Result.Cancelled) return "已取消管理员授权。";
            if (r == Elevation.Result.Failed) return failPrefix + error;
            if (exit == -1) return "操作超时（未等到结果），请稍后刷新状态确认。";
            if (exit != 0)
            {
                if (readable && resultError != null) return failPrefix + resultError;
                return failPrefix + "退出码 " + exit + "，且读不到结果"
                    + "（如果提权用的是另一个管理员账户，结果会写在那个账户的目录里）。";
            }
            if (!readable) return "操作已返回成功，但结果读不到；请刷新状态确认。";
            if (resultError != null) return failPrefix + resultError;
            return ok;
        }

        void ExtendAssist()
        {
            // 普通权限读不了 ProgramData 下的 assist.state（ACL 仅 SYSTEM/管理员）。
            // 必须先走提权子进程，不能在弹 UAC 之前用 Peek 判失败（W4）；
            // 是否已延长/是否过期由子进程里的 ExtendOnce 判定，结果经 assist-result.txt 返回。
            if (!NewLanVnc.Program.IsAdmin())
            {
                busy = true;
                AssistService.ClearResult();
                RefreshAssist();
                Task.Run(delegate
                {
                    int exitCode;
                    string error;
                    Elevation.Result r = Elevation.RunSelfAndWait(
                        Elevation.Role.AssistExtend, 45000, out exitCode, out error);
                    string resultError = null;
                    bool readable = false;
                    if (r == Elevation.Result.Started) readable = AssistService.TryReadResult(out resultError);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        busy = false;
                        if (r == Elevation.Result.Cancelled)
                            SetStatus("已取消管理员授权，未延长。", true);
                        else if (r == Elevation.Result.Failed)
                            SetStatus("延长失败：" + error, true);
                        else if (exitCode != 0)
                        {
                            if (resultError != null && resultError.IndexOf("已经延长", StringComparison.Ordinal) >= 0)
                                extendUsed = true;
                            SetStatus(readable && resultError != null
                                ? resultError : "延长失败：可能已经延长过一次，或服务已停止。", true);
                        }
                        else
                        {
                            extendUsed = true;
                            SetStatus("已延长 24 小时（本次会话仅可延长一次）。", false);
                            ShowToast("已延长 24 小时（本次会话仅可延长一次）");
                        }
                        RefreshAssist();
                    }));
                });
                return;
            }

            AssistState.State st = AssistState.Peek();
            if (st == null)
            {
                SetStatus("延长失败：可能已经延长过一次，或服务已停止。", true);
                RefreshAssist();
                return;
            }

            long left = 0;
            bool ok;
            try { ok = AssistState.ExtendOnce(out left); } catch (Exception) { ok = false; }
            if (ok)
            {
                // VS-05: 管理员权限下延长成功后必须同步 assist.info 剩余时间，否则界面按原 8h 倒计时提前误报“已到期”。
                AssistService.SyncExtendedInfo(left);
                extendUsed = true;
                ShowToast("已延长 24 小时（本次会话仅可延长一次）");
            }
            SetStatus(ok ? "已延长 24 小时（本次会话仅可延长一次）。"
                         : "延长失败：可能已经延长过一次，或服务已停止。", !ok);
            RefreshAssist();
        }

        // ------------------------------------------------------------------
        // 文档截图（--docshot）专用钩子：只注入假数据，不读真实状态/设备
        // ------------------------------------------------------------------
        internal void DebugUseStatus(AssistService.Status s)
        {
            debugStatus = s;
            debugUseStatus = true;
            RefreshAssist();
        }

        internal void DebugUseHosts(List<NewLanVncViewer.HostEntry> hosts)
        {
            debugHosts = hosts;
            ReloadHosts();
        }

        internal int DebugHostCardCount
        {
            get { return hostGrid == null ? 0 : hostGrid.Children.Count; }
        }

        internal bool DebugEmptyVisible
        {
            get { return emptyState != null && emptyState.Visibility == Visibility.Visible; }
        }

        internal int DebugVisibleHosts
        {
            get { return hostGrid == null ? 0 : hostGrid.Children.Count; }
        }

        internal void DebugSetFilter(int filter)
        {
            hostFilter = filter;
            ApplyHostView();
        }

        internal void DebugSetCardState(int index, NewLanVncViewer.HostCardState state)
        {
            if (index < 0 || index >= cards.Count) return;
            cards[index].SetState(state);
        }

        internal void DebugSetCardReachable(int index, bool reachable)
        {
            if (index < 0 || index >= cards.Count) return;
            cards[index].SetReachable(reachable, false);
        }

        internal void DebugSelectCard(int index)
        {
            if (index < 0 || index >= cards.Count) return;
            cards[index].Select(true);
        }

        internal bool DebugCardSelected(int index)
        {
            return index >= 0 && index < cards.Count && cards[index].DebugSelected;
        }

        /// <summary>自检：端口填错时必须内联红字 + 红框，修正后清除。</summary>
        internal bool DebugPortErrorInline()
        {
            if (portBox == null || addrError == null || addrBox == null) return false;
            string old = portBox.Text;
            portBox.Text = "12";
            CommitPort();
            bool shown = addrError.Visibility == Visibility.Visible
                && ReferenceEquals(addrBox.BorderBrush, Theme.Brush("red"));
            SetPortError(false);
            portBox.Text = old;
            bool cleared = addrError.Visibility != Visibility.Visible;
            return shown && cleared;
        }

        /// <summary>自检：按给定宽高强制布局，确认头部/设备区/滚动区域都可用。</summary>
        internal bool DebugLayoutAt(double width, double height)
        {
            FrameworkElement el = Content as FrameworkElement;
            if (el == null || bodyScroll == null || hostGrid == null || emptyState == null) return false;
            el.Measure(new Size(width, height));
            el.Arrange(new Rect(0, 0, width, height));
            el.UpdateLayout();
            if (el.ActualHeight < height - 1) return false;
            if (bodyScroll.ViewportHeight < 100) return false;
            if (bodyScroll.ScrollableWidth > 1) return false;
            bool devicePresent = hostGrid.Children.Count > 0 || emptyState.Visibility == Visibility.Visible;
            if (!devicePresent) return false;
            // 设备区要么已在视口内，要么能通过纵向滚动到达（600/660 允许滚动）。
            bool reachable = bodyScroll.ExtentHeight <= bodyScroll.ViewportHeight + 1
                || bodyScroll.ScrollableHeight > 0;
            bodyScroll.ScrollToEnd();
            el.UpdateLayout();
            bodyScroll.ScrollToTop();
            el.UpdateLayout();
            return reachable;
        }

        internal void DebugSetConnect(string address, string password)
        {
            if (cAddr != null) cAddr.Text = address ?? "";
            SetConnectPassword(password ?? "", false);
        }

        /// <summary>关键控件相对窗口内容左上角的坐标（单位 DIP），供 Pillow 画红框。</summary>
        internal Dictionary<string, double[]> DebugRects()
        {
            Dictionary<string, double[]> d = new Dictionary<string, double[]>();
            AddRect(d, "main", btnMain);
            AddRect(d, "addr", addrText);
            AddRect(d, "port", portBox);
            AddRect(d, "pw", pwText);
            AddRect(d, "rand", btnRand);
            AddRect(d, "copyAll", btnCopy);
            AddRect(d, "extPill", extPill);
            AddRect(d, "chips", stChips);
            AddRect(d, "connectAddr", cAddr);
            AddRect(d, "connectPw", cPw);
            AddRect(d, "connectBtn", btnConnect);
            AddRect(d, "paste", pasteBox);
            AddRect(d, "settings", btnSettings);
            AddRect(d, "hostGrid", hostGrid);
            AddRect(d, "cardLeft", assistCard);
            AddRect(d, "cardRight", connectCard);
            AddRect(d, "headerPill", pill);
            return d;
        }

        void AddRect(Dictionary<string, double[]> d, string name, FrameworkElement el)
        {
            if (el == null || root == null) return;
            try
            {
                if (el.ActualWidth <= 0 || el.ActualHeight <= 0) return;
                Point p = el.TransformToAncestor(root).Transform(new Point(0, 0));
                d[name] = new double[] { p.X, p.Y, el.ActualWidth, el.ActualHeight };
            }
            catch (Exception) { }
        }

        void SetPortError(bool on)
        {
            if (addrError != null)
                addrError.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (addrBox != null)
                addrBox.BorderBrush = Theme.Brush(on ? "red" : "borderStrong");
        }

        void CommitPort()
        {
            int port;
            if (!int.TryParse((portBox.Text ?? "").Trim(), out port) || port < 1024 || port > 65525)
            {
                SetPortError(true);
                SetStatus("端口需在 1024–65525 之间。", true);
                return;   // 保留用户输入，错误就地显示，不再刷新把它覆盖掉
            }
            SetPortError(false);
            if (lastStatus != null && lastStatus.Running)
            {
                SetStatus("请先停止协助再修改端口。", true);
                RefreshAssist();
                return;
            }
            int current = lastStatus != null ? lastStatus.Port : 0;
            if (current == port)
            {
                SetStatus("端口未变。", false);
                RefreshAssist();
                return;
            }
            try
            {
                RegStore.WritePort(port);
                SetStatus("端口已改为 " + port + "，下次启动协助生效。", false);
            }
            catch (Exception e) { SetStatus("保存端口失败：" + e.Message, true); }
            RefreshAssist();
        }

        void SetPasswordError(bool on, string message)
        {
            if (pwError != null)
            {
                if (!string.IsNullOrEmpty(message)) pwError.Text = message;
                pwError.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            }
            if (pwBox != null)
                pwBox.BorderBrush = Theme.Brush(on ? "red" : "borderStrong");
        }

        static bool IsValidAssistPassword(string pw, out string reason)
        {
            if (string.IsNullOrEmpty(pw) || pw.Length != PasswordPolicy.Length)
            {
                reason = "密码需为 8 位字符（VNC 协议密码长度固定为 8 位）。";
                return false;
            }
            for (int i = 0; i < pw.Length; i++)
            {
                if (pw[i] < 0x21 || pw[i] > 0x7E)
                {
                    reason = "密码只能包含英文字母、数字和常用符号（不含空格）。";
                    return false;
                }
            }
            if (PasswordPolicy.IsWeak(pw))
            {
                reason = "密码不能为纯数字或全部相同字符。";
                return false;
            }
            reason = null;
            return true;
        }

        bool CommitPassword(bool starting)
        {
            if (pwText == null || pwText.IsReadOnly) return true;
            if (lastStatus != null && lastStatus.Running) return true;
            string raw = (pwText.Text ?? "").Trim();
            if (string.IsNullOrEmpty(raw) || raw == "—")
            {
                SetPasswordError(false, null);
                if (!starting) RefreshAssist();
                return true;
            }
            string current = CurrentAssistPassword() ?? "";
            if (raw == current)
            {
                SetPasswordError(false, null);
                return true;
            }
            string reason;
            if (!IsValidAssistPassword(raw, out reason))
            {
                SetPasswordError(true, reason);
                SetStatus(reason, true);
                return false;
            }
            SetPasswordError(false, null);
            try
            {
                AssistService.WritePendingPassword(raw);
                shownPendingPw = raw;
                if (!starting) SetStatus("密码已更新，下次启动协助时生效。", false);
                return true;
            }
            catch (Exception e)
            {
                SetPasswordError(true, "保存密码失败：" + e.Message);
                SetStatus("保存密码失败：" + e.Message, true);
                return false;
            }
        }

        bool CopyAssistPassword()
        {
            if ((lastStatus == null || !lastStatus.Running) && !CommitPassword(false))
                return false;
            string pw = CurrentAssistPassword();
            if (string.IsNullOrEmpty(pw))
            {
                SetStatus("当前没有可复制的密码。", true);
                return false;
            }
            return CopyText(pw);
        }

        /// <summary>自检：协助停止时输入非法密码后点复制密码，必须拦截、保留错误提示且不改剪贴板。</summary>
        internal bool DebugCopyInvalidPasswordBlocked()
        {
            if (pwText == null || pwError == null) return false;
            if (lastStatus != null && lastStatus.Running) return true;
            string oldText = pwText.Text;
            bool oldReadOnly = pwText.IsReadOnly;
            string oldPending = shownPendingPw;
            try
            {
                pwText.IsReadOnly = false;
                shownPendingPw = "ValidPw9";
                pwText.Text = "12345678"; // 纯数字弱密码
                bool copied = CopyAssistPassword();
                return !copied && pwError.Visibility == Visibility.Visible;
            }
            finally
            {
                shownPendingPw = oldPending;
                pwText.Text = oldText;
                pwText.IsReadOnly = oldReadOnly;
                SetPasswordError(false, null);
            }
        }

        void RandomizePassword()
        {
            string pw = AssistService.NewRandomPassword();
            AssistService.WritePendingPassword(pw);
            shownPendingPw = pw;
            SetPasswordError(false, null);
            if (pwText != null)
            {
                pwText.Text = pw;
                pwText.FontFamily = Theme.Mono;
                pwText.FontSize = 16;
                pwText.FontWeight = FontWeights.Bold;
            }
            SetStatus("已生成随机密码，下次启动协助时生效。", false);
            RefreshAssist();
        }

        bool CopyText(string text)
        {
            if (string.IsNullOrEmpty(text) || text == "—") return false;
            if (TrySetClipboard(text))
            {
                // 复制的是本机自己的连接信息：同时记住内容和序列号，即使剪贴板工具改写序列号也不误弹。
                lastSelfCopiedText = text;
                try { lastInviteSeq = NewLanVncViewer.NativeClipboardWpf.GetClipboardSequenceNumber(); }
                catch (Exception) { }
                SetStatus("已复制。", false);
                return true;
            }
            SetStatus("复制失败：剪贴板被其他程序占用，请稍后重试。", true);
            return false;
        }

        /// <summary>
        /// 写剪贴板。WPF 的 Clipboard.SetText 会立刻 Flush，正好撞上别的剪贴板监听就抛
        /// CLIPBRD_E_CANT_OPEN（0x800401D0）——但内容其实常常已经写进去了。
        /// 这里用 SetDataObject + 短重试，并且只有真的写成功才报成功。
        /// </summary>
        static bool TrySetClipboard(string text)
        {
            for (int i = 0; i < 8; i++)
            {
                try
                {
                    System.Windows.Clipboard.SetDataObject(text, true);
                    return true;
                }
                catch (Exception)
                {
                    System.Threading.Thread.Sleep(20);
                }
            }
            return false;
        }

        /// <summary>
        /// 当前应显示/复制的协助密码：运行中用会话密码；停止时优先用「随机」生成的待用密码。
        /// 待用密码存在 DPAPI 文件里，重开工作台后内存值没了也要能读回来（W9）。
        /// </summary>
        string CurrentAssistPassword()
        {
            if (lastStatus == null) return null;
            if (lastStatus.Running) return lastStatus.Password;
            // 文档截图：绝不能读出本机真实的待用密码。
            if (debugUseStatus || DebugConstructionStatus != null) return lastStatus.Password;
            string pw = shownPendingPw;
            if (string.IsNullOrEmpty(pw))
            {
                pw = AssistService.ReadPendingPassword();
                if (!string.IsNullOrEmpty(pw)) shownPendingPw = pw;
            }
            if (string.IsNullOrEmpty(pw)) pw = lastStatus.Password;
            return pw;
        }

        void CopyAll()
        {
            if (lastStatus == null) return;
            if (!lastStatus.Running && !CommitPassword(false)) return;
            string ip = lastStatus.PrimaryIp;
            if (string.IsNullOrEmpty(ip)) { SetStatus("未检测到局域网地址。", true); return; }
            string pw = CurrentAssistPassword();
            string text = "SpanScreen 远程协助\r\n地址：" + ip + ":" + lastStatus.Port;
            if (!string.IsNullOrEmpty(pw)) text += "\r\n密码：" + pw;
            string exp = AssistService.ExpiryText(lastStatus.ExpireUtc);
            if (!string.IsNullOrEmpty(exp)) text += "\r\n有效期：" + exp;

            // P1-01/P1-02: 邀请信息附带本机 TLS 证书指纹，控制端粘贴后首次连接自动离线核验，0 弹窗且防 MITM。
            string fp = "";
            try
            {
                fp = NewLanVnc.RegStore.ReadTlsFingerprint(true);
                if (string.IsNullOrEmpty(fp)) fp = NewLanVnc.RegStore.ReadTlsFingerprint(false);
                fp = (fp ?? "").Trim().Replace(" ", "").Replace(":", "").ToUpperInvariant();
            }
            catch (Exception) { fp = ""; }
            if (fp.Length >= 16)
            {
                string shortFp = fp.Substring(0, 4) + " " + fp.Substring(4, 4) + " "
                    + fp.Substring(8, 4) + " " + fp.Substring(12, 4);
                text += "\r\n证书指纹：" + shortFp;
            }

            // 附带机器可读的邀请链接：控制端靠它自动识别并填入地址/密码/证书指纹。
            string addr = ip + ":" + lastStatus.Port;
            string uri = "spanscreen://connect?addr=" + Uri.EscapeDataString(addr);
            if (!string.IsNullOrEmpty(pw)) uri += "&pw=" + Uri.EscapeDataString(pw);
            if (!string.IsNullOrEmpty(exp)) uri += "&exp=" + Uri.EscapeDataString(exp);
            if (fp.Length >= 16) uri += "&fp=" + Uri.EscapeDataString(fp);
            text += "\r\n\r\n" + uri;

            if (CopyText(text))
            {
                ShowToast(fp.Length >= 16
                    ? "已复制邀请信息（含地址、密码、有效期与证书指纹）"
                    : "已复制邀请信息（含地址、密码、有效期）");
                btnCopy.Content = UiKit.IconText("copy", "已复制");
                DispatcherTimer restore = new DispatcherTimer();
                restore.Interval = TimeSpan.FromMilliseconds(1600);
                restore.Tick += delegate
                {
                    restore.Stop();
                    if (btnCopy != null) btnCopy.Content = UiKit.IconText("copy", "复制邀请信息");
                };
                restore.Start();
            }
        }

        void ShowSecurity()
        {
            Window w = UiKit.DialogShell("安全说明", 460, 400);
            StackPanel col = new StackPanel();
            col.Margin = new Thickness(20);
            col.Children.Add(UiKit.Text("对方连接后能做什么", Theme.FsStrong, "text", true));
            string[] lines =
            {
                "看屏幕：包括登录屏和 UAC 安全桌面。",
                "操作键鼠：包括发送 Ctrl+Alt+Del。",
                "聊天 / 剪贴板 / 传文件：由当前登录的用户提供；没人登录时不可用。",
                "扩展屏：只有你在「扩展屏」里允许后才可以。",
                "加密：全程 TLS；对方首次连接时会记录证书指纹。",
                "随时断开：点「停止协助」立即断开所有连接。"
            };
            foreach (string line in lines)
            {
                StackPanel row = new StackPanel();
                row.Orientation = Orientation.Horizontal;
                row.Margin = new Thickness(0, 8, 0, 0);
                FrameworkElement ic = Icons.Create("check", 14, "greenInk");
                ic.Margin = new Thickness(0, 2, 8, 0);
                ic.VerticalAlignment = VerticalAlignment.Top;
                row.Children.Add(ic);
                TextBlock t = UiKit.Text(line, Theme.FsSub, "text2", false, true);
                t.MaxWidth = 360;
                row.Children.Add(t);
                col.Children.Add(row);
            }
            Button ok = UiKit.Button("知道了", BtnKind.Primary);
            StackPanel row2 = UiKit.ButtonRow(ok);
            row2.HorizontalAlignment = HorizontalAlignment.Right;
            col.Children.Add(row2);
            ok.Click += delegate { w.Close(); };
            w.Content = new ScrollViewer { Content = col, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            w.Owner = this;
            w.ShowDialog();
        }

        /// <summary>扩展屏药丸点击：已允许则取消；未允许则（首次）确认后允许。</summary>
        void OnExtPillClick()
        {
            bool allowed = false;
            try { allowed = DisplayConsent.Allow; } catch (Exception) { }
            NewLanVnc.Log.Info("ext pill click allowed=" + allowed);

            if (allowed)
            {
                SetExtConsent(false);
                SetStatus("已取消扩展屏授权。", false);
                RefreshAssist();
                return;
            }

            bool skip = NewLanVncViewer.ViewerSettings.ReadFlag("extskipask", false);
            if (!skip)
            {
                bool yes, dontAsk;
                if (!AskExtConsent(out yes, out dontAsk)) return;
                NewLanVnc.Log.Info("ext consent dialog yes=" + yes + " dontAsk=" + dontAsk);
                if (dontAsk) NewLanVncViewer.ViewerSettings.WriteValue("extskipask", "1");
                if (!yes) return;
            }

            SetExtConsent(true);
            NewLanVnc.Log.Info("ext consent set allow, now=" + NewLanVnc.DisplayConsent.Allow);
            SetStatus("已允许对方将本机作为扩展屏。", false);
            RefreshAssist();
        }

        /// <summary>确认框：是否允许对方把本机显示器当作扩展屏；带"以后不再提醒"。</summary>
        bool AskExtConsent(out bool yes, out bool dontAsk)
        {
            // out 参数不能被 lambda 捕获：先用局部变量，最后再赋值。
            bool result = false;
            yes = false;
            dontAsk = false;
            Window w = UiKit.DialogShell("扩展屏授权", 420, 220);
            StackPanel col = new StackPanel();
            col.Margin = new Thickness(20);

            TextBlock title = UiKit.Text("允许对方把本机当作扩展屏？", Theme.FsBody, "text", true, true);
            col.Children.Add(title);

            TextBlock desc = UiKit.Text(
                "允许后，对方可以把本机屏幕当作他的第二块屏来放窗口；本次协助结束后自动失效。",
                Theme.FsSub, "muted", false, true);
            desc.Margin = new Thickness(0, 6, 0, 10);
            col.Children.Add(desc);

            CheckBox chk = UiKit.Check("以后不再提醒");
            chk.Margin = new Thickness(0, 2, 0, 12);
            Theme.Id(chk, "ExtDontAsk");
            col.Children.Add(chk);

            Button no = UiKit.Button("暂不", BtnKind.Normal, BtnSize.Md);
            Button ok = UiKit.Button("允许", BtnKind.Primary, BtnSize.Md);
            no.Width = 92;
            ok.Width = 92;
            no.IsCancel = true;
            // 安全授权默认拒绝：回车等同“暂不”，不能一按回车就放行。
            no.IsDefault = true;
            ok.IsDefault = false;
            Theme.Id(no, "ExtNo");
            Theme.Id(ok, "ExtYes");
            StackPanel row = UiKit.ButtonRow(no, ok);
            row.HorizontalAlignment = HorizontalAlignment.Right;
            col.Children.Add(row);

            no.Click += delegate
            {
                result = false;
                // 用 DialogResult 关闭：Close() 的 Closed 事件可能被派发器延后，
                // ShowDialog 迟迟不返回，调用方（设置授权）就会比用户点击晚好几秒。
                w.DialogResult = false;
            };
            ok.Click += delegate
            {
                result = true;
                w.DialogResult = true;
            };

            w.Content = col;
            w.Owner = this;
            w.ShowDialog();
            yes = result;
            dontAsk = chk.IsChecked == true;
            return true;
        }

        /// <summary>写扩展屏授权：写 HKCU（当前用户自己的授权，不需要 UAC）；管理员时顺带写 HKLM。</summary>
        void SetExtConsent(bool allow)
        {
            try { DisplayConsent.Set(allow); }
            catch (Exception e) { SetStatus("扩展屏授权失败：" + e.Message, true); }
        }

        // ------------------------------------------------------------------
        // 连接侧
        // ------------------------------------------------------------------
        static bool ParseAddress(string text, out string host, out int port)
        {
            host = null;
            port = 16000;
            if (string.IsNullOrEmpty(text)) return false;
            string s = text.Trim();
            if (s.StartsWith("spanscreen://", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("newlanvnc://", StringComparison.OrdinalIgnoreCase))
            {
                int q = s.IndexOf('?');
                if (q < 0) return false;
                foreach (string kv in s.Substring(q + 1).Split('&'))
                {
                    int eq = kv.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = kv.Substring(0, eq);
                    string v = Uri.UnescapeDataString(kv.Substring(eq + 1));
                    if (string.Equals(k, "addr", StringComparison.OrdinalIgnoreCase)) s = v;
                }
            }
            int colon;
            if (s.StartsWith("[", StringComparison.Ordinal))
            {
                int end = s.IndexOf(']');
                if (end <= 1) return false;
                host = s.Substring(1, end - 1);
                if (end + 1 < s.Length)
                {
                    if (s[end + 1] != ':') return false;
                    if (!int.TryParse(s.Substring(end + 2), out port) || port <= 0 || port > 65535)
                        return false;
                }
                if (host.IndexOf(':') >= 0)
                {
                    System.Net.IPAddress ip6;
                    if (!System.Net.IPAddress.TryParse(host, out ip6) ||
                        ip6.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                        return false;
                }
                return host.Length > 0;
            }
            int firstColon = s.IndexOf(':');
            colon = s.LastIndexOf(':');
            if (firstColon >= 0 && firstColon != colon)
            {
                // UI-07: 裸 IPv6（多个冒号，无端口）须通过 IPAddress.TryParse 校验。
                System.Net.IPAddress ip6;
                if (!System.Net.IPAddress.TryParse(s, out ip6) ||
                    ip6.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                    return false;
                host = s;
                return true;
            }
            if (colon > 0)
            {
                string p = s.Substring(colon + 1);
                int parsed;
                if (!int.TryParse(p, out parsed) || parsed <= 0 || parsed > 65535)
                    return false;
                host = s.Substring(0, colon);
                port = parsed;
                return host.Length > 0;
            }
            if (colon == 0) return false;
            host = s;
            return host.Length > 0;
        }

        void SetConnectPassword(string pw)
        {
            if (string.IsNullOrEmpty(pw)) return;
            if (cPlain != null) cPlain.Text = pw;
            if (cPw != null) cPw.Password = pw;
        }

        /// <summary>填密码并让「明文/掩码」状态与真实输入框一致（主题重建后也要恢复）。</summary>
        void SetConnectPassword(string pw, bool showPlain)
        {
            pwVisible = showPlain;
            if (cPlain != null) cPlain.Text = pw ?? "";
            if (cPw != null) cPw.Password = pw ?? "";
            if (cPlain != null)
                cPlain.Visibility = showPlain ? Visibility.Visible : Visibility.Collapsed;
            if (cPw != null)
                cPw.Visibility = showPlain ? Visibility.Collapsed : Visibility.Visible;
            if (pwEye != null)
                pwEye.Content = Icons.Create(showPlain ? "eye-off" : "eye", 16,
                    showPlain ? "accent" : "text2");
        }

        void ConnectFromInput()
        {
            string host;
            int port;
            if (!ParseAddress(cAddr.Text, out host, out port))
            {
                SetStatus("地址格式不对，例如 10.1.2.3:16000", true);
                cAddr.Focus();
                return;
            }
            if (IsSelfEndpoint(host, port))
            {
                SetStatus("这是本机正在监听的端口，不能连接自己。", true);
                return;
            }
            string pw = pwVisible ? (cPlain.Text ?? "") : (cPw.Password ?? "");
            if (connectMode == 1)
                ConnectCollab(host, port, pw, collabEdge, true, null);
            else if (connectMode == 2)
                ConnectAppShare(host, port, pw, true, null);
            else
                Connect(host, port, pw, false);
        }

        string ConnectButtonLabel()
        {
            if (connectMode == 1) return "开启多屏协同";
            if (connectMode == 2) return "借用对方应用";
            return "连接";
        }

        string ConnectNoteText()
        {
            if (connectMode == 1)
                return "双机保留各自桌面：键鼠跨屏穿越、双向剪贴板、应用窗口互拖（Ctrl+Alt+方向键可一键送窗）。";
            if (connectMode == 2)
                return "只拉取对方勾选的 AI/应用窗口到本机桌面；AI 文件读写严格锁死在上方选定目录内。";
            return "不写端口默认 16000。默认 TLS 加密；连接标准 VNC 服务器时为明文。";
        }

        void SyncConnectModeUi()
        {
            if (collabEdgeRow != null)
                collabEdgeRow.Visibility = connectMode == 1 ? Visibility.Visible : Visibility.Collapsed;
            if (appShareDirRow != null)
                appShareDirRow.Visibility = connectMode == 2 ? Visibility.Visible : Visibility.Collapsed;
            if (appShareDirLabel != null)
                appShareDirLabel.Text = "工作目录：" + (appSharePerms.WorkDir ?? "");
            if (connectText != null && (btnConnect == null || btnConnect.IsEnabled))
                connectText.Text = ConnectButtonLabel();
            if (connectNote != null)
                connectNote.Text = ConnectNoteText();
        }

        void PasteInvite()
        {
            string text = null;
            try
            {
                if (System.Windows.Clipboard.ContainsText()) text = System.Windows.Clipboard.GetText();
            }
            catch (Exception) { }
            if (string.IsNullOrEmpty(text))
            {
                SetStatus("剪贴板是空的。", true);
                return;
            }
            // 两种格式都认：newlanvnc:// 链接，以及「地址：/密码：/有效期：」的人读格式。
            string address, password, expiry;
            if (!NewLanVncViewer.InviteParser.TryParse(text, out address, out password, out expiry))
            {
                SetStatus("剪贴板里没有可识别的连接信息（需要地址、密码）。", true);
                return;
            }
            cAddr.Text = address;
            SetConnectPassword(password);
            SetStatus("已填入连接信息，点「连接」开始。", false);
            if (!string.IsNullOrEmpty(expiry)) cAddr.ToolTip = "有效期：" + expiry;
        }

        void SetConnectBusy(bool on)
        {
            if (btnConnect != null) btnConnect.IsEnabled = !on;
            if (connectText != null)
                connectText.Text = on ? "正在连接…" : ConnectButtonLabel();
            if (connectLinkIcon != null)
                connectLinkIcon.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            if (connectSpinner != null)
            {
                connectSpinner.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                if (on)
                {
                    DoubleAnimation spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9));
                    spin.RepeatBehavior = RepeatBehavior.Forever;
                    connectSpin.BeginAnimation(RotateTransform.AngleProperty, spin);
                }
                else
                {
                    connectSpin.BeginAnimation(RotateTransform.AngleProperty, null);
                }
            }
        }

        void Connect(string host, int port, string password, bool plain, bool remember = true,
            NewLanVncViewer.HostCard card = null)
        {
            // UI-07: IPv6 地址落盘与会话键必须保持 [host]:port 格式，避免剥离括号损坏历史记录。
            string key = FormatHostPort(host, port);
            NewLanVncViewer.ViewerWindow opened;
            if (openViews.TryGetValue(key, out opened))
            {
                opened.Activate();
                if (card != null) card.SetState(NewLanVncViewer.HostCardState.Connected);
                SetStatus("该主机已连接，已切换到现有窗口：" + key, false);
                return;
            }
            if (connecting.Contains(key))
            {
                SetStatus("正在连接 " + key + "，请稍候…", false);
                return;
            }

            if (string.IsNullOrEmpty(password))
            {
                NewLanVncViewer.ConnectDialog.Result r =
                    NewLanVncViewer.ConnectDialog.Ask(this, key, null, false);
                if (r == null) return;
                password = r.Password;
                plain = r.PlainVnc;
                remember = r.Remember;
            }

            SetStatus("正在连接 " + key + "（TLS）…", false);
            SetConnectBusy(true);
            connecting.Add(key);
            Task.Run(delegate
            {
                NewLanVncViewer.RfbClient client = null;
                try
                {
                    client = NewLanVncViewer.RfbConnector.Connect(host, port, password, this, plain);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        connecting.Remove(key);
                        SetConnectBusy(false);
                        if (card != null) card.SetState(NewLanVncViewer.HostCardState.Connected);
                        TouchHost(key, password, remember);
                        OpenViewer(client, key);
                        SetStatus("已连接：" + key, false);
                        ShowToast("已连接，已打开远程控制窗");
                        ReloadHosts();
                    }));
                }
                catch (Exception e)
                {
                    if (client != null) client.Dispose();
                    string msg = e.Message;
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        connecting.Remove(key);
                        SetConnectBusy(false);
                        // 失败必须退出「连接中」，否则卡片会一直停在那个状态（W10）。
                        if (card != null) card.SetState(NewLanVncViewer.HostCardState.Failed);
                        SetStatus("连接失败：" + msg, true);
                    }));
                }
            });
        }

        void ConnectCollab(string host, int port, string password, Collab.CollabEdge edge,
            bool remember, NewLanVncViewer.HostCard card, Window dialogOwner = null)
        {
            string key = FormatHostPort(host, port);
            Window ownerWin = (dialogOwner != null && dialogOwner.IsVisible) ? dialogOwner : (IsVisible ? (Window)this : null);
            if (activeCollab != null && activeCollab.Active)
            {
                SetStatus("当前已在多屏协同中（" + (activeCollabAddr ?? "") + "），请先断开后再连新设备。", true);
                return;
            }
            if (collabConnecting || connecting.Contains(key))
            {
                SetStatus("正在建立多屏协同连接，请稍候…", false);
                return;
            }
            if (string.IsNullOrEmpty(password))
            {
                NewLanVncViewer.ConnectDialog.Result r =
                    NewLanVncViewer.ConnectDialog.Ask(ownerWin ?? this, key, null, false);
                if (r == null) return;
                password = r.Password;
                remember = r.Remember;
            }

            SetStatus("正在建立多屏协同 " + key + "（等待对方确认）…", false);
            SetConnectBusy(true);
            collabConnecting = true;
            connecting.Add(key);
            Task.Run(delegate
            {
                Collab.CollabSession session = null;
                try
                {
                    session = Collab.CollabConnector.Connect(host, port, password, edge, ownerWin ?? this, false);
                    if (exiting)
                    {
                        try { session.Dispose(); } catch (Exception) { }
                        return;
                    }
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            collabConnecting = false;
                            connecting.Remove(key);
                            SetConnectBusy(false);
                            // UI-03: 授权等待期若主程序已退出，立即释放钩子与 VDD 绝不泄漏
                            if (exiting || !IsLoaded)
                            {
                                try { session.Dispose(); } catch (Exception) { }
                                return;
                            }
                            if (activeCollab != null)
                            {
                                try { activeCollab.Stop("切换到新协同会话"); } catch (Exception) { }
                            }
                            activeCollab = session;
                            activeCollabAddr = key;
                            // VS-02: 若存在针对同一目标（或触发切换）的 RFB 远程控制窗，自动关闭以避免双套键鼠钩子与剪贴板互抢
                            NewLanVncViewer.ViewerWindow existingView;
                            if (openViews.TryGetValue(key, out existingView) && existingView != null)
                            {
                                try { existingView.Close(); } catch (Exception) { }
                            }
                            else if (dialogOwner is NewLanVncViewer.ViewerWindow)
                            {
                                try { dialogOwner.Close(); } catch (Exception) { }
                            }
                            session.Closed += delegate(string reason)
                            {
                                Dispatcher.BeginInvoke(new Action(delegate
                                {
                                    if (ReferenceEquals(activeCollab, session))
                                    {
                                        activeCollab = null;
                                        activeCollabAddr = null;
                                    }
                                    if (exiting) return;
                                    SetStatus("多屏协同已结束：" + reason, false);
                                    RefreshAssist();
                                    ReloadHosts();
                                }));
                            };
                            if (card != null) card.SetState(NewLanVncViewer.HostCardState.Connected);
                            TouchHost(key, password, remember);
                            string stageNote = session.StageActive
                                ? "已开启多屏协同（键鼠穿越 + 窗口互拖已就绪）"
                                : "已开启多屏协同（双向键鼠与剪贴板已就绪）";
                            SetStatus(stageNote + "：" + key, false);
                            ShowToast(stageNote);
                            RefreshAssist();
                            ReloadHosts();
                        }));
                    }
                    catch (Exception)
                    {
                        try { session.Dispose(); } catch (Exception) { }
                    }
                }
                catch (Exception e)
                {
                    if (session != null) { try { session.Dispose(); } catch (Exception) { } }
                    string msg = e.Message;
                    Log.Info("collab connect failed (" + key + "): " + msg);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        collabConnecting = false;
                        connecting.Remove(key);
                        SetConnectBusy(false);
                        if (exiting) return;
                        if (card != null) card.SetState(NewLanVncViewer.HostCardState.Failed);
                        SetStatus("多屏协同失败：" + msg, true);
                    }));
                }
            });
        }

        void ConnectAppShare(string host, int port, string password, bool remember, NewLanVncViewer.HostCard card)
        {
            string key = FormatHostPort(host, port);
            if (activeAppShare != null && activeAppShare.Active)
            {
                SetStatus("当前已处于应用共享中（" + (activeAppShareAddr ?? "") + "），请先断开。", true);
                return;
            }
            if (appShareConnecting || connecting.Contains(key))
            {
                SetStatus("正在建立应用共享连接，请稍候…", false);
                return;
            }
            if (string.IsNullOrEmpty(password))
            {
                NewLanVncViewer.ConnectDialog.Result r =
                    NewLanVncViewer.ConnectDialog.Ask(this, key, null, false);
                if (r == null) return;
                password = r.Password;
                remember = r.Remember;
            }

            AppShare.AppSharePermissions sessionPerms = new AppShare.AppSharePermissions
            {
                WorkDir = string.IsNullOrEmpty(appSharePerms.WorkDir)
                    ? AppShare.AppSharePermissions.DefaultWorkDir() : appSharePerms.WorkDir,
                AllowFs = appSharePerms.AllowFs,
                AllowGui = appSharePerms.AllowGui,
                AllowExec = appSharePerms.AllowExec,
                ConfirmHighRisk = appSharePerms.ConfirmHighRisk
            };

            SetStatus("正在请求借用 " + key + " 的共享应用（等待对方确认）…", false);
            SetConnectBusy(true);
            appShareConnecting = true;
            connecting.Add(key);
            Task.Run(delegate
            {
                AppShare.AppShareClientSession session = null;
                try
                {
                    session = AppShare.AppShareConnector.Connect(host, port, password, sessionPerms, this);
                    if (exiting)
                    {
                        try { session.Dispose(); } catch (Exception) { }
                        return;
                    }
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            appShareConnecting = false;
                            connecting.Remove(key);
                            SetConnectBusy(false);
                            // UI-03: 授权等待期若主程序已退出，立即释放资源绝不泄漏
                            if (exiting || !IsLoaded)
                            {
                                try { session.Dispose(); } catch (Exception) { }
                                return;
                            }
                            if (activeAppShare != null)
                            {
                                try { activeAppShare.Stop("切换到新应用共享会话"); } catch (Exception) { }
                            }
                            activeAppShare = session;
                            activeAppShareAddr = key;
                            session.Closed += delegate(string reason)
                            {
                                Dispatcher.BeginInvoke(new Action(delegate
                                {
                                    if (ReferenceEquals(activeAppShare, session))
                                    {
                                        activeAppShare = null;
                                        activeAppShareAddr = null;
                                    }
                                    if (exiting) return;
                                    SetStatus("应用共享已结束：" + reason, false);
                                    RefreshAssist();
                                    ReloadHosts();
                                }));
                            };
                            if (card != null) card.SetState(NewLanVncViewer.HostCardState.Connected);
                            TouchHost(key, password, remember);
                            SetStatus("已接入共享应用（" + session.SharedAppSummary + "）· 目录：" + sessionPerms.WorkDir, false);
                            ShowToast("已连接共享应用，可点顶部「复制协同提示词」贴进 AI 对话");
                            RefreshAssist();
                            ReloadHosts();
                        }));
                    }
                    catch (Exception)
                    {
                        try { session.Dispose(); } catch (Exception) { }
                    }
                }
                catch (Exception e)
                {
                    if (session != null) { try { session.Dispose(); } catch (Exception) { } }
                    string msg = e.Message;
                    Log.Info("appshare connect failed (" + key + "): " + msg);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        appShareConnecting = false;
                        connecting.Remove(key);
                        SetConnectBusy(false);
                        if (exiting) return;
                        if (card != null) card.SetState(NewLanVncViewer.HostCardState.Failed);
                        SetStatus("应用共享失败：" + msg, true);
                    }));
                }
            });
        }

        static string FormatHostPort(string host, int port)
        {
            if (string.IsNullOrEmpty(host)) return ":" + port;
            string h = host.Trim();
            if (h.IndexOf(':') >= 0 && !h.StartsWith("[", StringComparison.Ordinal))
                return "[" + h + "]:" + port;
            return h + ":" + port;
        }

        void OpenViewer(NewLanVncViewer.RfbClient client, string addr)
        {
            NewLanVncViewer.ViewerWindow v = new NewLanVncViewer.ViewerWindow(client, addr);
            openViews[addr] = v;
            // 会话集合变化时，已打开的 Popover 立即收起，避免点到已关闭/已变化的旧项。
            if (sessionMenu != null && sessionMenu.IsOpen) sessionMenu.Hide();
            v.Closed += delegate
            {
                // 只移除自己的记录：同一地址若因异常出现多个窗口，先关的那个
                // 不能把另一个仍在联网的会话从状态里抹掉（W7）。
                NewLanVncViewer.ViewerWindow current;
                if (openViews.TryGetValue(addr, out current) && ReferenceEquals(current, v))
                    openViews.Remove(addr);
                if (sessionMenu != null && sessionMenu.IsOpen) sessionMenu.Hide();
                RefreshAssist();
                ReloadHosts();
            };
            v.Show();
            v.Activate();
            RefreshAssist();
        }

        void ActivateView(string address)
        {
            NewLanVncViewer.ViewerWindow v;
            if (!openViews.TryGetValue(address, out v)) return;
            try
            {
                if (v.WindowState == WindowState.Minimized) v.WindowState = WindowState.Normal;
                v.Activate();
            }
            catch (Exception) { }
        }

        /// <summary>会话胶囊：列出所有远程窗口与多屏协同会话。</summary>
        void ShowSessionMenu()
        {
            if (sessionMenu == null || sessionPill == null) return;
            if (sessionMenu.IsOpenFor(sessionPill)) { sessionMenu.Hide(); return; }
            sessionMenu.Clear();
            bool hasCollab = activeCollab != null && activeCollab.Active;
            bool hasAppShare = activeAppShare != null && activeAppShare.Active;
            if (hasAppShare)
            {
                sessionMenu.AddTitle("应用共享 · " + (activeAppShareAddr ?? ""));
                sessionMenu.AddItem("copy", "复制最新协同提示词", delegate
                {
                    if (activeAppShare != null)
                    {
                        activeAppShare.CopyDynamicPrompt();
                        ShowToast("已复制动态协同提示词");
                    }
                });
                sessionMenu.AddItem("x", "断开应用共享", delegate
                {
                    if (activeAppShare != null) activeAppShare.Stop("用户断开");
                }, true);
                if (hasCollab || openViews.Count > 0) sessionMenu.AddSeparator();
            }
            if (hasCollab)
            {
                sessionMenu.AddTitle("多屏协同 · " + (activeCollabAddr ?? ""));
                sessionMenu.AddItem("displays", "推送当前活动窗到对方", delegate
                {
                    if (activeCollab != null) activeCollab.PushForegroundOrReturn();
                });
                sessionMenu.AddItem("refresh", "拉回全部跨屏窗口", delegate
                {
                    if (activeCollab != null) activeCollab.RecallAllMigratedWindows();
                });
                sessionMenu.AddItem("x", "断开多屏协同", delegate
                {
                    if (activeCollab != null) activeCollab.Stop("用户断开");
                }, true);
                if (openViews.Count > 0) sessionMenu.AddSeparator();
            }
            if (openViews.Count > 0)
            {
                sessionMenu.AddTitle("远程会话 · " + openViews.Count + " 个");
                foreach (KeyValuePair<string, NewLanVncViewer.ViewerWindow> kv in openViews)
                {
                    string addr = kv.Key;
                    sessionMenu.AddItem("window", addr, delegate { ActivateView(addr); }, false, false, "切换");
                }
            }
            sessionMenu.Show(sessionPill);
        }

        void TouchHost(string address, string password, bool remember)
        {
            try
            {
                NewLanVncViewer.HostStore.Update(delegate(List<NewLanVncViewer.HostEntry> list)
                {
                    NewLanVncViewer.HostEntry e = list.Find(delegate(NewLanVncViewer.HostEntry x)
                    {
                        return string.Equals(x.Address, address, StringComparison.OrdinalIgnoreCase);
                    });
                    if (e == null)
                    {
                        e = new NewLanVncViewer.HostEntry();
                        e.Address = address;
                        list.Add(e);
                    }
                    e.LastConnected = DateTime.UtcNow.Ticks;
                    // 用户在密码框里明确取消「记住密码」时，只记设备和最近连接时间（W2）；
                    // 已保存的旧密码保持不动，避免把用户原有的记录悄悄删掉。
                    if (remember && !string.IsNullOrEmpty(password)) e.Password = password;
                });
            }
            catch (Exception e) { SetStatus("保存设备失败：" + e.Message, true); }
        }

        void ReloadHosts()
        {
            if (hostGrid == null) return;
            hostGrid.Children.Clear();
            cards.Clear();
            selectedCard = null;
            List<NewLanVncViewer.HostEntry> list;
            if (debugHosts != null) list = new List<NewLanVncViewer.HostEntry>(debugHosts);
            else if (DebugConstructionHosts != null)
                list = new List<NewLanVncViewer.HostEntry>(DebugConstructionHosts);
            else
            {
                try { list = NewLanVncViewer.HostStore.Load(); }
                catch (Exception) { list = new List<NewLanVncViewer.HostEntry>(); }
            }
            foreach (NewLanVncViewer.HostEntry e in list)
            {
                NewLanVncViewer.HostCard card = new NewLanVncViewer.HostCard(e);
                card.ConnectRequested += delegate(NewLanVncViewer.HostCard c) { ConnectCard(c); };
                card.CollabRequested += delegate(NewLanVncViewer.HostCard c) { ConnectCardCollab(c); };
                card.AppShareRequested += delegate(NewLanVncViewer.HostCard c) { ConnectCardAppShare(c); };
                card.DoubleClicked += delegate(NewLanVncViewer.HostCard c) { ConnectCard(c); };
                card.RenameRequested += delegate(NewLanVncViewer.HostCard c) { RenameHost(c); };
                card.DeleteRequested += delegate(NewLanVncViewer.HostCard c) { DeleteHost(c); };
                card.ClearThumbRequested += delegate(NewLanVncViewer.HostCard c)
                {
                    NewLanVncViewer.ThumbCache.Delete(c.Entry.Address);
                    c.ReloadThumb();
                };
                card.OptionsRequested += delegate(NewLanVncViewer.HostCard c) { ConnectCard(c, true); };
                card.Selected += delegate(NewLanVncViewer.HostCard c)
                {
                    if (selectedCard != null && !ReferenceEquals(selectedCard, c))
                        selectedCard.Select(false);
                    selectedCard = c;
                };
                card.StateChanged += delegate(NewLanVncViewer.HostCard c)
                {
                    // 「全部」筛选且不按在线排序时，状态变化只影响计数；避免每次探测都清空重排卡片。
                    if (hostFilter == 0) UpdateHostCount();
                    else ApplyHostView();
                };
                // UI-04: 重建卡片时按当前活跃会话（远程控制 / 多屏协同 / 应用共享 / 正在连接）还原状态，
                // 避免连接成功后 ReloadHosts 把卡片抹回默认 Idle。
                string normAddr = e.Address ?? "";
                string parsedHost;
                int parsedPort;
                if (ParseAddress(normAddr, out parsedHost, out parsedPort))
                    normAddr = FormatHostPort(parsedHost, parsedPort);
                bool isConnected = openViews.ContainsKey(normAddr)
                    || (!string.IsNullOrEmpty(e.Address) && openViews.ContainsKey(e.Address))
                    || (activeCollab != null && (string.Equals(activeCollabAddr, normAddr, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(activeCollabAddr, e.Address, StringComparison.OrdinalIgnoreCase)))
                    || (activeAppShare != null && (string.Equals(activeAppShareAddr, normAddr, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(activeAppShareAddr, e.Address, StringComparison.OrdinalIgnoreCase)));
                if (isConnected)
                    card.SetState(NewLanVncViewer.HostCardState.Connected);
                else if (connecting.Contains(normAddr)
                    || (!string.IsNullOrEmpty(e.Address) && connecting.Contains(e.Address)))
                    card.SetState(NewLanVncViewer.HostCardState.Connecting);
                cards.Add(card);
            }
            ApplyHostView();
            if (debugHosts == null && DebugConstructionHosts == null) ProbeAll();
        }

        /// <summary>按筛选/排序把卡片挂到 WrapPanel；卡片实例保留（缩略图与在线状态不丢）。</summary>
        void ApplyHostView()
        {
            if (hostGrid == null) return;
            List<NewLanVncViewer.HostCard> shown = new List<NewLanVncViewer.HostCard>();
            foreach (NewLanVncViewer.HostCard c in cards)
            {
                bool online = c.IsOnline;
                if (hostFilter == 1 && !online) continue;
                if (hostFilter == 2 && online) continue;
                shown.Add(c);
            }
            shown.Sort(delegate(NewLanVncViewer.HostCard a, NewLanVncViewer.HostCard b)
            {
                int r;
                if (hostSort == 1)
                    r = string.Compare(a.Entry.Name, b.Entry.Name, StringComparison.CurrentCultureIgnoreCase);
                else if (hostSort == 2)
                    r = string.Compare(a.Entry.Address, b.Entry.Address, StringComparison.OrdinalIgnoreCase);
                else
                {
                    r = b.Entry.LastConnected.CompareTo(a.Entry.LastConnected);
                    if (r == 0) r = string.Compare(a.Entry.Address, b.Entry.Address, StringComparison.OrdinalIgnoreCase);
                }
                return r;
            });
            hostGrid.Children.Clear();
            foreach (NewLanVncViewer.HostCard c in shown) hostGrid.Children.Add(c);

            UpdateHostCount();
            UpdateEmptyState(shown.Count);
        }

        void UpdateHostCount()
        {
            if (listCount == null) return;
            if (cards.Count == 0) { listCount.Text = ""; return; }
            int online = 0;
            foreach (NewLanVncViewer.HostCard c in cards) if (c.IsOnline) online++;
            listCount.Text = cards.Count + " 台 · " + online + " 台在线";
        }

        void UpdateEmptyState(int shown)
        {
            if (emptyState == null) return;
            if (shown > 0) { emptyState.Visibility = Visibility.Collapsed; return; }
            emptyState.Visibility = Visibility.Visible;
            if (cards.Count == 0)
            {
                emptyTitle.Text = "还没有常用设备";
                emptyDesc.Text = "在右上角填地址和密码，点「连接」；连上之后这台设备会自动出现在这里，下次点一下就能直连。";
            }
            else if (hostFilter == 1)
            {
                emptyTitle.Text = "没有在线的设备";
                emptyDesc.Text = "后台探测暂时没有连通的设备；可以切回「全部」查看已保存的设备。";
            }
            else
            {
                emptyTitle.Text = "没有离线的设备";
                emptyDesc.Text = "当前保存的设备都在线。";
            }
        }

        void ConnectCard(NewLanVncViewer.HostCard card, bool forceDialog = false)
        {
            string host;
            int port;
            if (!ParseAddress(card.Entry.Address, out host, out port))
            {
                SetStatus("地址无效：" + card.Entry.Address, true);
                return;
            }
            if (IsSelfEndpoint(host, port))
            {
                SetStatus("这是本机正在监听的端口，不能连接自己。", true);
                return;
            }
            if (forceDialog || string.IsNullOrEmpty(card.Entry.Password))
            {
                NewLanVncViewer.ConnectDialog.Result r = NewLanVncViewer.ConnectDialog.Ask(
                    this, FormatHostPort(host, port), card.Entry.Password, card.Entry.Plain);
                if (r == null) return;
                card.SetState(NewLanVncViewer.HostCardState.Connecting);
                Connect(host, port, r.Password, r.PlainVnc, r.Remember, card);
                return;
            }
            card.SetState(NewLanVncViewer.HostCardState.Connecting);
            Connect(host, port, card.Entry.Password, card.Entry.Plain, true, card);
        }

        void ConnectCardCollab(NewLanVncViewer.HostCard card)
        {
            string host;
            int port;
            if (!ParseAddress(card.Entry.Address, out host, out port))
            {
                SetStatus("地址无效：" + card.Entry.Address, true);
                return;
            }
            if (IsSelfEndpoint(host, port))
            {
                SetStatus("这是本机正在监听的端口，不能连接自己。", true);
                return;
            }
            card.SetState(NewLanVncViewer.HostCardState.Connecting);
            ConnectCollab(host, port, card.Entry.Password, collabEdge, true, card);
        }

        void ConnectCardAppShare(NewLanVncViewer.HostCard card)
        {
            string host;
            int port;
            if (!ParseAddress(card.Entry.Address, out host, out port))
            {
                SetStatus("地址无效：" + card.Entry.Address, true);
                return;
            }
            if (IsSelfEndpoint(host, port))
            {
                SetStatus("这是本机正在监听的端口，不能连接自己。", true);
                return;
            }
            card.SetState(NewLanVncViewer.HostCardState.Connecting);
            ConnectAppShare(host, port, card.Entry.Password, true, card);
        }

        void AddHost()
        {
            NewLanVncViewer.AddHostDialog dlg = new NewLanVncViewer.AddHostDialog();
            dlg.Owner = this;
            if (dlg.ShowDialog() != true || dlg.Result == null) return;   // 取消不新增
            // 弹窗把新设备放在 Result 里；必须显式写进 HostStore，光 ReloadHosts 只是重刷旧列表（W5）。
            NewLanVncViewer.HostEntry added = dlg.Result;
            try
            {
                NewLanVncViewer.HostStore.Update(delegate(List<NewLanVncViewer.HostEntry> list)
                {
                    NewLanVncViewer.HostEntry e = list.Find(delegate(NewLanVncViewer.HostEntry x)
                    {
                        return string.Equals(x.Address, added.Address, StringComparison.OrdinalIgnoreCase);
                    });
                    if (e == null)
                    {
                        e = new NewLanVncViewer.HostEntry();
                        e.Address = added.Address;
                        e.Plain = added.Plain;
                        list.Add(e);
                    }
                    if (!string.IsNullOrEmpty(added.Name)) e.Name = added.Name;
                    if (!string.IsNullOrEmpty(added.Password)) e.Password = added.Password;
                });
                SetStatus("已添加设备：" + added.Address, false);
            }
            catch (Exception e) { SetStatus("添加设备失败：" + e.Message, true); }
            ReloadHosts();
        }

        void RenameHost(NewLanVncViewer.HostCard card)
        {
            string name = NewLanVncViewer.PromptDialog.Ask(this, "重命名设备", card.Entry.Address, card.Entry.Name);
            if (name == null) return;
            NewLanVncViewer.HostStore.Update(delegate(List<NewLanVncViewer.HostEntry> list)
            {
                NewLanVncViewer.HostEntry e = list.Find(delegate(NewLanVncViewer.HostEntry x)
                {
                    return string.Equals(x.Address, card.Entry.Address, StringComparison.OrdinalIgnoreCase);
                });
                if (e != null) e.Name = name;
            });
            ReloadHosts();
        }

        void DeleteHost(NewLanVncViewer.HostCard card)
        {
            if (!UiKit.Confirm(this, "删除设备",
                    "确定删除这台设备吗？\r\n" + card.Entry.Address
                    + "\r\n\r\n（不会断开当前已打开的会话）",
                    "删除", true, "取消", false, 420))
                return;
            NewLanVncViewer.HostStore.Update(delegate(List<NewLanVncViewer.HostEntry> list)
            {
                list.RemoveAll(delegate(NewLanVncViewer.HostEntry x)
                {
                    return string.Equals(x.Address, card.Entry.Address, StringComparison.OrdinalIgnoreCase);
                });
            });
            try { NewLanVncViewer.ThumbCache.Delete(card.Entry.Address); } catch (Exception) { }
            ReloadHosts();
        }

        void ProbeAll()
        {
            if (System.Threading.Interlocked.Exchange(ref probeFlag, 1) == 1) return;
            List<NewLanVncViewer.HostCard> snapshot = new List<NewLanVncViewer.HostCard>(cards);
            Task.Run(delegate
            {
                try
                {
                    foreach (NewLanVncViewer.HostCard card in snapshot)
                    {
                        string host;
                        int port;
                        if (!ParseAddress(card.Entry.Address, out host, out port)) continue;
                        if (IsLocalAddress(host)) continue;
                        bool ok = TcpProbe(host, port);
                        bool verified = card.Entry.LastConnected > 0 && !string.IsNullOrEmpty(card.Entry.Password);
                        NewLanVncViewer.HostCard c = card;
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            if (!cards.Contains(c)) return;
                            c.SetReachable(ok, verified);
                        }));
                    }
                }
                finally { System.Threading.Interlocked.Exchange(ref probeFlag, 0); }
            });
        }

        int probeFlag;

        static bool TcpProbe(string host, int port)
        {
            TcpClient tcp = new TcpClient();
            try
            {
                IAsyncResult ar = tcp.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(1500)) return false;
                tcp.EndConnect(ar);
                return true;
            }
            catch (Exception) { return false; }
            finally { try { tcp.Close(); } catch (Exception) { } }
        }

        static bool IsLocalAddress(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            string h = host.Trim().Trim('[', ']');
            if (string.Equals(h, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
            System.Net.IPAddress ip;
            if (!System.Net.IPAddress.TryParse(h, out ip)) return false;
            if (System.Net.IPAddress.IsLoopback(ip)) return true;
            try
            {
                foreach (System.Net.NetworkInformation.NetworkInterface nic in
                    System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    foreach (System.Net.NetworkInformation.UnicastIPAddressInformation ua in
                        nic.GetIPProperties().UnicastAddresses)
                        if (ua.Address.Equals(ip)) return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        static bool IsSelfEndpoint(string host, int port)
        {
            if (!IsLocalAddress(host)) return false;
            TcpListener probe = new TcpListener(System.Net.IPAddress.Loopback, port);
            try
            {
                probe.Start();
                probe.Stop();
                return false;
            }
            catch (SocketException) { return true; }
            finally { try { probe.Stop(); } catch (Exception) { } }
        }

        void SetStatus(string text, bool error)
        {
            if (statusMsg == null) return;
            statusMsg.Text = text ?? "";
            statusMsg.Foreground = Theme.Brush(error ? "redInk" : "muted");
        }

        void ShowToast(string text)
        {
            if (toast == null) return;
            toastText.Text = text ?? "";
            toast.Visibility = Visibility.Visible;
            toastTimer.Stop();
            toastTimer.Start();
        }

        // ------------------------------------------------------------------
        // 设置 / 主题 / 剪贴板邀请
        // ------------------------------------------------------------------
        void OpenSettings()
        {
            SettingsWindow w = new SettingsWindow(this);
            w.Owner = this;
            w.ShowDialog();
            ReloadHosts();
        }

        void OnThemeChanged()
        {
            if (exiting) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (exiting) return;
                    // 主题只改外观：先取下未提交的地址/密码，重建后再填回去（W8）。
                    // 否则待连接表单被清空，且 pwVisible 与真实可见的输入框可能不一致。
                    string addr = cAddr != null ? (cAddr.Text ?? "") : "";
                    string pw = pwVisible
                        ? (cPlain != null ? (cPlain.Text ?? "") : "")
                        : (cPw != null ? (cPw.Password ?? "") : "");
                    bool vis = pwVisible;
                    BuildAll();
                    if (cAddr != null) cAddr.Text = addr;
                    SetConnectPassword(pw, vis);
                }));
            }
            catch (Exception) { }
        }

        void CheckClipboardInvite()
        {
            if (!IsVisible || WindowState == WindowState.Minimized) return;
            if (!NewLanVncViewer.ViewerSettings.ReadFlag("invite", true)) return;
            uint seq = NewLanVncViewer.NativeClipboardWpf.GetClipboardSequenceNumber();
            if (seq != 0 && seq == lastInviteSeq) return;
            lastInviteSeq = seq;
            if (NewLanVncViewer.AssistClipMarker.IsAssistWrite(seq)) return;
            string text;
            try
            {
                if (!System.Windows.Clipboard.ContainsText()) return;
                text = System.Windows.Clipboard.GetText();
            }
            catch (Exception) { return; }
            if (!string.IsNullOrEmpty(lastSelfCopiedText) && string.Equals(text, lastSelfCopiedText, StringComparison.Ordinal))
                return;
            string address, password, expiry;
            if (!NewLanVncViewer.InviteParser.TryParse(text, out address, out password, out expiry)) return;
            int ownPort = lastStatus != null ? lastStatus.Port : 0;
            if (NewLanVncViewer.InviteParser.IsSelfInvite(address, password, ownPort, CurrentAssistPassword()))
                return;

            // 是连接信息：填进右卡并弹确认框（显示地址/密码/有效期，不自动连）。
            cAddr.Text = address;
            SetConnectPassword(password);
            SetStatus("检测到连接信息：" + address + "，点「连接」开始。", false);
            if (inviteDialogOpen) return;
            inviteDialogOpen = true;
            try
            {
                if (ConfirmInvite(address, password, expiry)) ConnectFromInput();
            }
            finally { inviteDialogOpen = false; }
        }

        /// <summary>收到连接信息的确认框：三项都显示出来，用户点「连接」才继续。</summary>
        bool ConfirmInvite(string address, string password, string expiry)
        {
            Window w = UiKit.DialogShell("收到连接信息", 460, 300);
            StackPanel col = new StackPanel();
            col.Margin = new Thickness(20);

            col.Children.Add(UiKit.Text("检测到一条连接信息", Theme.FsStrong, "text", true));
            TextBlock warn = UiKit.Text(
                "来源：本机剪贴板。请确认这是对方本人发来的；连上后你将看到并操作对方的电脑。",
                Theme.FsSub, "muted", false, true);
            warn.Margin = new Thickness(0, 6, 0, 12);
            col.Children.Add(warn);

            InviteRow(col, "连接地址", address);
            InviteRow(col, "连接密码", password);
            InviteRow(col, "有效期", expiry);

            Button cancel = UiKit.Button("取消", BtnKind.Normal);
            Button ok = UiKit.Button("连接", BtnKind.Primary);
            cancel.IsCancel = true;
            ok.IsDefault = true;
            StackPanel row = UiKit.ButtonRow(cancel, ok);
            row.Margin = new Thickness(0, 16, 0, 0);
            col.Children.Add(row);

            bool connect = false;
            cancel.Click += delegate { w.Close(); };
            ok.Click += delegate { connect = true; w.Close(); };

            w.Content = col;
            w.Owner = this;
            w.ShowDialog();
            return connect;
        }

        void InviteRow(StackPanel parent, string label, string value)
        {
            Grid g = new Grid();
            g.Margin = new Thickness(0, 3, 0, 3);
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            TextBlock k = UiKit.Text(label, Theme.FsSub, "muted");
            Grid.SetColumn(k, 0);
            g.Children.Add(k);
            TextBlock v = UiKit.Text(string.IsNullOrEmpty(value) ? "—" : value, Theme.FsBody, "text");
            v.FontFamily = Theme.Mono;
            v.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(v, 1);
            g.Children.Add(v);
            parent.Children.Add(g);
        }

        // ------------------------------------------------------------------
        // 生命周期
        // ------------------------------------------------------------------
        void OnLoaded(object sender, RoutedEventArgs e)
        {
            assistTimer = new DispatcherTimer();
            assistTimer.Interval = TimeSpan.FromSeconds(3);
            assistTimer.Tick += delegate(object s, EventArgs a) { RefreshAssist(); };
            assistTimer.Start();

            probeTimer = new DispatcherTimer();
            probeTimer.Interval = TimeSpan.FromSeconds(30);
            probeTimer.Tick += delegate(object s, EventArgs a) { ProbeAll(); };
            probeTimer.Start();

            clipTimer = new DispatcherTimer();
            clipTimer.Interval = TimeSpan.FromSeconds(1.5);
            clipTimer.Tick += delegate(object s, EventArgs a) { CheckClipboardInvite(); };
            clipTimer.Start();

            // 优雅退出：`SpanScreen.exe --quit` 会通知这里退出（托盘图标随之销毁）。
            // 测试脚本用它代替 Kill，避免每次杀进程都在通知区留下"幽灵图标"。
            try
            {
                quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
                Thread quitThread = new Thread(delegate()
                {
                    while (!exiting)
                    {
                        try
                        {
                            if (!quitEvent.WaitOne(500)) continue;
                            if (exiting) return;
                            Dispatcher.BeginInvoke(new Action(delegate { ExitApp(); }));
                            return;
                        }
                        catch (Exception) { return; }
                    }
                });
                quitThread.IsBackground = true;
                quitThread.Start();
            }
            catch (Exception) { }

            // UI-14: 创建并监听跨实例唤起命名事件，第二实例直接 Set 事件唤起，无需走脆弱的标题查找。
            try
            {
                showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                Thread showThread = new Thread(delegate()
                {
                    while (!exiting)
                    {
                        try
                        {
                            if (!showEvent.WaitOne(500)) continue;
                            if (exiting) return;
                            Dispatcher.BeginInvoke(new Action(delegate { ShowFromTray(); }));
                        }
                        catch (Exception) { return; }
                    }
                });
                showThread.IsBackground = true;
                showThread.Start();
            }
            catch (Exception) { }

            cAddr.Focus();
            ApplyStartupAddress();
        }

        /// <summary>
        /// 启动参数 --connect 带的地址：首次启动直接读内存；第二实例通过 pending-connect.txt 传进来（W11）。
        /// 只预填、不自动连接，用户仍自己点「连接」。
        /// </summary>
        void ApplyStartupAddress()
        {
            string addr = NewLanVncViewer.Program.StartupAddress;
            try
            {
                string path = System.IO.Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "NewLanVNC",
                    "pending-connect.txt");
                if (File.Exists(path))
                {
                    string queued = File.ReadAllText(path, Encoding.UTF8).Trim();
                    if (!string.IsNullOrEmpty(queued)) addr = queued;
                    try { File.Delete(path); } catch (Exception) { }
                }
            }
            catch (Exception) { }
            NewLanVncViewer.Program.StartupAddress = null;
            if (string.IsNullOrEmpty(addr) || cAddr == null) return;
            cAddr.Text = addr;
            SetStatus("已填入启动参数中的地址：" + addr + "，点「连接」开始。", false);
            cAddr.Focus();
            cAddr.CaretIndex = cAddr.Text.Length;
        }

        void OnSourceInitialized(object sender, EventArgs e)
        {
            try
            {
                HwndSource src = (HwndSource)PresentationSource.FromVisual(this);
                if (src == null) return;
                showMessage = NewLanVnc.NativeMethods.RegisterWindowMessageW(ShowMessageName);
                src.AddHook(WndProc);
            }
            catch (Exception) { }
        }

        uint showMessage;

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (showMessage != 0 && (uint)msg == showMessage)
            {
                ShowFromTray();
                handled = true;
            }
            return IntPtr.Zero;
        }

        internal void ShowFromTray()
        {
            try
            {
                Show();
                WindowState = WindowState.Normal;
                Activate();
                // 第二实例带 --connect 唤起时，把地址补进表单（W11）。
                ApplyStartupAddress();
            }
            catch (Exception) { }
        }

        void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (exiting) return;
            // 关窗缩到托盘；真正退出走托盘菜单。
            e.Cancel = true;
            Hide();
            TrayIcon.ShowBalloonOnce();
        }

        void OnClosed(object sender, EventArgs e)
        {
            exiting = true;
            try { if (assistTimer != null) assistTimer.Stop(); } catch (Exception) { }
            try { if (probeTimer != null) probeTimer.Stop(); } catch (Exception) { }
            try { if (clipTimer != null) clipTimer.Stop(); } catch (Exception) { }
            try { if (quitEvent != null) { quitEvent.Set(); quitEvent.Dispose(); quitEvent = null; } } catch (Exception) { }
            try { if (showEvent != null) { showEvent.Set(); showEvent.Dispose(); showEvent = null; } } catch (Exception) { }
            Theme.Changed -= OnThemeChanged;
            try { if (activeCollab != null) activeCollab.Stop("程序退出"); } catch (Exception) { }
            activeCollab = null;
            try { if (activeAppShare != null) activeAppShare.Stop("程序退出"); } catch (Exception) { }
            activeAppShare = null;
            foreach (NewLanVncViewer.ViewerWindow v in openViews.Values)
            {
                try { v.Close(); } catch (Exception) { }
            }
        }

        internal void ExitApp()
        {
            exiting = true;
            TrayIcon.Dispose();
            try { Close(); } catch (Exception) { }
            try { Application.Current.Shutdown(); } catch (Exception) { }
        }
    }
}
