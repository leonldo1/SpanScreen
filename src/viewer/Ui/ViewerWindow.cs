using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;

namespace NewLanVncViewer
{
    internal sealed partial class ViewerWindow : Window
    {
        RfbClient client;                 // 重连成功后会替换
        readonly string hostAddress;
        readonly string connectHost;
        readonly int connectPort;
        readonly string connectPassword;
        readonly bool connectPlain;          // 重连时保持"标准明文 VNC"模式
        readonly string baseTitle;
        // 副屏只读：只请求主机桌面的一块矩形，不发送键鼠；默认不持久化。
        bool subscreen;
        int subX;
        int subY;
        int subW;
        int subH;
        int bitmapViewX;
        int bitmapViewY;
        int remotePointerX;
        int remotePointerY;
        bool remotePointerValid;
        int pointerUiPending;
        int frameUiPending;
        long lastRenderTicks;
        bool clipboardWasOn;
        bool keepAwake;
        Button btnSubscreen;
        Button btnSas;
        Border subscreenBadge;
        CheckBox extendCheck;
        CheckBox extendSharpCheck;
        Border extensionCard;
        TextBlock extensionText;
        Button extensionExit;
        ProgressBar extensionProgress;
        ExtensionSession extension;
        bool extensionStarting;
        bool extensionUiUpdating;
        int extensionGen;
        // 原位重连状态
        bool reconnecting;
        volatile bool reconnectCancel;
        int reconnectGen;                 // 每发起一次重连 +1，旧线程据此退出
        Grid reconnectOverlay;
        TextBlock reconnectText;
        Button reconnectRetry;
        Button reconnectCancelBtn;
        readonly Grid view;
        readonly ScrollViewer scroll;
        readonly Image image;
        readonly Canvas cursorLayer;
        readonly Image cursorImage;
        readonly StackPanel bar;
        readonly Border statusBorder;
        readonly TextBlock status;
        // 按"物理键 → 按下时实际发送的 keysym"记账：字符 keysym 随 Shift/CapsLock 变化，
        // 抬起时必须发同一个，否则远端会漏 key-up（并让 ReleaseKeyboard 发错）。
        readonly Dictionary<Key, uint> downKeys = new Dictionary<Key, uint>();
        readonly DispatcherTimer renderTimer;
        readonly DispatcherTimer clipTimer;
        Button btnQuality;
        int timerFps = 60;      // 当前渲染定时器的实际帧率（自适应从 60 起步）
        double renderAvgMs;     // 每帧渲染耗时（指数平滑），用于自适应
        WriteableBitmap bitmap;
        bool keyboardCaptured = true;
        bool clipboardSync = false;
        enum ViewMode { Zoom, Fit, Fill, Actual }
        // 默认适应窗口：远端分辨率大于本地时，一进来就能看全屏，不用手动点「适应」
        ViewMode viewMode = ViewMode.Fit;
        double zoom = 1.0;
        double effectiveScale = 1.0;
        TextBox zoomText;
        bool fullscreen;
        ViewMode modeBeforeFullscreen = ViewMode.Fit;
        bool disposed;
        WindowStyle savedStyle;
        WindowState savedState;
        ResizeMode savedResize;
        double savedLeft;
        double savedTop;
        double savedWidth;
        double savedHeight;
        bool savedTopmost;
        byte buttonMask;
        int lastX;
        int lastY;
        long lastBytes;
        DateTime lastStatTime;
        DateTime lastStatusTime;
        string lastStatusText = "";
        double lastKbps;
        DateTime pausedAt = DateTime.MinValue;
        Button btnQuick1, btnQuick2;             // 两个快捷按钮（远端开浏览器/资源管理器）
        Border topBar;                           // 悬浮工具栏
        bool barHover;                           // 鼠标停在工具栏上
        DispatcherTimer barHideTimer;            // 离开后延时收起
        bool inputBlocked;                       // 尺寸变化后、新画面就绪前禁止新输入
        volatile bool dropPending;               // 正在等远端执行拖放：期间不能动鼠标
        DateTime dragProbeNext = DateTime.MinValue;   // 拖出画面探测节流
        // 一次拖拽手势只探测一次：每秒反复探测会让远端拖放被反复接管，
        // 源端光标在"禁止"和正常之间闪烁（用户看到的就是鼠标若隐若现）。
        bool dragProbed;
        int dragPullWanted;                           // 本次反向拖拽要拉取的文件数
        int dragPullGot;
        int dragPullGen;                              // 防止上一轮的超时回调误杀新一次拉取
        DateTime pullDeadline = DateTime.MinValue;    // 拉取"无进展"超时：有进度就顺延
        long pullLastRecvBytes;                       // 上一次看到的接收字节数
        readonly List<string> dragPullPaths = new List<string>();
        // 反向拖出的"这次请求到底要哪些文件"：用于把聊天同时发来的附件 A 挡在拖出结果之外（F3）。
        readonly List<string> pullExpectedNames = new List<string>();
        readonly List<long> pullExpectedSizes = new List<long>();
        readonly List<string> pullExpectedZipPrefixes = new List<string>();
        // 拖拽传输进度 HUD：正向发送和反向拉取共用一个底部悬浮条。
        // 只在查看窗显示；受控端/协议不参与。
        Border transferPanel;
        TextBlock transferText;
        ProgressBar transferBar;
        DispatcherTimer transferHideTimer;
        TaskbarItemInfo taskbarInfo;
        readonly HashSet<int> dragSendIds = new HashSet<int>();
        readonly Dictionary<int, long> dragSendSizes = new Dictionary<int, long>();
        int dragSendTotalItems;
        int dragSendFinishedItems;                    // 已发送完或已失败的文件数
        int dragSendFailedItems;
        long dragSendTotalBytes;
        long dragSendCompletedBytes;
        int dragSendCurrentId = -1;
        int dragSendCurrentPct;
        string dragSendCurrentName = "";
        bool dragSendActive;
        bool dragSendWaitDrop;                        // 单文件要等远端 0x28 落点结果
        byte dragDropResult = 255;
        string dragDropMsg = "";
        bool dragDropTimedOut;
        DateTime transferLastUi = DateTime.MinValue;  // 进度事件节流（避免刷爆 Dispatcher）
        string pullCurrentName = "";
        DateTime dropPendingUntil = DateTime.MinValue;
        DateTime inputBlockedUntil = DateTime.MinValue;
        int appliedSeq;                          // 已经真正绘制过像素的尺寸序号
        int blockedSeq;                          // 当前阻断对应的尺寸序号
        string notice;
        DateTime noticeUntil;
        string lastClipboard = "";
        string lastClipRich = "";
        volatile string lastClipImageHash = "";
        uint lastClipSeq;
        ClipboardClient clipClient;
        ChatClient chatClient;
        ChatWindow chatWindow;
        bool clipConnecting;
        int clipRetries;                     // 剪贴板通道自动重连次数（成功即清零）
        DispatcherTimer clipRetryTimer;      // 断线 3 秒后重试一次
        CheckBox chkClip;                    // 剪贴板同步勾选框（需要被其它会话程序化取消）
        // 同一时刻只允许一个会话占用本机剪贴板：后开的接管，前一个自动关闭并提示。
        static ViewerWindow clipboardOwner;
        bool chatConnecting;
        bool hasCursor;
        bool mouseOverContent;
        readonly Stopwatch renderWatch = new Stopwatch();
        DateTime perfStart = DateTime.Now;
        TimeSpan perfCpuStart = Process.GetCurrentProcess().TotalProcessorTime;
        long perfFrames;      // 真正有新像素矩形的绘制次数
        long perfTicks;       // 定时器触发次数（含没有新画面的空转）
        long perfRects;
        double perfRenderMs;
        double perfDecodeMs;
        double perfUiWaitMs;
        public bool LostConnection { get; private set; }

        public ViewerWindow(RfbClient initialClient, string address)
        {
            // 参数不要叫 client：构造期挂的 Closed/StateChanged 闭包会按名字捕获它，
            // 自动重连替换 client 字段后，关窗仍会去 Dispose 第一次连接的旧对象（S1）。
            this.client = initialClient;
            // 统一成 host:port：RfbClient 协商编码时用的是解析后的 Host + Port，
            // 早期这里存的是用户原始输入（可能带端口、也可能不带），导致"记住的画质"读不到。
            hostAddress = client.Host + ":" + client.Port;
            connectHost = client.Host;
            connectPort = client.Port;
            connectPassword = client.Password;
            connectPlain = client.Plain;
            baseTitle = address + " - SpanScreen 控制端 " + (client.Plain ? "[明文]" : "[TLS]");
            Title = baseTitle;
            Width = 1200;
            Height = 800;
            MinWidth = 640;
            MinHeight = 480;
            Background = Brushes.Black;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Microsoft YaHei UI");
            FontSize = 13;
            NewLanVnc.Theme.ApplyWindowChrome(this);
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            DockPanel root = new DockPanel();
            Content = root;

            // 悬浮工具栏：默认隐藏，鼠标移到画面顶部才滑出。
            // 不放进 DockPanel，避免显示/隐藏时画面上下跳动 40px。
            topBar = new Border();
            topBar.Background = new SolidColorBrush(Color.FromRgb(245, 245, 245));
            topBar.Height = 40;
            topBar.Visibility = Visibility.Collapsed;

            bar = new StackPanel();
            bar.Orientation = Orientation.Horizontal;
            // 靠左：内容比视口宽时横向滚动，不居中（居中会让滚动位置来回跳）
            bar.HorizontalAlignment = HorizontalAlignment.Left;
            bar.VerticalAlignment = VerticalAlignment.Center;
            // 按钮已经不少，窄窗口单独给工具栏横向滚动，避免右侧按钮被裁掉。
            ScrollViewer barScroll = new ScrollViewer();
            barScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            barScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            // 必须是 Left：Center 会把内容按视口宽排，按钮被压扁、文字截成一个字
            barScroll.HorizontalContentAlignment = HorizontalAlignment.Left;
            barScroll.Content = bar;
            topBar.Child = barScroll;

            Button btnDisconnect = MakeButton("断开");
            btnDisconnect.Click += delegate { Close(); };
            bar.Children.Add(btnDisconnect);

            Button btnFull = MakeButton("全屏");
            btnFull.Click += delegate { ToggleFullscreen(); };
            bar.Children.Add(btnFull);

            btnSubscreen = MakeButton("副屏只读");
            btnSubscreen.ToolTip = "只查看主机桌面的一块区域（如虚拟显示器），不发送键鼠；自动防止本机息屏";
            btnSubscreen.Click += delegate { ToggleSubscreen(); };
            bar.Children.Add(btnSubscreen);

            extendCheck = new CheckBox();
            extendCheck.Content = "作为扩展屏";
            extendCheck.VerticalAlignment = VerticalAlignment.Center;
            extendCheck.Margin = new Thickness(6, 0, 0, 0);
            extendCheck.ToolTip = "把本机虚拟显示器作为对方的扩展屏；需要对方勾选“允许作为扩展屏”";
            extendCheck.Checked += delegate
            {
                extendSharpCheck.Visibility = Visibility.Visible;
                if (extensionUiUpdating) return;
                StartExtension();
            };
            extendCheck.Unchecked += delegate
            {
                extendSharpCheck.Visibility = Visibility.Collapsed;
                if (extensionUiUpdating) return;
                StopExtension();
            };
            bar.Children.Add(extendCheck);

            extendSharpCheck = new CheckBox();
            extendSharpCheck.Content = "清晰优先";
            extendSharpCheck.VerticalAlignment = VerticalAlignment.Center;
            extendSharpCheck.Margin = new Thickness(6, 0, 0, 0);
            extendSharpCheck.ToolTip =
                "停手约 0.4 秒后补一张无损 PNG（任务栏/文字立刻原生锐利）；" +
                "关闭则 1.5 秒才补，减少静止时的带宽";
            extendSharpCheck.IsChecked = ViewerSettings.ReadExtendSharp();
            extendSharpCheck.Visibility = Visibility.Collapsed;
            extendSharpCheck.Checked += delegate
            {
                ViewerSettings.WriteExtendSharp(true);
                if (extension != null) extension.SharpMode = true;
            };
            extendSharpCheck.Unchecked += delegate
            {
                ViewerSettings.WriteExtendSharp(false);
                if (extension != null) extension.SharpMode = false;
            };
            bar.Children.Add(extendSharpCheck);

            Button btnFit = MakeButton("适应");
            btnFit.Click += delegate { SetMode(ViewMode.Fit); };
            bar.Children.Add(btnFit);

            Button btnFill = MakeButton("填充");
            btnFill.Click += delegate { SetMode(ViewMode.Fill); };
            bar.Children.Add(btnFill);

            Button btnOne = MakeButton("1:1");
            btnOne.Click += delegate { SetMode(ViewMode.Actual); };
            bar.Children.Add(btnOne);

            Button btnOut = MakeButton("−");
            btnOut.Click += delegate { ZoomStep(-1); };
            bar.Children.Add(btnOut);

            zoomText = new TextBox();
            zoomText.Text = "100%";
            zoomText.Width = 58;
            zoomText.Height = 24;
            zoomText.TextAlignment = TextAlignment.Center;
            zoomText.VerticalContentAlignment = VerticalAlignment.Center;
            zoomText.VerticalAlignment = VerticalAlignment.Center;
            zoomText.BorderThickness = new Thickness(0);
            zoomText.Background = Brushes.Transparent;
            zoomText.Padding = new Thickness(0);
            zoomText.Foreground = new SolidColorBrush(Color.FromRgb(60, 60, 60));
            zoomText.ToolTip = "可直接输入 25%–400%，Enter 生效；Ctrl+滚轮 也可缩放";
            zoomText.GotFocus += delegate { zoomText.SelectAll(); };
            zoomText.KeyDown += OnZoomTextKeyDown;
            zoomText.LostFocus += delegate { CommitZoomText(); };
            bar.Children.Add(zoomText);

            Button btnIn = MakeButton("+");
            btnIn.Click += delegate { ZoomStep(1); };
            bar.Children.Add(btnIn);

            btnSas = MakeButton("Ctrl+Alt+Del");
            btnSas.ToolTip = "让被控端发送 Ctrl+Alt+Del（服务模式下可进入登录/锁屏界面）";
            btnSas.Click += delegate { SendSas(); };
            bar.Children.Add(btnSas);

            Button btnChat = MakeButton("聊天（可传文件）");
            btnChat.Click += delegate { OpenChat(); };
            bar.Children.Add(btnChat);

            // 「捕获键盘」按钮已移除：键盘默认始终捕获，点击画面即可重新捕获。
            chkClip = new CheckBox();
            chkClip.Content = "剪贴板同步";
            chkClip.IsChecked = false;
            chkClip.Focusable = false;
            chkClip.VerticalAlignment = VerticalAlignment.Center;
            chkClip.Margin = new Thickness(6, 0, 0, 0);
            chkClip.Checked += delegate
            {
                clipboardSync = true;
                clipRetries = 0;   // 手动重开视为重新开始，不继承上次的失败计数
                EnsureClipboardClient();
            };
            chkClip.Unchecked += delegate
            {
                clipboardSync = false;
                if (clipRetryTimer != null) clipRetryTimer.Stop();
                ClipboardClient cc = clipClient;
                clipClient = null;
                if (cc != null) { try { cc.Dispose(); } catch (Exception) { } }
                if (clipboardOwner == this) clipboardOwner = null;
            };
            bar.Children.Add(chkClip);

            // 标准 VNC 只保证看屏+键鼠：聊天/剪贴板/SAS 都是我们的 TLS SNI 通道，
            // 明文连接下点了必然失败，直接禁用并说明原因。
            if (client.Plain)
            {
                btnSas.IsEnabled = false;
                btnSas.ToolTip = "标准 VNC 模式不支持 Ctrl+Alt+Del";
                btnChat.IsEnabled = false;
                btnChat.ToolTip = "标准 VNC 模式不支持聊天/文件传输";
                chkClip.IsEnabled = false;
                chkClip.ToolTip = "标准 VNC 模式不支持剪贴板同步";
                extendCheck.IsEnabled = false;
                extendCheck.ToolTip = "标准 VNC 模式不支持扩展屏（需要本产品 TLS 通道）";
            }

            // 帧率只影响本机渲染节奏，不改变远端编码/带宽；固定自适应即可，不再给按钮。
            // 全量刷新：残留/花屏时让服务端重发整屏像素（不清空本地，避免闪黑）。
            Button btnRefresh = MakeButton("刷新画面");
            btnRefresh.ToolTip = "重新请求整屏像素，用于纠正残留画面（不是周期刷新）";
            btnRefresh.Click += delegate
            {
                client.RequestFullRefresh();
                notice = "已请求刷新画面…";
                noticeUntil = DateTime.Now.AddSeconds(5);
                image.Focus();
            };
            bar.Children.Add(btnRefresh);

            // 画质：无损 → 高 → 中 → 低。「高/中/低」启用 Tight 的 JPEG 子编码（有损，省带宽）。
            btnQuality = MakeButton("画质：无损");
            btnQuality.ToolTip = "无损 = ZRLE/Tight 无损；高/中/低 = 启用 JPEG 有损压缩，带宽更低、细节略有损失";
            btnQuality.Click += delegate { CycleQuality(); };
            bar.Children.Add(btnQuality);

            // 快捷按钮：左键执行，右键重新编辑；未设置时左键直接弹设置
            btnQuick1 = MakeButton("快捷按钮：未设置");
            btnQuick1.Click += delegate { RunQuick(1); };
            btnQuick1.MouseRightButtonUp += delegate { ShowQuickMenu(btnQuick1, 1); };
            bar.Children.Add(btnQuick1);
            btnQuick2 = MakeButton("快捷按钮：未设置");
            btnQuick2.Click += delegate { RunQuick(2); };
            btnQuick2.MouseRightButtonUp += delegate { ShowQuickMenu(btnQuick2, 2); };
            bar.Children.Add(btnQuick2);
            RefreshQuickButtons();

            view = new Grid();
            view.Background = Brushes.Black;
            view.ClipToBounds = true;
            // 先不加入 root：DockPanel 的 LastChildFill 会把最后一个子元素填满，
            // 如果 view 先加、statusBorder 后加，状态栏会吞掉整个窗口、画面被挤到左侧。
            // view 必须最后加（见 statusBorder 之后）。

            // 工具栏覆盖在画面上方；鼠标移到顶部 8px 才出现
            topBar.VerticalAlignment = VerticalAlignment.Top;
            Panel.SetZIndex(topBar, 150);
            view.Children.Add(topBar);
            barHideTimer = new DispatcherTimer();
            barHideTimer.Interval = TimeSpan.FromSeconds(1.2);
            barHideTimer.Tick += delegate
            {
                barHideTimer.Stop();
                // 菜单开着时鼠标已经离开工具栏；缩放输入框也可能正在编辑。
                // 这两种情况都保持工具栏可见，下一轮再判断，避免菜单悬空/输入框被收走。
                if (moreMenu != null && moreMenu.IsOpen)
                {
                    barHideTimer.Start();
                    return;
                }
                if (IsLocalEditorFocused())
                {
                    barHideTimer.Start();
                    return;
                }
                if (!barHover && buttonMask == 0)
                {
                    topBar.Visibility = Visibility.Collapsed;
                    SetToolbarHandleVisible(true);
                }
            };
            view.MouseMove += delegate(object s, MouseEventArgs e)
            {
                // 正在拖远端内容时不弹，否则把窗口拖到顶边最大化会被挡住
                if (buttonMask != 0) return;
                if (e.GetPosition(view).Y <= 8) ShowTopBar();
            };
            topBar.MouseEnter += delegate { barHover = true; ShowTopBar(); };
            topBar.MouseLeave += delegate { barHover = false; ScheduleBarHide(); };

            scroll = new ScrollViewer();
            scroll.Background = Brushes.Black;
            scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.HorizontalContentAlignment = HorizontalAlignment.Center;
            scroll.VerticalContentAlignment = VerticalAlignment.Center;
            scroll.CanContentScroll = false;
            view.Children.Add(scroll);

            // 只读模式角标：全屏时状态栏会隐藏，靠它始终提醒"当前不发送键鼠"。
            subscreenBadge = new Border();
            subscreenBadge.Background = new SolidColorBrush(Color.FromArgb(190, 20, 20, 20));
            subscreenBadge.CornerRadius = new CornerRadius(4);
            subscreenBadge.Padding = new Thickness(8, 4, 8, 4);
            subscreenBadge.Margin = new Thickness(10);
            subscreenBadge.HorizontalAlignment = HorizontalAlignment.Left;
            subscreenBadge.VerticalAlignment = VerticalAlignment.Top;
            subscreenBadge.IsHitTestVisible = false;
            subscreenBadge.Visibility = Visibility.Collapsed;
            TextBlock badgeText = new TextBlock();
            badgeText.Text = "副屏只读 · 不发送键鼠";
            badgeText.Foreground = Brushes.White;
            badgeText.FontSize = 12;
            subscreenBadge.Child = badgeText;
            Panel.SetZIndex(subscreenBadge, 90);
            view.Children.Add(subscreenBadge);

            cursorLayer = new Canvas();
            cursorLayer.IsHitTestVisible = false;
            Panel.SetZIndex(cursorLayer, 100);
            view.Children.Add(cursorLayer);

            // 断线覆盖层：原位重连，不关窗口（缩放/全屏/位置都保留）。
            reconnectOverlay = new Grid();
            reconnectOverlay.Background = new SolidColorBrush(Color.FromArgb(190, 0, 0, 0));
            reconnectOverlay.Visibility = Visibility.Collapsed;
            StackPanel rbox = new StackPanel();
            rbox.HorizontalAlignment = HorizontalAlignment.Center;
            rbox.VerticalAlignment = VerticalAlignment.Center;
            reconnectText = new TextBlock();
            reconnectText.Foreground = Brushes.White;
            reconnectText.FontSize = 15;
            reconnectText.TextAlignment = TextAlignment.Center;
            reconnectText.Margin = new Thickness(0, 0, 0, 14);
            rbox.Children.Add(reconnectText);
            StackPanel rbtns = new StackPanel();
            rbtns.Orientation = Orientation.Horizontal;
            rbtns.HorizontalAlignment = HorizontalAlignment.Center;
            reconnectRetry = MakeButton("立即重试");
            reconnectRetry.Click += delegate { RetryReconnect(true); };
            reconnectCancelBtn = MakeButton("取消重连");
            reconnectCancelBtn.Click += delegate { RetryReconnect(false); };
            Button rclose = MakeButton("关闭窗口");
            rclose.Click += delegate { Close(); };
            foreach (Button b in new Button[] { reconnectRetry, reconnectCancelBtn, rclose })
            {
                b.Foreground = Brushes.White;
                b.Background = new SolidColorBrush(Color.FromRgb(64, 64, 64));
            }
            rbtns.Children.Add(reconnectRetry);
            rbtns.Children.Add(reconnectCancelBtn);
            rbtns.Children.Add(rclose);
            rbox.Children.Add(rbtns);
            reconnectOverlay.Children.Add(rbox);
            Panel.SetZIndex(reconnectOverlay, 200);
            view.Children.Add(reconnectOverlay);

            extensionCard = new Border();
            extensionCard.Background = new SolidColorBrush(Color.FromArgb(235, 16, 16, 16));
            extensionCard.Visibility = Visibility.Collapsed;
            RefreshChromeState();
            StackPanel extBox = new StackPanel();
            extBox.HorizontalAlignment = HorizontalAlignment.Center;
            extBox.VerticalAlignment = VerticalAlignment.Center;
            extensionText = new TextBlock();
            extensionText.Foreground = Brushes.White;
            extensionText.FontSize = 17;
            extensionText.TextAlignment = TextAlignment.Center;
            extensionText.TextWrapping = TextWrapping.Wrap;
            extensionText.Margin = new Thickness(24, 0, 24, 16);
            extBox.Children.Add(extensionText);
            extensionProgress = new ProgressBar();
            extensionProgress.Width = 260;
            extensionProgress.Height = 4;
            extensionProgress.IsIndeterminate = true;
            extensionProgress.Margin = new Thickness(0, 0, 0, 16);
            extensionProgress.Visibility = Visibility.Collapsed;
            extBox.Children.Add(extensionProgress);
            extensionExit = MakeButton("退出扩展屏");
            extensionExit.Width = 140;
            extensionExit.Height = 34;
            extensionExit.HorizontalAlignment = HorizontalAlignment.Center;
            extensionExit.Click += delegate
            {
                extensionUiUpdating = true;
                extendCheck.IsChecked = false;
                extensionUiUpdating = false;
                StopExtension();
            };
            extBox.Children.Add(extensionExit);
            extensionCard.Child = extBox;
            Panel.SetZIndex(extensionCard, 180);
            view.Children.Add(extensionCard);

            BuildTransferHud();
            cursorImage = new Image();
            cursorImage.Stretch = Stretch.Fill;
            cursorImage.IsHitTestVisible = false;
            RenderOptions.SetBitmapScalingMode(cursorImage, BitmapScalingMode.HighQuality);
            cursorLayer.Children.Add(cursorImage);

            image = new Image();
            image.Stretch = Stretch.Fill;
            image.HorizontalAlignment = HorizontalAlignment.Center;
            image.VerticalAlignment = VerticalAlignment.Center;
            image.Focusable = true;
            image.FocusVisualStyle = null;
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            // 拖文件到远程画面：按落点坐标发到被控端，由它在远端光标位置模拟拖放
            image.AllowDrop = true;
            image.DragOver += delegate(object s, DragEventArgs e)
            {
                e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
                    ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
            image.Drop += delegate(object s, DragEventArgs e)
            {
                if (subscreen || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
                int x, y;
                if (!MapPoint(e.GetPosition(image), out x, out y)) return;
                SendDropped(e.Data.GetData(DataFormats.FileDrop) as string[], x, y);
                e.Handled = true;
            };
            scroll.Content = image;

            // 5.8.0：固定状态栏取消，改成画面上的悬浮状态胶囊。
            // 这两个控件保留但不进可视树——全屏切换等旧代码仍在设置它们的 Visibility，
            // 不挂到树上就自然没有副作用；UpdateStatus 也仍然写 status.Text 作兜底。
            statusBorder = new Border();
            statusBorder.Background = new SolidColorBrush(Color.FromRgb(32, 32, 32));
            statusBorder.Visibility = Visibility.Collapsed;
            status = new TextBlock();
            status.Foreground = Brushes.Gainsboro;
            status.Text = "正在连接…";

            // 画面填满整个窗口（DockPanel 只放 view），chrome 叠在画面之上。
            root.Children.Add(view);
            BuildChrome();

            bitmap = new WriteableBitmap(client.Width, client.Height, 96, 96, PixelFormats.Bgr32, null);
            image.Source = bitmap;
            ApplyMode();
            if (IsLocalHost(client.Host))
            {
                notice = "提示：正在连接本机，画面会出现“窗口套窗口”，属正常现象；连接其他电脑不会这样。";
                noticeUntil = DateTime.Now.AddSeconds(12);
            }

            image.MouseMove += OnMouseMove;
            image.MouseDown += OnMouseDown;
            image.MouseUp += OnMouseUp;
            image.MouseWheel += OnMouseWheel;
            image.MouseEnter += delegate { image.Focus(); UpdateCursorOverlay(); };
            image.MouseLeave += delegate { mouseOverContent = false; UpdateCursorOverlay(); };
            view.SizeChanged += delegate
            {
                if (viewMode == ViewMode.Fit || viewMode == ViewMode.Fill) ApplyMode();
                else UpdateCursorOverlay();
            };
            scroll.ScrollChanged += delegate { UpdateCursorOverlay(); };

            PreviewKeyDown += OnPreviewKeyDown;
            Deactivated += delegate { if (keyboardCaptured) ReleaseKeyboard(); };
            PreviewKeyUp += OnPreviewKeyUp;
            InputMethod.SetIsInputMethodEnabled(view, false);
            InputMethod.SetIsInputMethodEnabled(image, false);

            HookClient(client);
            UpdateCursorBitmap();

            timerFps = 60;
            UpdateQualityButton();

            renderTimer = new DispatcherTimer();
            renderTimer.Interval = TimeSpan.FromMilliseconds(1000.0 / timerFps);
            renderTimer.Tick += RenderTick;
            renderTimer.Start();
            StateChanged += delegate
            {
                if (disposed) return;
                if (WindowState == WindowState.Minimized)
                {
                    renderTimer.Stop();
                    pausedAt = DateTime.Now;
                    client.SetPaused(true);
                }
                else
                {
                    // 扩展屏期间还原窗口只显示退出卡，绝不能恢复看屏流：
                    // 否则会形成 A 看 B、B 看 A 的无限套娃。
                    if (extension != null || extensionStarting)
                    {
                        renderTimer.Stop();
                        client.SetPaused(true);
                        return;
                    }
                    // 长时间暂停后远端可能已经变了很多，恢复时先要一次全量，避免残留。
                    bool longPause = pausedAt != DateTime.MinValue &&
                        (DateTime.Now - pausedAt).TotalSeconds > 10;
                    pausedAt = DateTime.MinValue;
                    client.SetPaused(false);
                    if (longPause)
                    {
                        client.RequestFullRefresh();
                        notice = "已请求刷新画面（长时间暂停后）…";
                        noticeUntil = DateTime.Now.AddSeconds(5);
                    }
                    if (!renderTimer.IsEnabled) renderTimer.Start();
                }
            };

            clipTimer = new DispatcherTimer();
            clipTimer.Interval = TimeSpan.FromSeconds(1);
            clipTimer.Tick += ClipTick;
            clipTimer.Start();

            // 剪贴板通道断线后自动重连：最多 5 次，每次间隔 3 秒；用户取消勾选即停止。
            clipRetryTimer = new DispatcherTimer();
            clipRetryTimer.Interval = TimeSpan.FromSeconds(3);
            clipRetryTimer.Tick += delegate
            {
                clipRetryTimer.Stop();
                if (disposed || !clipboardSync || clipClient != null || clipConnecting) return;
                EnsureClipboardClient();
            };
            try { lastClipSeq = NativeClipboardWpf.GetClipboardSequenceNumber(); }
            catch (Exception) { }

            Loaded += delegate
            {
                image.Focus();
                // 一进来就最大化（与 VNC Viewer 一致）：4K 远端也能铺满屏幕。
                // 用户之后手动还原窗口不做干预。
                if (!fullscreen && WindowState == WindowState.Normal)
                    WindowState = WindowState.Maximized;
                ApplyMode();
            };
            // 显示器缩放率变化（100% ↔ 150%）后，1:1 的 DIP 尺寸要按新比例重算，
            // 否则界面仍写「1:1」但每个远端像素被系统放大 1.5 倍（S12）。
            DpiChanged += delegate(object s, DpiChangedEventArgs e)
            {
                if (disposed) return;
                ApplyMode();
            };
            Closed += delegate
            {
                reconnectCancel = true;   // 让后台重连循环立刻退出
                if (extension != null) { try { extension.Stop(); } catch (Exception) { } extension = null; }
                SetKeepAwake(false);
                CaptureThumbnail();       // 关闭前抓最后一帧做卡片缩略图
                if (clipboardOwner == this) clipboardOwner = null;
                if (keyboardCaptured) ReleaseKeyboard();
                disposed = true;
                renderTimer.Stop();
                clipTimer.Stop();
                if (clipRetryTimer != null) clipRetryTimer.Stop();
                // 5.8.0 修复：这三个也持有委托，不停会让整个窗口（含位图）无法回收。
                if (barHideTimer != null) barHideTimer.Stop();
                if (transferHideTimer != null) transferHideTimer.Stop();
                if (taskbarInfo != null)
                {
                    try { taskbarInfo.ProgressState = TaskbarItemProgressState.None; } catch (Exception) { }
                }
                if (chatWindow != null) { chatWindow.Close(); chatWindow = null; }
                if (chatClient != null) { chatClient.Dispose(); chatClient = null; }
                if (clipClient != null) { clipClient.Dispose(); clipClient = null; }
                client.Dispose();
            };
            lastBytes = client.BytesReceived;
            lastStatTime = DateTime.Now;
            lastStatusTime = DateTime.MinValue;
        }

        /// <summary>
        /// 把当前 client 的事件挂到窗口上。重连成功后用新 client 再挂一次；
        /// 旧 client 会被 Dispose，事件源消失后匿名委托随它一起回收，不需要显式退订。
        /// </summary>
        void HookClient(RfbClient c)
        {
            c.DesktopSizeChanged += delegate(int w, int h)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (disposed || c != client) return;
                    // 尺寸变了：先把已按下的键/按钮释放掉（否则远端会粘住），
                    // 再阻断新输入，直到新尺寸的第一帧真正绘制出来。
                    if (buttonMask != 0)
                    {
                        buttonMask = 0;
                        c.SendPointerImmediate(0, lastX, lastY);
                        image.ReleaseMouseCapture();
                    }
                    if (keyboardCaptured)
                    {
                        ReleaseKeyboard();
                        keyboardCaptured = true;   // 释放是为了发 key-up，捕获状态继续保留
                    }
                    if (subscreen)
                    {
                        // RfbClient 已按新桌面夹紧请求区域；同步给渲染用的区域并重画。
                        keyboardCaptured = false;
                        subX = c.ViewX;
                        subY = c.ViewY;
                        subW = c.ViewW;
                        subH = c.ViewH;
                        remotePointerValid = false;
                        RecreateBitmap();
                        ApplyMode();
                        return;
                    }
                    RecreateBitmap();

                    int seq = c.SizeSeq;
                    if (seq != appliedSeq)
                    {
                        inputBlocked = true;
                        blockedSeq = seq;
                        inputBlockedUntil = DateTime.Now.AddSeconds(3);
                        notice = "画面尺寸变化，等待新画面就绪…";
                        noticeUntil = inputBlockedUntil;
                    }
                    else
                    {
                        inputBlocked = false;
                    }
                });
            };
            c.ClipboardReceived += delegate(string text)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (c != client) return;
                    if (clipClient != null && clipClient.IsConnected) return;
                    SetLocalClipboard(text);
                });
            };
            c.CursorChanged += delegate
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (c != client) return;
                    UpdateCursorBitmap();
                });
            };
            c.PointerPosChanged += delegate(int px, int py)
            {
                if (c != client) return;
                // PointerPos 可能很密：只保留最新坐标，UI 线程合并成一次绘制。
                remotePointerX = px;
                remotePointerY = py;
                remotePointerValid = true;
                if (Interlocked.Exchange(ref pointerUiPending, 1) != 0) return;
                Dispatcher.BeginInvoke((Action)delegate
                {
                    Interlocked.Exchange(ref pointerUiPending, 0);
                    if (disposed || c != client) return;
                    UpdateCursorOverlay();
                });
            };
            c.Disconnected += delegate(string msg)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (disposed || c != client) return;
                    StartReconnect(msg);
                });
            };
            c.Status += delegate(string msg)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (c != client) return;
                    notice = msg;
                    noticeUntil = DateTime.Now.AddSeconds(4);
                });
            };
            // 只有"真的覆盖了 10% 以上像素"才算刷新完成：光标/心跳不算。
            c.RefreshCompleted += delegate
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (c != client) return;
                    notice = "画面已更新";
                    noticeUntil = DateTime.Now.AddSeconds(2);
                });
            };
            // 帧事件驱动：到达时若已过当前帧率预算就立刻画，避免干等下一次定时器；
            // 未到预算则交给定时器，保持 30/60/自适应上限不变。
            c.FrameUpdated += delegate
            {
                if (c != client) return;
                if (Interlocked.Exchange(ref frameUiPending, 1) != 0) return;
                Dispatcher.BeginInvoke(DispatcherPriority.Render, (Action)delegate
                {
                    Interlocked.Exchange(ref frameUiPending, 0);
                    if (disposed || c != client) return;
                    long budget = Stopwatch.Frequency / Math.Max(1, timerFps);
                    if (Stopwatch.GetTimestamp() - lastRenderTicks < budget) return;
                    RenderTick(null, null);
                });
            };
        }

        /// <summary>断线不关窗：显示覆盖层并在后台重连，保留缩放/全屏/位置。</summary>
        void StartReconnect(string reason)
        {
            // 已有重连在跑就不再起第二个；手动重试路径会先把 reconnecting 置 false。
            if (disposed || reconnecting) return;
            // 扩展屏依赖这条连接；断开时立即停流、销毁虚拟屏，避免窗口掉进黑洞。
            if (extension != null || extensionStarting) StopExtension();
            reconnecting = true;
            reconnectCancel = false;
            // 代际号：取消后立刻重试时，旧线程睡醒会发现 gen 变了并退出，不会并发重连。
            int gen = ++reconnectGen;
            if (buttonMask != 0)
            {
                buttonMask = 0;
                try { client.SendPointerImmediate(0, lastX, lastY); } catch (Exception) { }
                image.ReleaseMouseCapture();
            }
            if (keyboardCaptured) ReleaseKeyboard();

            reconnectText.Text = "连接已断开（" + reason + "）\n正在重连…";
            reconnectRetry.IsEnabled = false;
            reconnectCancelBtn.IsEnabled = true;
            reconnectOverlay.Visibility = Visibility.Visible;
            Task.Run(delegate { ReconnectLoop(gen); });
        }

        void ReconnectLoop(int gen)
        {
            int[] fast = new int[] { 1000, 2000, 3000, 5000 };
            int attempt = 0;
            DateTime deadline = DateTime.Now.AddMinutes(3);   // 覆盖加域重启 60–120 秒
            string lastError = "";
            while (gen == reconnectGen && !reconnectCancel && !disposed && DateTime.Now < deadline)
            {
                int delay = attempt < fast.Length ? fast[attempt] : 10000;
                attempt++;
                int secs = Math.Max(1, delay / 1000);
                SetReconnectText("第 " + attempt + " 次重连，等待 " + secs + " 秒…\n可随时取消");
                Thread.Sleep(delay);
                if (gen != reconnectGen || reconnectCancel || disposed) return;
                SetReconnectText("正在重连（第 " + attempt + " 次）…");
                RfbClient c = null;
                try { c = RfbConnector.Connect(connectHost, connectPort, connectPassword, this, connectPlain); }
                catch (Exception e) { lastError = e.Message; }
                if (c != null)
                {
                    RfbClient ready = c;
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        // 旧代际的连接不能挂到新一次重连上
                        if (gen != reconnectGen) { try { ready.Dispose(); } catch (Exception) { } return; }
                        AttachClient(ready);
                    });
                    return;
                }
                if (!string.IsNullOrEmpty(lastError))
                    SetReconnectText("重连失败：" + lastError + "\n继续尝试…");
            }
            if (gen != reconnectGen) return;   // 已被新一次重连接管，不再动 UI
            Dispatcher.BeginInvoke((Action)delegate
            {
                if (disposed) return;
                bool cancelled = reconnectCancel;
                reconnecting = false;
                reconnectRetry.IsEnabled = true;
                reconnectCancelBtn.IsEnabled = false;
                reconnectText.Text = cancelled
                    ? "已取消重连。\n可点「立即重试」或关闭窗口。"
                    : "重连超时（3 分钟）。\n可点「立即重试」，或检查被控端是否已启动协助。";
            });
        }

        void SetReconnectText(string text)
        {
            Dispatcher.BeginInvoke((Action)delegate
            {
                if (disposed) return;
                reconnectText.Text = text;
                reconnectOverlay.Visibility = Visibility.Visible;
            });
        }

        void RetryReconnect(bool retry)
        {
            if (disposed) return;
            reconnectCancel = true;
            reconnecting = false;
            if (!retry)
            {
                reconnectText.Text = "已取消重连。\n可点「立即重试」或关闭窗口。";
                reconnectRetry.IsEnabled = true;
                reconnectCancelBtn.IsEnabled = false;
                return;
            }
            StartReconnect("手动重试");
        }

        /// <summary>重连成功：替换 client，重建位图与事件，辅助通道按原勾选状态重建。</summary>
        void AttachClient(RfbClient c)
        {
            if (disposed || reconnectCancel) { c.Dispose(); return; }
            RfbClient old = client;
            client = c;
            try { old.Dispose(); } catch (Exception) { }

            if (clipClient != null) { try { clipClient.Dispose(); } catch (Exception) { } clipClient = null; }
            if (chatWindow != null) { try { chatWindow.Close(); } catch (Exception) { } chatWindow = null; }
            if (chatClient != null) { try { chatClient.Dispose(); } catch (Exception) { } chatClient = null; }

            HookClient(c);
            if (subscreen)
            {
                // 断线前在副屏只读：新连接继续只请求原区域（可能已被新桌面尺寸夹紧）。
                c.SetViewRect(subX, subY, subW, subH);
                int nx = c.ViewX;
                int ny = c.ViewY;
                int nw = c.ViewW;
                int nh = c.ViewH;
                // 原副屏在新桌面里被夹成一条（双屏变单屏的典型结果）：
                // 退出只读、恢复整屏并提示重选，不能保留 1 像素列（S4）。
                long oldArea = (long)subW * subH;
                long newArea = (long)nw * nh;
                if (nw < 32 || nh < 32 || (oldArea > 0 && newArea * 10 < oldArea))
                {
                    subscreen = false;
                    subscreenBadge.Visibility = Visibility.Collapsed;
                    try { c.ResetViewRect(); } catch (Exception) { }
                    subX = 0;
                    subY = 0;
                    subW = c.Width;
                    subH = c.Height;
                    remotePointerValid = false;
                    keyboardCaptured = true;
                    UpdateSubscreenUi();
                    UpdateTitle();
                    RefreshChromeState();
                    notice = "原副屏区域已不存在（桌面尺寸变化），已恢复整屏；可重新选择副屏";
                    noticeUntil = DateTime.Now.AddSeconds(10);
                }
                else
                {
                    subX = nx;
                    subY = ny;
                    subW = nw;
                    subH = nh;
                    remotePointerValid = false;
                }
            }
            RecreateBitmap();
            downKeys.Clear();
            buttonMask = 0;
            keyboardCaptured = !subscreen;
            ApplyMode();
            appliedSeq = 0;
            blockedSeq = 0;
            inputBlocked = false;
            reconnecting = false;
            reconnectCancel = false;
            lastBytes = client.BytesReceived;
            lastStatTime = DateTime.Now;
            reconnectOverlay.Visibility = Visibility.Collapsed;
            notice = "已重新连接";
            noticeUntil = DateTime.Now.AddSeconds(3);
            if (clipboardSync) EnsureClipboardClient();
            if (!renderTimer.IsEnabled) renderTimer.Start();
            image.Focus();
        }

        /// <summary>快捷按钮的下拉/右键菜单：执行 / 设置 / 清空。</summary>
        void ShowQuickMenu(Button owner, int n)
        {
            string cfg = ViewerSettings.ReadValue("quick" + n);
            ContextMenu menu = new ContextMenu();
            if (!string.IsNullOrEmpty(cfg))
            {
                MenuItem run = new MenuItem();
                run.Header = "执行";
                run.Click += delegate { RunQuick(n); };
                menu.Items.Add(run);
            }
            MenuItem edit = new MenuItem();
            edit.Header = "设置…";
            edit.Click += delegate { EditQuick(n); };
            menu.Items.Add(edit);
            if (!string.IsNullOrEmpty(cfg))
            {
                MenuItem clear = new MenuItem();
                clear.Header = "初始化（清空）";
                clear.Click += delegate
                {
                    ViewerSettings.WriteValue("quick" + n, "");
                    RefreshQuickButtons();
                    notice = "快捷按钮 " + n + " 已清空";
                    noticeUntil = DateTime.Now.AddSeconds(4);
                };
                menu.Items.Add(clear);
            }
            menu.PlacementTarget = owner;
            menu.IsOpen = true;
        }

        void RunQuick(int n)
        {
            // 副屏只读的承诺是"只看不操作"：快捷启动会改对方桌面，执行入口也必须拦住（S10）。
            if (subscreen)
            {
                notice = "副屏只读模式不能操作对方桌面；退出只读后再试";
                noticeUntil = DateTime.Now.AddSeconds(5);
                return;
            }
            string cfg = ViewerSettings.ReadValue("quick" + n);
            if (string.IsNullOrEmpty(cfg)) { EditQuick(n); return; }
            string[] p = cfg.Split('|');
            if (p.Length < 3) { EditQuick(n); return; }
            byte kind;
            if (!byte.TryParse(p[0], out kind)) kind = 0;
            SendShell(kind, p[2]);
        }

        void EditQuick(int n)
        {
            string key = "quick" + n;
            string cfg = QuickActionDialog.Ask(this, ViewerSettings.ReadValue(key));
            if (cfg == null) return;
            ViewerSettings.WriteValue(key, cfg);
            RefreshQuickButtons();
        }

        void RefreshQuickButtons()
        {
            SetQuickText(btnQuick1, "quick1");
            SetQuickText(btnQuick2, "quick2");
            RefreshQuickToolButtons();
        }

        void SetQuickText(Button b, string key)
        {
            if (b == null) return;
            string cfg = ViewerSettings.ReadValue(key);
            if (string.IsNullOrEmpty(cfg)) { b.Content = "快捷按钮：未设置"; b.ToolTip = "左键设置，右键编辑"; return; }
            string[] p = cfg.Split('|');
            string name = p.Length >= 2 && p[1].Length > 0 ? p[1] : "快捷";
            b.Content = "快捷：" + name;
            b.ToolTip = p.Length >= 3 ? p[2] : "";
        }

        /// <summary>静默建连（不弹聊天窗）后让远端打开浏览器/资源管理器。</summary>
        void SendShell(byte kind, string target)
        {
            notice = "正在远端打开…";
            noticeUntil = DateTime.Now.AddSeconds(4);
            Task.Run(delegate
            {
                ChatClient cc = chatClient;
                if (cc == null)
                {
                    try { cc = ChatClient.Connect(client.Host, client.Port, client.Password); }
                    catch (Exception e)
                    {
                        Dispatcher.BeginInvoke((Action)delegate
                        {
                            notice = "打开失败：" + e.Message;
                            noticeUntil = DateTime.Now.AddSeconds(8);
                        });
                        return;
                    }
                    ChatClient created = cc;
                    Dispatcher.BeginInvoke((Action)delegate { AttachChatClient(created); });
                }
                cc.SendShellOpen(kind, target);
            });
        }

        int pullIdSeq;

        /// <summary>同步向被控端要一段文件数据（虚拟拖放的 IStream 在 OLE 线程调用）。</summary>
        byte[] PullBlock(string path, long offset, int len)
        {
            ChatClient cc = chatClient;
            if (cc == null || len <= 0) return new byte[0];
            int id = System.Threading.Interlocked.Increment(ref pullIdSeq);
            using (System.Threading.ManualResetEventSlim ev =
                new System.Threading.ManualResetEventSlim(false))
            {
                byte[] result = null;
                Action<int, long, byte[]> handler = delegate(int rid, long off, byte[] data)
                {
                    if (rid != id) return;
                    result = data;
                    ev.Set();
                };
                cc.FileBlock += handler;
                try
                {
                    cc.SendFileRead(id, offset, len, path);
                    ev.Wait(15000);
                }
                finally { cc.FileBlock -= handler; }
                return result ?? new byte[0];
            }
        }

        /// <summary>拖出画面时静默建连并请求远端探测（不弹聊天窗）。</summary>
        void ProbeDragOut()
        {
            Task.Run(delegate
            {
                ChatClient cc = chatClient;
                if (cc == null)
                {
                    try { cc = ChatClient.Connect(client.Host, client.Port, client.Password); }
                    catch (Exception) { return; }
                    ChatClient created = cc;
                    // 必须同步挂好事件再探测：BeginInvoke 是异步的，
                    // 首次连接时探测回包可能早于订阅而丢失。
                    Dispatcher.Invoke((Action)delegate { AttachChatClient(created); });
                }
                cc.SendDragOutProbe();
            });
        }

        void ShowTopBar()
        {
            if (topBar.Visibility != Visibility.Visible) topBar.Visibility = Visibility.Visible;
            if (barHideTimer != null) barHideTimer.Stop();
            SetToolbarHandleVisible(false);
            HideCoach();
        }

        void ScheduleBarHide()
        {
            if (barHideTimer == null) return;
            barHideTimer.Stop();
            barHideTimer.Start();
        }

        static Button MakeButton(string text)
        {
            Button b = new Button();
            b.Content = text;
            b.Padding = new Thickness(10, 4, 10, 4);
            b.Margin = new Thickness(6, 4, 0, 4);
            // 最小宽度：窗口窄时按钮不被压扁，靠横向滚动看右侧按钮
            b.MinWidth = 56;
            b.Focusable = false;
            return b;
        }

        // 副屏只读时画面只包含请求区域；普通模式始终是整屏。
        int VisibleX { get { return subscreen ? subX : 0; } }
        int VisibleY { get { return subscreen ? subY : 0; } }
        int VisibleW { get { return subscreen ? subW : client.Width; } }
        int VisibleH { get { return subscreen ? subH : client.Height; } }

        void RecreateBitmap()
        {
            Framebuffer fb = client.Framebuffer;
            if (fb == null) return;
            int vx = VisibleX;
            int vy = VisibleY;
            int vw = VisibleW;
            int vh = VisibleH;
            if (vw <= 0 || vh <= 0) return;
            lock (fb.Sync)
            {
                if (bitmap != null && bitmap.PixelWidth == vw && bitmap.PixelHeight == vh &&
                    bitmapViewX == vx && bitmapViewY == vy) return;
                bitmap = new WriteableBitmap(vw, vh, 96, 96, PixelFormats.Bgr32, null);
                bitmapViewX = vx;
                bitmapViewY = vy;
                image.Source = bitmap;
            }
            ApplyMode();
        }

        static readonly double[] ZoomSteps = { 0.25, 0.33, 0.5, 0.67, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0, 2.5, 3.0, 3.5, 4.0 };

        void ApplyMode()
        {
            if (image.Source == null || VisibleW <= 0 || VisibleH <= 0) return;
            int viewPxW = VisibleW;
            int viewPxH = VisibleH;

            // 这里的 s 是"物理像素比"：1.0 表示远端的 1 个像素正好落在屏幕 1 个物理像素上。
            // WPF 的 Width/Height 是设备无关像素(DIP)，高 DPI(125%/150%) 下必须除以缩放比，
            // 否则 1:1 也会被系统放大 1.25/1.5 倍再插值 → 整屏发虚。
            double dpi = 1.0;
            try { dpi = VisualTreeHelper.GetDpi(this).DpiScaleX; } catch (Exception) { }
            if (dpi <= 0) dpi = 1.0;

            double s;
            if (viewMode == ViewMode.Fit)
            {
                double vw = scroll.ActualWidth > 0 ? scroll.ActualWidth : view.ActualWidth;
                double vh = scroll.ActualHeight > 0 ? scroll.ActualHeight : view.ActualHeight;
                if (vw <= 0 || vh <= 0) return;
                double pw = vw * dpi, ph = vh * dpi;
                double byWidth = pw / viewPxW;
                double byHeight = ph / viewPxH;
                bool fitHeight = byHeight <= 1.0 && viewPxW * byHeight > pw + 0.5;
                if (fitHeight)
                {
                    // 横向滚动条会占掉视口底部高度；不扣掉的话画面高度会超出、底部被裁。
                    double bar = SystemParameters.HorizontalScrollBarHeight;
                    if (bar <= 0) bar = 17;
                    bar *= dpi;
                    s = Math.Max(0.01, (ph - bar) / viewPxH);
                }
                else
                {
                    s = Math.Min(byWidth, byHeight);
                }
                // 适应窗口只缩不放：放大同样是插值，只会更糊。
                s = Math.Min(s, 1.0);
                // 双屏/超宽远端：适应高度后左右仍超出视口，启用横向滚动，默认停在最左侧。
                scroll.HorizontalScrollBarVisibility = fitHeight
                    ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
                scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
                scroll.HorizontalContentAlignment = fitHeight ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            }
            else if (viewMode == ViewMode.Fill)
            {
                scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
                scroll.HorizontalContentAlignment = HorizontalAlignment.Center;
                double vw = scroll.ActualWidth > 0 ? scroll.ActualWidth : view.ActualWidth;
                double vh = scroll.ActualHeight > 0 ? scroll.ActualHeight : view.ActualHeight;
                if (vw <= 0 || vh <= 0) return;
                double pw = vw * dpi, ph = vh * dpi;
                s = Math.Max(pw / viewPxW, ph / viewPxH);
            }
            else
            {
                scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
                scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                scroll.HorizontalContentAlignment = HorizontalAlignment.Center;
                s = viewMode == ViewMode.Actual ? 1.0 : zoom;
            }

            // 差 1~3% 的缩放毫无意义，却让整屏文字都被重采样：直接吸附到 1:1。
            // 适应模式不能吸附：0.98 吸附成 1.0 会让画面比视口大，垂直方向被裁掉。
            if (viewMode != ViewMode.Fit && s > 0.97 && s < 1.03) s = 1.0;

            effectiveScale = s;
            image.Width = Math.Max(1, viewPxW * s / dpi);
            image.Height = Math.Max(1, viewPxH * s / dpi);

            // 1:1 用最近邻（像素完美、文字锐利）；其余比例用高质量平滑，避免锯齿。
            RenderOptions.SetBitmapScalingMode(image,
                s >= 0.999 && s <= 1.001 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);

            // 全屏 1:1 时，横向滚动条会吃掉 17px 高度，把"刚好一屏高"的内容多逼出一条纵向滚动条。
            // 这里在"去掉横向条后仍放得下"的情况下禁用纵向条，只保留横向（条本身盖住底部任务栏一条）。
            if (fullscreen && viewMode == ViewMode.Actual && scroll.ActualHeight > 0)
            {
                double barH = SystemParameters.HorizontalScrollBarHeight;
                if (barH <= 0) barH = 17;
                if (image.Height <= scroll.ActualHeight + barH + 2)
                    scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            }

            if (!zoomText.IsKeyboardFocusWithin)
                zoomText.Text = ((int)Math.Round(s * 100)) + "%";
            UpdateCursorOverlay();
        }

        void SetMode(ViewMode m)
        {
            viewMode = m;
            ApplyMode();
            if (m == ViewMode.Fit)
            {
                // 双屏等超宽远端在适应高度后需要横向滚动；进入适应时从最左侧开始。
                try { scroll.ScrollToHorizontalOffset(0); } catch (Exception) { }
            }
            notice = m == ViewMode.Fit ? "适应窗口" : m == ViewMode.Fill ? "填充窗口（裁剪边缘）" : "原始大小（1:1）";
            noticeUntil = DateTime.Now.AddSeconds(3);
            image.Focus();
        }

        void OnZoomTextKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                CommitZoomText();
                image.Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                zoomText.Text = ((int)Math.Round(effectiveScale * 100)) + "%";
                image.Focus();
                e.Handled = true;
            }
        }

        void CommitZoomText()
        {
            if (zoomText == null) return;
            string t = (zoomText.Text ?? "").Trim();
            if (t.EndsWith("%", StringComparison.Ordinal)) t = t.Substring(0, t.Length - 1).Trim();
            double pct;
            if (!double.TryParse(t, out pct) || pct < 25 || pct > 400)
            {
                zoomText.Text = ((int)Math.Round(effectiveScale * 100)) + "%";
                return;
            }
            zoom = Math.Round(pct) / 100.0;
            viewMode = ViewMode.Zoom;
            ApplyMode();
            notice = string.Format("缩放 {0:F0}%", zoom * 100);
            noticeUntil = DateTime.Now.AddSeconds(2);
        }

        void ZoomStep(int direction)
        {
            double cur = viewMode == ViewMode.Zoom ? zoom : effectiveScale;
            double target;
            if (direction > 0)
            {
                target = 4.0;
                foreach (double s in ZoomSteps) if (s > cur + 0.001) { target = s; break; }
            }
            else
            {
                target = 0.25;
                for (int i = ZoomSteps.Length - 1; i >= 0; i--) if (ZoomSteps[i] < cur - 0.001) { target = ZoomSteps[i]; break; }
            }
            zoom = target;
            viewMode = ViewMode.Zoom;
            ApplyMode();
            notice = string.Format("缩放 {0:F0}%（Ctrl+滚轮 可调）", zoom * 100);
            noticeUntil = DateTime.Now.AddSeconds(2);
            image.Focus();
        }

        void RenderTick(object sender, EventArgs e)
        {
            if (!client.IsConnected) return;
            client.PollAutoQuality();
            Framebuffer fb = client.Framebuffer;
            if (fb == null) return;
            RecreateBitmap();
            renderWatch.Reset();
            renderWatch.Start();
            int rendered = 0;
            lock (fb.Sync)
            {
                List<Int32Rect> rects = fb.TakeDirty();
                if (rects.Count > 0)
                {
                    int vx = VisibleX;
                    int vy = VisibleY;
                    int vw = VisibleW;
                    int vh = VisibleH;
                    if (vw > 0 && vh > 0 && bitmap.PixelWidth == vw && bitmap.PixelHeight == vh)
                    {
                        bitmap.Lock();
                        try
                        {
                            foreach (Int32Rect r in rects)
                            {
                                if (r.Width <= 0 || r.Height <= 0) continue;
                                // 只把请求区域和脏区相交的部分画进位图；副屏模式下原点要减去区域左上角。
                                int x0 = Math.Max(r.X, vx);
                                int y0 = Math.Max(r.Y, vy);
                                int x1 = Math.Min(r.X + r.Width, vx + vw);
                                int y1 = Math.Min(r.Y + r.Height, vy + vh);
                                if (x1 <= x0 || y1 <= y0) continue;
                                Int32Rect src = new Int32Rect(x0, y0, x1 - x0, y1 - y0);
                                Int32Rect dst = new Int32Rect(x0 - vx, y0 - vy,
                                    src.Width, src.Height);
                                bitmap.WritePixels(src, fb.DisplayPixels, fb.Width * 4, dst.X, dst.Y);
                                bitmap.AddDirtyRect(dst);
                                rendered++;
                            }
                        }
                        finally { bitmap.Unlock(); }
                    }
                }
            }
            renderWatch.Stop();
            // 只有"对应尺寸的那一帧真的画了像素"（rendered>0，光标不算）才恢复输入。
            // 尺寸刚变时 Framebuffer 还是全零：先渲染到的黑缓冲不算就绪（S5）。
            if (rendered > 0 && !client.SizePixelsPending)
            {
                appliedSeq = client.SizeSeq;
                // 用 >= 而不是 ==：连续切两次分辨率时，可能先画出更新的那一帧，
                // 严格相等会让旧的阻断永远等不到"相等"从而卡满 5 秒。
                if (inputBlocked && appliedSeq >= blockedSeq)
                {
                    inputBlocked = false;
                    notice = "画面已就绪";
                    noticeUntil = DateTime.Now.AddSeconds(2);
                }
            }
            if (inputBlocked && DateTime.Now > inputBlockedUntil)
            {
                inputBlocked = false;
                // 锁屏/切换安全桌面时服务端可能没有主动发帧，主动要一次全量。
                try { client.RequestFullRefresh(); } catch (Exception) { }
                SetNotice("画面未就绪，已请求刷新；可点「刷新画面」或重连", 6,
                    "刷新画面", delegate { try { client.RequestFullRefresh(); } catch (Exception) { } });
            }
            if (dropPending && DateTime.Now > dropPendingUntil)
            {
                // 远端目标弹了确认框或拖放卡住：不能一直锁着键鼠
                dropPending = false;
                notice = "远端放置超时，已恢复输入";
                noticeUntil = DateTime.Now.AddSeconds(4);
                if (dragSendActive && dragSendWaitDrop && !dragDropTimedOut)
                {
                    // 只是“恢复输入”的超时，不代表文件发送失败：
                    // 发送还没完成就继续显示进度；已完成则收尾。
                    dragDropTimedOut = true;
                    if (dragSendFinishedItems >= dragSendTotalItems)
                    {
                        dragSendActive = false;
                        ShowTransfer("远端放置超时", 100, false);
                        HideTransferSoon(5000);
                    }
                }
            }
            // 反向拉取超时按"持续无进展"计算：每次进度事件都会顺延 pullDeadline（F8）。
            if (dragPullWanted > 0)
            {
                // 进度事件只有 1% 粒度，慢链路上大文件可能几十秒才跳一次；
                // 直接看接收字节数，只要还在增长就不算卡死。
                ChatClient pullClient = chatClient;
                if (pullClient != null)
                {
                    long recvBytes = pullClient.ReceivedFileBytes;
                    if (recvBytes != pullLastRecvBytes)
                    {
                        pullLastRecvBytes = recvBytes;
                        pullDeadline = DateTime.Now.AddSeconds(30);
                    }
                }
            }
            if (dragPullWanted > 0 && pullDeadline != DateTime.MinValue && DateTime.Now > pullDeadline)
            {
                int want = dragPullWanted;
                int got = dragPullGot;
                dragPullWanted = 0;
                dragPullPaths.Clear();
                pullDeadline = DateTime.MinValue;
                pullCurrentName = "";
                pullExpectedNames.Clear();
                pullExpectedSizes.Clear();
                pullExpectedZipPrefixes.Clear();
                notice = "拉取超时：" + got + "/" + want + " 项已到（可重试或改用聊天窗）";
                noticeUntil = DateTime.Now.AddSeconds(10);
                ShowTransfer("拉取超时：" + got + "/" + want + " 项已到",
                    want > 0 ? got * 100.0 / want : 0, false);
                HideTransferSoon(5000);
            }
            perfTicks++;
            if (rendered > 0)
            {
                // 只有"真的画了像素"才算有效帧；空转的定时器触发不再虚增 fps。
                lastRenderTicks = Stopwatch.GetTimestamp();
                perfFrames++;
                perfRects += rendered;
                perfRenderMs += renderWatch.Elapsed.TotalMilliseconds;
                perfDecodeMs += client.LastDecodeMs;
                long ts = client.LastFrameTimestamp;
                if (ts > 0)
                    perfUiWaitMs += (Stopwatch.GetTimestamp() - ts) * 1000.0 / Stopwatch.Frequency;
            }
            AdaptFps(renderWatch.Elapsed.TotalMilliseconds);
            UpdateStatus();
            ReportPerf();
        }

        /// <summary>自适应：渲染耗时远低于预算就提到 60，接近预算就退回 30（平滑值天然带滞后）。</summary>
        void AdaptFps(double ms)
        {
            renderAvgMs = renderAvgMs <= 0 ? ms : renderAvgMs * 0.8 + ms * 0.2;
            double budget = 1000.0 / Math.Max(1, timerFps);
            if (timerFps < 60 && renderAvgMs < budget * 0.35)
            {
                timerFps = 60;
                ApplyFpsInterval();
            }
            else if (timerFps > 30 && renderAvgMs > budget * 0.75)
            {
                timerFps = 30;
                ApplyFpsInterval();
            }
        }

        void ApplyFpsInterval()
        {
            if (renderTimer == null) return;
            double ms = 1000.0 / Math.Max(1, timerFps);
            if (Math.Abs(renderTimer.Interval.TotalMilliseconds - ms) > 0.5)
                renderTimer.Interval = TimeSpan.FromMilliseconds(ms);
        }

        void CycleQuality()
        {
            // 两档：高清（无损）/ 流畅（Tight JPEG），点击立即下发 SetEncodings，无需重连。
            int cur = ViewerSettings.JpegQualityLevelFor(hostAddress);
            bool smooth = cur >= 0;
            int next = smooth ? -1 : 7;
            HostPrefs.WriteQuality(hostAddress, next < 0 ? "lossless" : "medium");
            if (client != null)
            {
                client.AutoQuality = next >= 0;
                client.SetQualityLevel(next);
            }
            UpdateQualityButton();
            notice = next < 0
                ? "画质：高清（始终无损，已即时生效）"
                : "画质：流畅（拖动自动 JPEG，停手 1 秒补无损，已即时生效）";
            noticeUntil = DateTime.Now.AddSeconds(3);
            image.Focus();
        }

        void UpdateQualityButton()
        {
            if (btnQuality == null) return;
            bool smooth = ViewerSettings.JpegQualityLevelFor(hostAddress) >= 0;
            btnQuality.Content = "画质：" + (smooth ? "流畅" : "高清");
            btnQuality.ToolTip = smooth
                ? "当前流畅：拖动/大面积变化自动 JPEG，停手 1 秒回无损并整屏补清；点击切到始终高清"
                : "当前高清：始终无损 Tight；点击切到流畅（动态 JPEG，拖动更顺）";
        }

        /// <summary>每 5 秒写一条性能日志：帧率、每帧矩形数、渲染耗时、CPU 占比。</summary>
        void ReportPerf()
        {
            DateTime now = DateTime.Now;
            double sec = (now - perfStart).TotalSeconds;
            if (sec < 5) return;
            TimeSpan cpu = Process.GetCurrentProcess().TotalProcessorTime;
            double cpuPct = 100.0 * (cpu - perfCpuStart).TotalMilliseconds /
                (sec * 1000.0 * Math.Max(1, Environment.ProcessorCount));
            // ticks = 定时器次数，fps = 真正有新像素的帧率；decode 是读+解码，uiwait 是帧到达后等绘制的时间。
            // reqframe = 请求发出→帧到达（含服务端等待画面变化），用于判断提前请求值不值得做。
            string lat = client.TakeLatencyStats();
            Log.Write(string.Format(
                "perf ticks={0} frames={1} fps={2:F1} rects/frame={3:F1} render={4:F2}ms decode={5:F2}ms uiwait={6:F1}ms cpu={7:F1}% kbps={8:F1} {9}",
                perfTicks,
                perfFrames,
                perfFrames / sec,
                perfRects / (double)Math.Max(1, perfFrames),
                perfRenderMs / Math.Max(1, perfFrames),
                perfDecodeMs / Math.Max(1, perfFrames),
                perfUiWaitMs / Math.Max(1, perfFrames),
                cpuPct,
                lastKbps,
                lat ?? "reqframe n/a"));
            perfFpsShown = perfFrames / Math.Max(0.001, sec);
            perfStart = now;
            perfCpuStart = cpu;
            perfFrames = 0;
            perfTicks = 0;
            perfRects = 0;
            perfRenderMs = 0;
            perfDecodeMs = 0;
            perfUiWaitMs = 0;
        }

        void UpdateStatus()
        {
            DateTime t = DateTime.Now;
            // 提示改到顶部消息区后，胶囊只显示连接指标，不再被提示顶掉；
            // 但仍按 1Hz 节流，避免画面静止时每秒重排 30 次文本。
            if ((t - lastStatusTime).TotalMilliseconds < 1000)
            {
                // 提示的显示/隐藏要跟得上（它可能只有 2 秒），单独轻量刷新一次。
                if (notice != null && t < noticeUntil) RefreshChromeState();
                return;
            }
            lastStatusTime = t;
            long now = client.BytesReceived;
            double sec = (t - lastStatTime).TotalSeconds;
            if (sec >= 1)
            {
                lastKbps = (now - lastBytes) / 1024.0 / sec;
                lastBytes = now;
                lastStatTime = t;
            }
            string modeText;
            switch (viewMode)
            {
                case ViewMode.Fit: modeText = string.Format("适应窗口 {0:F0}%", effectiveScale * 100); break;
                case ViewMode.Fill: modeText = string.Format("填充窗口 {0:F0}%", effectiveScale * 100); break;
                case ViewMode.Actual: modeText = "原始大小 1:1"; break;
                default: modeText = string.Format("缩放 {0:F0}%", zoom * 100); break;
            }
            // 非 1:1 都是重采样，缩小越多越糊；提示用户点「1:1」看原始清晰度。
            if (viewMode != ViewMode.Actual && effectiveScale < 0.95)
                modeText += "（点「1:1」更清晰）";
            string text;
            if (subscreen)
            {
                text = string.Format(
                    "副屏只读（不发送键鼠） | 区域 {0},{1} {2} x {3} | {4} | {5:F0} KB/s | {6}",
                    subX, subY, subW, subH, client.EncodingSummary, lastKbps, modeText);
            }
            else
            {
                text = string.Format("TLS 已加密 | {0} x {1} | {2} | {3:F0} KB/s | {4} | {5}",
                    client.Width, client.Height, client.EncodingSummary, lastKbps,
                    keyboardCaptured ? "键盘已捕获" : "键盘已释放（点击画面重新捕获）",
                    modeText);
            }
            if (text != lastStatusText) { lastStatusText = text; status.Text = text; }
            RefreshChromeState();
        }

        bool MapPoint(Point p, out int x, out int y)
        {
            x = 0;
            y = 0;
            double elW = image.ActualWidth;
            double elH = image.ActualHeight;
            if (elW <= 0 || elH <= 0 || client.Width <= 0 || client.Height <= 0) return false;
            double px = p.X * client.Width / elW;
            double py = p.Y * client.Height / elH;
            if (px < 0 || py < 0 || px >= client.Width || py >= client.Height) return false;
            x = (int)px;
            y = (int)py;
            return true;
        }

        /// <summary>把窗口坐标夹到画面边缘：拖拽出视口时远端光标仍要跟着走，而不是停在原地。</summary>
        void ClampPoint(Point p, out int x, out int y)
        {
            x = 0;
            y = 0;
            double elW = image.ActualWidth;
            double elH = image.ActualHeight;
            if (elW <= 0 || elH <= 0 || client.Width <= 0 || client.Height <= 0) return;
            double px = p.X * client.Width / elW;
            double py = p.Y * client.Height / elH;
            if (px < 0) px = 0;
            else if (px > client.Width - 1) px = client.Width - 1;
            if (py < 0) py = 0;
            else if (py > client.Height - 1) py = client.Height - 1;
            x = (int)px;
            y = (int)py;
        }

        /// <summary>
        /// 扩展屏期间普通看屏流已暂停，画面只是最后一帧的定格：
        /// 窗口从任务栏还原后仍不能把点击/滚轮/按键发给远端（S3），否则是在"看不见当前桌面"的状态下误操作。
        /// </summary>
        bool ExtensionActive { get { return extension != null || extensionStarting; } }

        void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (subscreen) return;   // 副屏只读：不向主机发送任何鼠标移动
            if (ExtensionActive) return;
            if (inputBlocked || dropPending) return;
            Point p = e.GetPosition(image);
            int x, y;
            if (!MapPoint(p, out x, out y))
            {
                mouseOverContent = false;
                if (buttonMask != 0)
                {
                    // 拖出画面：本次手势只探测一次。反复探测会反复接管远端拖放，
                    // 源端光标在"禁止"与正常之间闪烁（鼠标若隐若现）。
                    if (!dragProbed)
                    {
                        dragProbed = true;
                        ProbeDragOut();
                    }
                    // 按下状态拖出画面：夹到边缘继续上报，避免远端光标/拖拽在原地卡住。
                    ClampPoint(p, out x, out y);
                    lastX = x;
                    lastY = y;
                    client.SendPointer(buttonMask, x, y);
                }
                UpdateCursorOverlay();
                return;
            }
            mouseOverContent = true;
            lastX = x;
            lastY = y;
            client.SendPointer(buttonMask, x, y);
            UpdateCursorOverlay();
        }

        static byte ButtonBit(MouseButton button)
        {
            if (button == MouseButton.Left) return 1;
            if (button == MouseButton.Middle) return 2;
            if (button == MouseButton.Right) return 4;
            return 0;
        }

        void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (subscreen) return;   // 副屏只读：点击不发送
            if (ExtensionActive) return;
            // 尺寸切换后、新画面就绪前不接受新输入；抬起仍放行（见 OnMouseUp）。
            if (inputBlocked || dropPending) return;
            image.Focus();
            if (!keyboardCaptured) keyboardCaptured = true;
            int x, y;
            if (!MapPoint(e.GetPosition(image), out x, out y))
            {
                mouseOverContent = false;
                UpdateCursorOverlay();
                return;
            }
            mouseOverContent = true;
            lastX = x;
            lastY = y;
            byte bit = ButtonBit(e.ChangedButton);
            if (bit == 0) return;
            // 先发一次当前按键状态的移动：锁屏/安全桌面切换后，第一个 click 没有前置 move 时
            // 某些 TightVNC 场景会把按钮事件丢掉；补一个 move 不改变远端状态。
            try { client.SendPointerImmediate(buttonMask, x, y); } catch (Exception) { }
            buttonMask |= bit;
            client.SendPointerImmediate(buttonMask, x, y);
            image.CaptureMouse();
            UpdateCursorOverlay();
            e.Handled = true;
        }

        void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (ExtensionActive)
            {
                buttonMask = 0;
                image.ReleaseMouseCapture();
                return;
            }
            if (subscreen)
            {
                buttonMask = 0;
                image.ReleaseMouseCapture();
                return;
            }
            Point p = e.GetPosition(image);
            int x, y;
            bool inside = MapPoint(p, out x, out y);
            // 抬起必须无条件处理：拖到画面外松手时 MapPoint 会失败，
            // 早期版本在这里 return，导致 buttonMask 一直带着按下位、鼠标捕获也不释放。
            if (!inside) ClampPoint(p, out x, out y);
            mouseOverContent = inside;
            lastX = x;
            lastY = y;
            byte bit = ButtonBit(e.ChangedButton);
            if (bit == 0) return;
            buttonMask &= (byte)~bit;
            client.SendPointerImmediate(buttonMask, x, y);
            if (buttonMask == 0)
            {
                image.ReleaseMouseCapture();
                dragProbed = false;   // 松手后允许下一次拖出画面重新探测
            }
            UpdateCursorOverlay();
            e.Handled = true;
        }

        void OnMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Delta == 0) return;
            if (ExtensionActive) return;
            if (subscreen)
            {
                // 只读模式仍允许 Ctrl+滚轮缩放；普通滚轮交给 ScrollViewer 本地滚动。
                if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
                {
                    ZoomStep(e.Delta > 0 ? 1 : -1);
                    e.Handled = true;
                }
                return;
            }
            // 阻断期间禁用远端滚轮，但 Ctrl+滚轮（本地缩放）仍可用。
            if (inputBlocked && (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                ZoomStep(e.Delta > 0 ? 1 : -1);
                e.Handled = true;
                return;
            }
            int notches = Math.Abs(e.Delta) / 120;
            if (notches == 0) notches = 1;
            byte wheelBit = (byte)(e.Delta > 0 ? 0x08 : 0x10);
            for (int i = 0; i < notches; i++)
            {
                client.SendPointerImmediate((byte)(buttonMask | wheelBit), lastX, lastY);
                client.SendPointerImmediate(buttonMask, lastX, lastY);
            }
            e.Handled = true;
        }

        static Key RealKey(KeyEventArgs e)
        {
            return e.Key == Key.System ? e.SystemKey : e.Key;
        }

        /// <summary>
        /// 本地缩放框（旧 zoomText 与工具栏 zoomBoxField）有焦点时，键盘只属于本机：
        /// 否则 Ctrl+A / 数字 / 回车会同时进入远端发送队列（S2）。
        /// </summary>
        bool IsLocalEditorFocused()
        {
            return (zoomText != null && zoomText.IsKeyboardFocusWithin) ||
                   (zoomBoxField != null && zoomBoxField.IsKeyboardFocusWithin);
        }

        void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (IsLocalEditorFocused()) return;
            Key k = RealKey(e);
            if (k == Key.F12 && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift))
            {
                ReleaseKeyboard();
                e.Handled = true;
                return;
            }
            if (k == Key.F11)
            {
                ToggleFullscreen();
                e.Handled = true;
                return;
            }
            // 副屏只读：键盘事件不发给主机，也不拦本机 Alt+F4 等系统快捷键。
            if (subscreen) return;
            // 扩展屏期间画面是定格帧，按键同样不发（F11/F12 已在上面本地处理）。
            if (ExtensionActive) return;
            // 尺寸切换后新画面就绪前不发按键；F12/F11 等本地快捷键已在上面放行。
            // 拖放期间放行 Esc：远端 IDropSource 收到 Esc 会取消拖放，否则只能干等超时
            if (dropPending && e.Key != Key.Escape) { e.Handled = true; return; }
            if (inputBlocked) { e.Handled = true; return; }
            if (!keyboardCaptured) return;
            if (k == Key.ImeProcessed) return;
            // 自动重复会重复发 key-down，keysym 相同，覆盖记账即可。
            uint sym;
            if (InputMapper.TryMap(k, out sym))
            {
                client.SendKey(true, sym);
                downKeys[k] = sym;
                e.Handled = true;
            }
        }

        void OnPreviewKeyUp(object sender, KeyEventArgs e)
        {
            if (IsLocalEditorFocused()) return;
            if (subscreen) return;
            if (ExtensionActive) return;
            if (RealKey(e) == Key.F11)
            {
                e.Handled = true;
                return;
            }
            if (!keyboardCaptured) return;
            Key k = RealKey(e);
            if (k == Key.ImeProcessed) return;
            // 优先发按下时记下的 keysym：Shift 在中间被松开时重新换算会得到另一个 keysym，
            // 服务端虽然最终映射到同一个 VK，但 up/down 配对更严谨。
            uint sym;
            if (downKeys.TryGetValue(k, out sym)) downKeys.Remove(k);
            else if (!InputMapper.TryMap(k, out sym)) return;
            client.SendKey(false, sym);
            e.Handled = true;
        }

        void ReleaseKeyboard()
        {
            keyboardCaptured = false;
            foreach (KeyValuePair<Key, uint> kv in downKeys) client.SendKey(false, kv.Value);
            downKeys.Clear();
            notice = "键盘已释放：可使用本机快捷键；点击画面重新捕获";
            noticeUntil = DateTime.Now.AddSeconds(6);
        }

        void ToggleKeyboard()
        {
            if (keyboardCaptured) ReleaseKeyboard();
            else
            {
                keyboardCaptured = true;
                notice = "键盘已捕获";
                noticeUntil = DateTime.Now.AddSeconds(3);
                image.Focus();
            }
        }

        void ShowExtensionCard(string text, bool canExit)
        {
            extensionText.Text = text;
            extensionExit.IsEnabled = canExit;
            if (extensionProgress != null)
                extensionProgress.Visibility = canExit ? Visibility.Collapsed : Visibility.Visible;
            // 5.8.0：居中卡片改成顶部模式横幅（可退出、可切清晰优先），卡片本身不再显示。
            extensionCard.Visibility = Visibility.Collapsed;
            RefreshChromeState();
            RefreshChromeState();
        }

        void StartExtension()
        {
            if (extensionStarting || extension != null) return;
            if (client.Plain)
            {
                extensionUiUpdating = true;
                extendCheck.IsChecked = false;
                extensionUiUpdating = false;
                return;
            }
            if (subscreen) ExitSubscreen();
            extensionStarting = true;
            extendCheck.IsEnabled = false;
            int gen = ++extensionGen;
            ShowExtensionCard("正在检查对方扩展屏授权…", false);
            string host = connectHost;
            int port = connectPort;
            string pw = connectPassword;
            bool sharp = extendSharpCheck == null || extendSharpCheck.IsChecked == true;
            Task.Run(delegate
            {
                ExtensionSession s = null;
                string error = "";
                try
                {
                    s = new ExtensionSession();
                    s.SharpMode = sharp;
                    if (!s.Start(host, port, pw, out error))
                    {
                        if (error == "NEED_DRIVER")
                        {
                            s.Dispose();
                            s = null;
                            bool install = false;
                            Dispatcher.Invoke((Action)delegate
                            {
                                install = MessageBox.Show(this,
                                    "首次使用扩展屏需要安装虚拟显示驱动。\r\n\r\n" +
                                    "驱动已内置，不需要联网；安装需要管理员权限，可能要求重启主机。\r\n" +
                                    "是否现在安装？",
                                    "安装虚拟显示驱动", MessageBoxButton.YesNo,
                                    MessageBoxImage.Question) == MessageBoxResult.Yes;
                            });
                            if (!install)
                            {
                                FailExtension("已取消安装虚拟显示驱动", gen);
                                return;
                            }
                            Dispatcher.BeginInvoke((Action)delegate
                            {
                                ShowExtensionCard("正在安装虚拟显示驱动（管理员授权）…", false);
                            });
                            bool reboot;
                            if (!VddElevation.Install(out error, out reboot))
                            {
                                FailExtension("驱动安装失败：" + error, gen);
                                return;
                            }
                            if (reboot)
                            {
                                FailExtension("驱动已安装，需要重启主机后再启用扩展屏", gen);
                                return;
                            }
                            s = new ExtensionSession();
                            s.SharpMode = sharp;
                            if (!s.Start(host, port, pw, out error))
                            {
                                s.Dispose();
                                FailExtension(error, gen);
                                return;
                            }
                        }
                        else
                        {
                            s.Dispose();
                            FailExtension(error, gen);
                            return;
                        }
                    }
                    ExtensionSession ready = s;
                    Dispatcher.BeginInvoke((Action)delegate { if (gen != extensionGen) { ready.Dispose(); return; } ExtensionStarted(ready); });
                }
                catch (Exception ex)
                {
                    if (s != null) { try { s.Dispose(); } catch (Exception) { } }
                    FailExtension(ex.Message, gen);
                }
            });
        }

        void ExtensionStarted(ExtensionSession s)
        {
            if (disposed) { s.Dispose(); return; }
            extension = s;
            extensionStarting = false;
            s.SharpMode = extendSharpCheck == null || extendSharpCheck.IsChecked == true;
            s.Lost += delegate(string reason)
            {
                Dispatcher.BeginInvoke((Action)delegate { ExtensionLost(s, reason); });
            };
            extendCheck.IsEnabled = true;
            extensionUiUpdating = true;
            extendCheck.IsChecked = true;
            extensionUiUpdating = false;
            ShowExtensionCard("正在将对方作为扩展屏\r\n\r\n" +
                "请把主机上的窗口拖到右侧虚拟屏；\r\n" +
                "远程画面已暂停，退出后自动恢复。" +
                (string.IsNullOrEmpty(s.Hint) ? "" : "\r\n\r\n" + s.Hint), true);
            try { client.SetPaused(true); } catch (Exception) { }
            renderTimer.Stop();
            // 控制窗口让开主机桌面；用户从任务栏还原即可看到退出卡。
            WindowState = WindowState.Minimized;
            notice = "扩展屏已开启（" + s.PeerText + "）";
            noticeUntil = DateTime.Now.AddSeconds(8);
        }

        void FailExtension(string message, int gen)
        {
            Dispatcher.BeginInvoke((Action)delegate
            {
                if (gen != extensionGen || disposed) return;
                extensionStarting = false;
                extendCheck.IsEnabled = true;
                extensionUiUpdating = true;
                extendCheck.IsChecked = false;
                extensionUiUpdating = false;
                extensionCard.Visibility = Visibility.Collapsed;
            RefreshChromeState();
                notice = "扩展屏失败：" + message;
                noticeUntil = DateTime.Now.AddSeconds(12);
                MessageBox.Show(this, message, "扩展屏", MessageBoxButton.OK, MessageBoxImage.Warning);
            });
        }

        void ExtensionLost(ExtensionSession s, string reason)
        {
            if (extension != s) return;
            extension = null;
            extensionStarting = false;
            extensionCard.Visibility = Visibility.Collapsed;
            RefreshChromeState();
            extendCheck.IsEnabled = !client.Plain;
            extensionUiUpdating = true;
            extendCheck.IsChecked = false;
            extensionUiUpdating = false;
            try { client.SetPaused(false); client.RequestFullRefresh(); } catch (Exception) { }
            if (!renderTimer.IsEnabled) renderTimer.Start();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            notice = reason;
            noticeUntil = DateTime.Now.AddSeconds(10);
            MessageBox.Show(this, reason, "扩展屏", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        void StopExtension()
        {
            extensionGen++;
            ExtensionSession s = extension;
            extension = null;
            extensionStarting = false;
            if (s != null) { try { s.Stop(); } catch (Exception e) { Log.Write("extension stop: " + e.Message); } }
            extensionCard.Visibility = Visibility.Collapsed;
            RefreshChromeState();
            extendCheck.IsEnabled = !client.Plain;
            extensionUiUpdating = true;
            extendCheck.IsChecked = false;
            extensionUiUpdating = false;
            try
            {
                client.SetPaused(false);
                client.RequestFullRefresh();
            }
            catch (Exception) { }
            if (!renderTimer.IsEnabled) renderTimer.Start();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            notice = "已退出扩展屏，恢复远程画面";
            noticeUntil = DateTime.Now.AddSeconds(5);
        }

        void ToggleSubscreen()
        {
            if (subscreen)
            {
                ExitSubscreen();
                return;
            }
            if (client.Width <= 0 || client.Height <= 0) return;
            SubscreenRegion r = SubscreenDialog.Ask(this, client.Width, client.Height);
            if (r == null) return;
            EnterSubscreen(r);
        }

        void EnterSubscreen(SubscreenRegion r)
        {
            if (r == null || r.W <= 0 || r.H <= 0) return;
            // 进入只读前先把按下状态清掉，避免主机键鼠粘住。
            if (buttonMask != 0)
            {
                buttonMask = 0;
                try { client.SendPointerImmediate(0, lastX, lastY); } catch (Exception) { }
                image.ReleaseMouseCapture();
            }
            if (keyboardCaptured)
            {
                ReleaseKeyboard();
                keyboardCaptured = false;
            }
            downKeys.Clear();

            clipboardWasOn = clipboardSync;
            if (clipboardWasOn) chkClip.IsChecked = false;   // 只读模式不向主机推剪贴板

            subscreen = true;
            subX = r.X;
            subY = r.Y;
            subW = r.W;
            subH = r.H;
            remotePointerValid = false;
            try
            {
                client.SetViewRect(subX, subY, subW, subH);
                // 服务端/客户端可能按当前桌面夹紧，以 RfbClient 的最终值为准。
                subX = client.ViewX;
                subY = client.ViewY;
                subW = client.ViewW;
                subH = client.ViewH;
            }
            catch (Exception e) { Log.Write("subscreen set view: " + e.Message); }

            mouseOverContent = false;
            viewMode = ViewMode.Fit;   // 副屏区域一进来先完整显示
            UpdateSubscreenUi();
            UpdateTitle();
            // 5.8.0：左上角标改成顶部模式横幅（带退出按钮）。
            subscreenBadge.Visibility = Visibility.Collapsed;
            RefreshChromeState();
            RecreateBitmap();
            ApplyMode();
            SetKeepAwake(true);
            try
            {
                scroll.ScrollToHorizontalOffset(0);
                scroll.ScrollToVerticalOffset(0);
            }
            catch (Exception) { }
            UpdateCursorOverlay();
            notice = string.Format("副屏只读：区域 {0},{1} {2}×{3}；已停止发送键鼠", subX, subY, subW, subH);
            noticeUntil = DateTime.Now.AddSeconds(8);
            image.Focus();
        }

        void ExitSubscreen()
        {
            if (!subscreen) return;
            subscreen = false;
            SetKeepAwake(false);
            subscreenBadge.Visibility = Visibility.Collapsed;
            remotePointerValid = false;
            image.Cursor = Cursors.Arrow;
            try
            {
                client.ResetViewRect();
            }
            catch (Exception e) { Log.Write("subscreen reset view: " + e.Message); }
            subX = 0;
            subY = 0;
            subW = client.Width;
            subH = client.Height;
            keyboardCaptured = true;
            UpdateSubscreenUi();
            UpdateTitle();
            RecreateBitmap();
            ApplyMode();
            if (clipboardWasOn)
            {
                clipboardWasOn = false;
                if (chkClip.IsEnabled) chkClip.IsChecked = true;
            }
            notice = "已退出副屏只读，恢复整屏画面";
            noticeUntil = DateTime.Now.AddSeconds(4);
            image.Focus();
        }

        void UpdateSubscreenUi()
        {
            if (btnSubscreen != null)
                btnSubscreen.Content = subscreen ? "退出副屏" : "副屏只读";
            if (btnSas != null)
                btnSas.IsEnabled = !subscreen && !client.Plain;
            if (chkClip != null)
                chkClip.IsEnabled = !subscreen && !client.Plain;
            if (btnQuick1 != null) btnQuick1.IsEnabled = !subscreen;
            if (btnQuick2 != null) btnQuick2.IsEnabled = !subscreen;
            if (toolQuick1 != null) toolQuick1.IsEnabled = !subscreen;
            if (toolQuick2 != null) toolQuick2.IsEnabled = !subscreen;
            image.AllowDrop = !subscreen;
            if (!subscreen && !client.Plain)
            {
                if (btnSas != null) btnSas.ToolTip = "让被控端发送 Ctrl+Alt+Del（服务模式下可进入登录/锁屏界面）";
            }
        }

        void UpdateTitle()
        {
            Title = subscreen ? "副屏只读 · " + baseTitle : baseTitle;
        }

        const uint ES_CONTINUOUS = 0x80000000;
        const uint ES_SYSTEM_REQUIRED = 0x00000001;
        const uint ES_DISPLAY_REQUIRED = 0x00000002;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint SetThreadExecutionState(uint esFlags);

        /// <summary>副屏模式下电源计划里的“关闭显示器/睡眠”不应把这块无线副屏灭掉。</summary>
        void SetKeepAwake(bool on)
        {
            if (keepAwake == on) return;
            try
            {
                SetThreadExecutionState(on
                    ? (ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED)
                    : ES_CONTINUOUS);
                keepAwake = on;
            }
            catch (Exception e)
            {
                Log.Write("keep awake: " + e.Message);
            }
        }

        void ToggleFullscreen()
        {
            if (!fullscreen)
            {
                savedStyle = WindowStyle;
                savedState = WindowState;
                savedResize = ResizeMode;
                savedLeft = Left;
                savedTop = Top;
                savedWidth = Width;
                savedHeight = Height;
                savedTopmost = Topmost;
                modeBeforeFullscreen = viewMode;

                // 真正的全屏：Normal + 无边框 + 覆盖整块显示器（含任务栏），而不是只去掉标题栏。
                WindowState = WindowState.Normal;
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                Topmost = true;
                // 全屏时连状态栏也收起：100% 远端高度 + 26px 状态栏会超出屏幕，底部任务栏被挤出。
                statusBorder.Visibility = Visibility.Collapsed;
                try
                {
                    IntPtr hwnd = new WindowInteropHelper(this).Handle;
                    System.Windows.Forms.Screen screen = System.Windows.Forms.Screen.FromHandle(hwnd);
                    DpiScale dpi = VisualTreeHelper.GetDpi(this);
                    double sx = dpi.DpiScaleX <= 0 ? 1.0 : dpi.DpiScaleX;
                    double sy = dpi.DpiScaleY <= 0 ? 1.0 : dpi.DpiScaleY;
                    Left = screen.Bounds.Left / sx;
                    Top = screen.Bounds.Top / sy;
                    Width = screen.Bounds.Width / sx;
                    Height = screen.Bounds.Height / sy;
                }
                catch (Exception)
                {
                    WindowState = WindowState.Maximized;
                }
                fullscreen = true;

                // 全屏后若仍在缩小显示（远端分辨率 >= 屏幕），固定比例的插值一定发虚。
                // 全屏的预期是"更清楚"，所以自动切到 1:1 原始像素；想整屏看再点「适应」。
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (!fullscreen) return;
                    ApplyMode();
                    if (viewMode == ViewMode.Fit && effectiveScale < 0.999)
                    {
                        SetMode(ViewMode.Actual);
                        notice = "全屏已切到 1:1 原始像素（更清晰）；要整屏看可点「适应」";
                        noticeUntil = DateTime.Now.AddSeconds(6);
                        try
                        {
                            scroll.ScrollToHorizontalOffset(0);
                            scroll.ScrollToVerticalOffset(0);
                        }
                        catch (Exception) { }
                    }
                }));
            }
            else
            {
                Topmost = savedTopmost;
                statusBorder.Visibility = Visibility.Visible;
                WindowStyle = savedStyle;
                ResizeMode = savedResize;
                Left = savedLeft;
                Top = savedTop;
                Width = savedWidth;
                Height = savedHeight;
                WindowState = savedState;
                fullscreen = false;
                // 退出全屏恢复进入前的视图模式（进入时可能被自动切成 1:1）。
                viewMode = modeBeforeFullscreen;
            }
            ApplyMode();
            image.Focus();
        }

        void ClipTick(object sender, EventArgs e)
        {
            if (!clipboardSync) return;
            try
            {
                uint seq = NativeClipboardWpf.GetClipboardSequenceNumber();
                if (seq == lastClipSeq) return;
                lastClipSeq = seq;
                // 协助通道刚写进来的内容（本机被控端会话助手写的）不要推回远端，否则会回环。
                if (AssistClipMarker.IsAssistWrite(seq)) return;
                // 富文本优先（RTF 保真最好，其次 HTML），帧里同时带纯文本给记事本/旧版
                if (TrySendRich()) return;
                // 本机复制了文件：发 format 5，让被控端也能 Ctrl+V
                try
                {
                    if (Clipboard.ContainsFileDropList() && TrySendFile()) return;
                }
                catch (Exception) { }
                if (Clipboard.ContainsText())
                {
                    string text = Clipboard.GetText();
                    if (text == null || text.Length == 0 || text.Length > 1024 * 1024) return;
                    if (text == lastClipboard) return;
                    lastClipboard = text;
                    lastClipRich = "";
                    lastClipImageHash = "";
                    ClipboardClient cc = clipClient;
                    if (cc != null && cc.IsConnected) cc.Send(text);
                    else client.SendCutText(text);
                    return;
                }
                if (Clipboard.ContainsImage())
                {
                    BitmapSource img = Clipboard.GetImage();
                    if (img == null) return;
                    img.Freeze();
                    lastClipboard = "";
                    Task.Run((Action)delegate
                    {
                        try
                        {
                            byte[] png = EncodePng(img);
                            if (png == null || png.Length == 0 || png.Length > ClipboardClient.MaxImageBytes) return;
                            string hash = HashBytes(png);
                            if (hash == lastClipImageHash) return;
                            lastClipImageHash = hash;
                            ClipboardClient cc = clipClient;
                            if (cc != null && cc.IsConnected) cc.SendImage(png);
                        }
                        catch (Exception) { }
                    });
                }
            }
            catch (Exception) { }
        }

        /// <summary>本机剪贴板是文件时，后台读取后发 format 5；返回 true 表示已处理。</summary>
        bool TrySendFile()
        {
            try
            {
                System.Collections.Specialized.StringCollection list = Clipboard.GetFileDropList();
                if (list == null || list.Count == 0) return false;
                // 文件、文件夹都收：文件夹按相对路径递归，远端会重建目录树
                List<string> files = new List<string>();
                List<string> rels = new List<string>();
                foreach (string p in list)
                {
                    if (string.IsNullOrEmpty(p)) continue;
                    if (Directory.Exists(p))
                    {
                        string root = Path.GetFileName(p.TrimEnd('\\', '/'));
                        if (string.IsNullOrEmpty(root)) root = "folder";
                        // 顶层目录项必须发：接收端只把"一层相对路径"的项放进剪贴板，
                        // 缺了它整个文件夹会被静默丢掉。
                        // 同批不同目录下的同名文件/文件夹要各自保留（F1）：根名先避让。
                        string relRoot = UniqueRelName(rels, root + "/");
                        files.Add(p);
                        rels.Add(relRoot);
                        CollectClipTree(p, relRoot.TrimEnd('/'), files, rels);
                    }
                    else if (File.Exists(p))
                    {
                        // 0 字节文件也要传（新建的空 txt）
                        files.Add(p);
                        rels.Add(UniqueRelName(rels, Path.GetFileName(p)));
                    }
                }
                if (files.Count == 0) return false;
                // 剪贴板现在是文件：清掉文本去重缓存。否则"文本 A → 文件 → 同样的文本 A"
                // 第三步会被当成重复而不同步（F5）。
                lastClipboard = "";
                lastClipRich = "";
                lastClipImageHash = "";
                Task.Run((Action)delegate
                {
                    try
                    {
                        List<string> names = new List<string>();
                        List<byte[]> contents = new List<byte[]>();
                        long sent = 0;
                        for (int i = 0; i < files.Count; i++)
                        {
                            bool isDir = rels[i].EndsWith("/");
                            long len = 0;
                            if (!isDir)
                            {
                                try { len = new FileInfo(files[i]).Length; }
                                catch (Exception) { continue; }
                            }
                            if (sent + len > ClipboardClient.MaxFileBytes)
                            {
                                notice = "剪贴板内容超过 100MB，已截断（远端只会收到前面部分）";
                                noticeUntil = DateTime.Now.AddSeconds(8);
                                break;
                            }
                            sent += len;
                            names.Add(rels[i]);
                            contents.Add(isDir ? null : File.ReadAllBytes(files[i]));
                        }
                        if (names.Count == 0) return;
                        ClipboardClient cc = clipClient;
                        if (cc != null && cc.IsConnected)
                            cc.SendFiles(names.ToArray(), contents.ToArray());
                    }
                    catch (Exception) { }
                });
                notice = "正在把文件放入远端剪贴板…";
                noticeUntil = DateTime.Now.AddSeconds(4);
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>剪贴板里带富文本就发 3/4（附纯文本）；返回 true 表示本次 Tick 已处理。</summary>
        bool TrySendRich()
        {
            string rich = null;
            int format = 0;
            try
            {
                rich = Clipboard.GetData(DataFormats.Rtf) as string;
                if (!string.IsNullOrEmpty(rich)) format = 4;
            }
            catch (Exception) { }
            if (format == 0)
            {
                try
                {
                    string cf = Clipboard.GetData(DataFormats.Html) as string;
                    if (!string.IsNullOrEmpty(cf))
                    {
                        rich = ClipHtml.ExtractFragment(cf);
                        if (!string.IsNullOrEmpty(rich)) format = 3;
                    }
                }
                catch (Exception) { }
            }
            if (format == 0) return false;
            if (rich.Length > 1024 * 1024) return true;

            string hash = HashBytes(Encoding.UTF8.GetBytes(rich));
            if (hash == lastClipRich) return true;

            string plain = "";
            try { if (Clipboard.ContainsText()) plain = Clipboard.GetText() ?? ""; } catch (Exception) { }
            if (plain.Length > 1024 * 1024) plain = "";

            lastClipRich = hash;
            lastClipboard = plain;
            lastClipImageHash = "";
            ClipboardClient cc = clipClient;
            if (cc != null && cc.IsConnected) cc.SendRich(format, plain, rich);
            return true;
        }

        static byte[] EncodePng(BitmapSource src)
        {
            PngBitmapEncoder enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(src));
            using (MemoryStream ms = new MemoryStream())
            {
                enc.Save(ms);
                return ms.ToArray();
            }
        }

        static string HashBytes(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(data));
        }

        void EnsureClipboardClient()
        {
            if (disposed || !clipboardSync || clipClient != null || clipConnecting) return;
            // 同一时刻只允许一个会话占用剪贴板：后开的接管，前一个自动关闭并提示。
            ViewerWindow prev = clipboardOwner;
            if (prev != null && prev != this)
            {
                prev.ReleaseClipboardByOther();
                clipboardOwner = null;
            }
            // 先同步占位再去异步连接：两个窗口若都在连接完成前检查，
            // 会同时保留通道，一次复制就可能发给两台电脑（F9）。
            clipboardOwner = this;
            clipConnecting = true;
            Task.Run((Action)delegate
            {
                ClipboardClient cc = null;
                try { cc = ClipboardClient.Connect(client.Host, client.Port, client.Password); }
                catch (Exception e) { Log.Write("clipboard channel: " + e.Message); }
                Dispatcher.BeginInvoke((Action)delegate
                {
                    clipConnecting = false;
                    if (cc == null)
                    {
                        // 连接失败：交还所有权（其间可能有别的窗口已接管，不能误清）。
                        if (clipboardOwner == this) clipboardOwner = null;
                        // 服务端可能还没起这条通道：3 秒后重试，最多 5 次
                        if (!disposed && clipboardSync && clipRetries < 5)
                        {
                            clipRetries++;
                            SetNotice("剪贴板通道连接失败（" + clipRetries + "/5），3 秒后重试", 6,
                                "立即重试", delegate
                                {
                                    clipRetries = 0;
                                    try { clipRetryTimer.Stop(); } catch (Exception) { }
                                    EnsureClipboardClient();
                                });
                            clipRetryTimer.Start();
                        }
                        else
                        {
                            notice = "剪贴板通道不可用，已回退标准剪贴板";
                            noticeUntil = DateTime.Now.AddSeconds(6);
                        }
                        return;
                    }
                    if (disposed || !clipboardSync)
                    {
                        if (clipboardOwner == this) clipboardOwner = null;
                        cc.Dispose();
                        return;
                    }
                    AttachClipboardClient(cc);
                });
            });
        }

        /// <summary>另一个会话接管了剪贴板：关闭本窗口的同步并明确提示，避免"以为坏了"。</summary>
        void ReleaseClipboardByOther()
        {
            clipboardSync = false;
            if (clipRetryTimer != null) clipRetryTimer.Stop();
            try { if (chkClip != null) chkClip.IsChecked = false; } catch (Exception) { }
            ClipboardClient cc = clipClient;
            clipClient = null;
            if (cc != null) { try { cc.Dispose(); } catch (Exception) { } }
            notice = "另一个会话已接管剪贴板同步，本窗口已关闭";
            noticeUntil = DateTime.Now.AddSeconds(5);
        }

        /// <summary>
        /// 远端 Ctrl+C 的文件/文件夹：按相对路径重建到独立临时目录，再放进本机剪贴板。
        /// 目录项路径以 '/' 结尾；只有顶层项进剪贴板，子项由系统展开。
        /// </summary>
        void ApplyRemoteFiles(System.Collections.Generic.List<string> names,
            System.Collections.Generic.List<byte[]> contents)
        {
            try
            {
                string root = Path.Combine(Path.GetTempPath(), "NewLanVncClip",
                    DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
                Directory.CreateDirectory(root);
                System.Collections.Specialized.StringCollection list =
                    new System.Collections.Specialized.StringCollection();
                HashSet<string> usedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < names.Count; i++)
                {
                    string rel = (names[i] ?? "").Replace('\\', '/').TrimStart('/');
                    bool isDir = rel.EndsWith("/");
                    string[] parts = rel.TrimEnd('/').Split('/');
                    List<string> safeParts = new List<string>();
                    foreach (string part in parts)
                    {
                        string s = part ?? "";
                        foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
                        if (s.Length == 0 || s == "." || s == "..") continue;   // 防路径穿越
                        safeParts.Add(s);
                    }
                    if (safeParts.Count == 0) continue;
                    string full = root;
                    for (int k = 0; k < safeParts.Count; k++) full = Path.Combine(full, safeParts[k]);
                    if (isDir)
                    {
                        Directory.CreateDirectory(full);
                        if (safeParts.Count == 1) list.Add(full);
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(full));
                        // 同批同名（旧版发送端）也不能互相覆盖：后到的自动改名（F1）。
                        string target = full;
                        int n = 1;
                        while (File.Exists(target) || usedFiles.Contains(target))
                        {
                            target = Path.Combine(Path.GetDirectoryName(full),
                                Path.GetFileNameWithoutExtension(full) + " (" + (n++) + ")" +
                                Path.GetExtension(full));
                        }
                        File.WriteAllBytes(target, contents[i]);
                        usedFiles.Add(target);
                        if (safeParts.Count == 1) list.Add(target);
                    }
                }
                if (list.Count == 0) return;
                Clipboard.SetFileDropList(list);
                // 回写序列号：否则本地轮询会把自己写的文件当成"本机新复制"再发回去，
                // 两端形成 1.5 秒一次的无限乒乓。
                lastClipSeq = NativeClipboardWpf.GetClipboardSequenceNumber();
                notice = "远端文件已放入剪贴板，可直接 Ctrl+V 粘贴";
                noticeUntil = DateTime.Now.AddSeconds(6);
            }
            catch (Exception e)
            {
                notice = "剪贴板文件失败：" + e.Message;
                noticeUntil = DateTime.Now.AddSeconds(8);
            }
        }

        void AttachClipboardClient(ClipboardClient cc)
        {
            if (disposed) { cc.Dispose(); return; }
            clipClient = cc;
            clipRetries = 0;   // 连上了就重置重试计数
            clipboardOwner = this;
            cc.TextReceived += delegate(string text)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (!disposed && clipClient == cc) SetLocalClipboard(text);
                });
            };
            cc.ImageReceived += delegate(byte[] png)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (!disposed && clipClient == cc) SetLocalClipboardImage(png);
                });
            };
            cc.FilesReceived += delegate(System.Collections.Generic.List<string> names,
                System.Collections.Generic.List<byte[]> contents)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (!disposed && clipClient == cc) ApplyRemoteFiles(names, contents);
                });
            };
            cc.RichReceived += delegate(int format, string plain, string rich)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (!disposed && clipClient == cc) SetLocalClipboardRich(format, plain, rich);
                });
            };
            cc.Disconnected += delegate(string msg)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    // 旧连接的晚到断开（快速取消再勾选）不能干扰新连接
                    if (clipClient != cc) return;
                    clipClient = null;
                    if (!disposed && clipboardSync && clipRetries < 5)
                    {
                        clipRetries++;
                        notice = "剪贴板通道断开（" + clipRetries + "/5），3 秒后重连";
                        noticeUntil = DateTime.Now.AddSeconds(4);
                        clipRetryTimer.Start();
                    }
                    else
                    {
                        notice = "剪贴板通道断开，已回退标准剪贴板";
                        noticeUntil = DateTime.Now.AddSeconds(5);
                    }
                });
            };
            notice = "中文剪贴板通道已连接";
            noticeUntil = DateTime.Now.AddSeconds(3);
        }

        void AttachChatClient(ChatClient cc)
        {
            if (disposed) { cc.Dispose(); return; }
            chatClient = cc;
            // 拖拽传输进度：只对本次拖拽产生的 id / 本次拉取生效。
            // 聊天窗自己的发送/接收事件不经过这里，不会误弹 HUD。
            cc.SendProgress += delegate(int id, string name, int pct)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (!disposed) OnForwardSendProgress(id, name, pct);
                });
            };
            cc.SendDone += delegate(int id, string name, string path)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (!disposed) OnForwardSendDone(id);
                });
            };
            cc.SendFailed += delegate(int id, string name, string message)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (!disposed) OnForwardSendFailed(id, name, message);
                });
            };
            cc.SendRejected += delegate(int id, string name, string message)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (!disposed) OnForwardSendRejected(id, name, message);
                });
            };
            cc.SendCancelled += delegate(int id, string name)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (!disposed) OnForwardSendCancelled(id, name);
                });
            };
            cc.ReceiveBegin += delegate(string name, long size)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (!disposed) OnPullReceiveBegin(name, size);
                });
            };
            cc.ReceiveProgress += delegate(string name, int pct)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (!disposed) OnPullReceiveProgress(name, pct);
                });
            };
            cc.ReceiveFailed += delegate(string message)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (!disposed) OnPullReceiveFailed(message);
                });
            };
            cc.DragOutFiles += delegate(string[] files, long[] sizes, bool[] dirs, string[] full)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (disposed) return;
                    if (files.Length == 0)
                    {
                        HideTransferNow();
                        notice = "远端没有正在拖拽的文件";
                        noticeUntil = DateTime.Now.AddSeconds(5);
                        return;
                    }
                    // 一律先预取到本地，再用真实文件拖出。
                    // 虚拟拖放（shell 边拖边同步等网络）在单文件上同样会卡死：
                    // .bat/.exe 落盘可能被 EDR/SmartScreen 拦截，IStream.Read 一挂，
                    // 控制端 UI 线程的 DoDragDrop 就退不出，远端输入又被 dropPending 锁住。
                    // 只拉"顶层项"：files 是展开后的每个文件，直接发会被逐个发回、桌面散一堆。
                    List<string> tops = new List<string>();
                    for (int i = 0; i < files.Length; i++)
                    {
                        string rel = (files[i] ?? "").TrimEnd('\\', '/');
                        if (rel.IndexOf('\\') < 0 && rel.IndexOf('/') < 0 && i < full.Length)
                            tops.Add(full[i]);
                    }
                    tops.RemoveAll(delegate(string s) { return string.IsNullOrEmpty(s); });
                    if (tops.Count == 0) tops.AddRange(full);
                    int want = tops.Count;
                    ResetTransferState();
                    // 记录本次请求期望的顶层项：单文件按"名字 + 大小"、目录按打包后的
                    // nlv5_pull_<名字>_*.zip 前缀匹配。聊天同时发来的附件不会被算进来（F3）。
                    for (int i = 0; i < files.Length; i++)
                    {
                        string rel = (files[i] ?? "").TrimEnd('\\', '/');
                        if (rel.IndexOf('\\') >= 0 || rel.IndexOf('/') >= 0) continue;
                        string fullPath = i < full.Length ? full[i] : null;
                        bool isDir = dirs != null && i < dirs.Length && dirs[i];
                        if (isDir)
                        {
                            string bn = Path.GetFileName((fullPath ?? rel).TrimEnd('\\', '/'));
                            if (!string.IsNullOrEmpty(bn))
                                pullExpectedZipPrefixes.Add("nlv5_pull_" + bn + "_");
                        }
                        else
                        {
                            string nm = Path.GetFileName(string.IsNullOrEmpty(fullPath) ? rel : fullPath);
                            pullExpectedNames.Add(nm);
                            pullExpectedSizes.Add(sizes != null && i < sizes.Length ? sizes[i] : -1);
                        }
                    }
                    dragPullGen++;
                    dragPullWanted = want;
                    dragPullGot = 0;
                    dragPullPaths.Clear();
                    pullCurrentName = "";
                    // 无进展 30 秒才算超时，而不是总时长 30 秒：大文件持续有进度就继续（F8）。
                    pullDeadline = DateTime.Now.AddSeconds(30);
                    pullLastRecvBytes = 0;
                    ShowTransfer("正在从远端拉取 · 等待远端准备…", 0, true);
                    notice = "正在从远端拉取 " + want + " 项…（完成后可拖出或 Ctrl+V）";
                    noticeUntil = DateTime.Now.AddSeconds(20);
                    Task.Run((Action)delegate { cc.SendPullFiles(tops.ToArray()); });
                });
            };
            // 聊天通道收到的文件：如果是本次反向拖拽拉取的，计数到齐后放剪贴板
            cc.FileReceived += delegate(string name, string path)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (disposed || dragPullWanted <= 0) return;
                    // 只认本次拖出请求匹配的文件：否则聊天同时发来的 A 会被当成拖出的 B（F3）。
                    if (!IsExpectedPullFile(name, path)) return;
                    pullDeadline = DateTime.Now.AddSeconds(30);   // 有新文件抵达，重新计时（F8）
                    dragPullPaths.Add(path);
                    dragPullGot++;
                    if (dragPullGot < dragPullWanted)
                    {
                        pullCurrentName = "";
                        ShowTransfer(string.Format("正在从远端拉取 · {0}/{1} 项已到 · 等待下一项…",
                            dragPullGot, dragPullWanted),
                            dragPullGot * 100.0 / dragPullWanted, false);
                        return;
                    }
                    // 顶层项都到齐了，接下来是本地解压/准备拖出，没有字节进度。
                    int want = dragPullWanted;
                    dragPullWanted = 0;
                    pullDeadline = DateTime.MinValue;
                    pullExpectedNames.Clear();
                    pullExpectedSizes.Clear();
                    pullExpectedZipPrefixes.Clear();
                    pullCurrentName = "";
                    ShowTransfer(string.Format("已拉取 {0} 项，正在解压/准备拖出…", want), 100, true);
                    string[] local = dragPullPaths.ToArray();
                    dragPullPaths.Clear();
                    // 解压放后台：ZipFile 在 UI 线程解大文件夹会把界面冻住，
                    // 这正是"过边界卡一下"的一部分。
                    Task.Run((Action)delegate
                    {
                        List<string> show = new List<string>();
                        string pullRoot = Path.Combine(Path.GetTempPath(), "NewLanVncPull",
                            DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
                        foreach (string p in local)
                        {
                            try
                            {
                                string nm = Path.GetFileName(p);
                                if (nm.StartsWith("nlv5_pull_", StringComparison.OrdinalIgnoreCase) &&
                                    nm.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                                {
                                    Directory.CreateDirectory(pullRoot);
                                    // 从 nlv5_pull_<名字>[_b0|_b1]_<随机>.zip 还原 <名字>
                                    string baseName;
                                    bool includeBase;
                                    ParsePullZipName(nm, out baseName, out includeBase);
                                    if (string.IsNullOrEmpty(baseName)) baseName = "folder";
                                    string dir = Path.Combine(pullRoot, baseName);
                                    System.IO.Compression.ZipFile.ExtractToDirectory(p, dir);
                                    // 只有"zip 含根目录"的旧格式才剥一层；
                                    // 新格式 b0 已经对应源目录内容，再剥会把父子同名少一层（F12）。
                                    string inner = Path.Combine(dir, baseName);
                                    if (includeBase && Directory.Exists(inner) &&
                                        Directory.GetFileSystemEntries(dir).Length == 1)
                                        dir = inner;
                                    show.Add(dir);
                                }
                                else show.Add(p);
                            }
                            catch (Exception) { show.Add(p); }
                        }
                        string[] final = show.ToArray();
                        try
                        {
                            Dispatcher.BeginInvoke((Action)delegate
                            {
                                if (disposed) return;
                                try
                                {
                                    System.Collections.Specialized.StringCollection list =
                                        new System.Collections.Specialized.StringCollection();
                                    foreach (string p in final) list.Add(p);
                                    Clipboard.SetFileDropList(list);
                                    // 回写序列号，避免拉取后又被当成"本机新复制"发回远端
                                    lastClipSeq = NativeClipboardWpf.GetClipboardSequenceNumber();
                                    notice = "远端文件已拉取（" + final.Length + " 项）：可直接拖出，或 Ctrl+V 粘贴";
                                    noticeUntil = DateTime.Now.AddSeconds(10);
                                    HideTransferSoon(1500);
                                }
                                catch (Exception e)
                                {
                                    notice = "拉取后放剪贴板失败：" + e.Message;
                                    noticeUntil = DateTime.Now.AddSeconds(8);
                                    HideTransferSoon(3000);
                                }
                                // 用本地真实路径发起拖放：松手时 shell 复制的是本地文件，
                                // 不涉及网络往返，不会再出现"卡在拖拽状态"。
                                Task.Run((Action)delegate
                                {
                                    try
                                    {
                                        Dispatcher.Invoke((Action)delegate
                                        {
                                            // 预取要几秒，用户多半已经松手：此时 OLE 见按键抬起会立即返回，
                                            // 等于空拖放，还闪一下光标。松手了就只留剪贴板提示。
                                            if (System.Windows.Input.Mouse.LeftButton != MouseButtonState.Pressed)
                                            {
                                                notice = "已放入剪贴板：可直接 Ctrl+V，或从接收目录拖出";
                                                noticeUntil = DateTime.Now.AddSeconds(10);
                                                HideTransferSoon(1500);
                                                return;
                                            }
                                            // 必须释放鼠标捕获：否则 Cursors.None 会作用到整屏，
                                            // 用户会看到鼠标消失；本地 DoDragDrop 也不需要旧捕获。
                                            try { image.ReleaseMouseCapture(); } catch (Exception) { }
                                            HideCursorOverlay();
                                            // DoDragDrop 会阻塞 UI 线程，先收掉进度条再进入本地拖放。
                                            HideTransferNow();
                                            System.Windows.DataObject d = new System.Windows.DataObject();
                                            d.SetData(DataFormats.FileDrop, final);
                                            DragDrop.DoDragDrop(view, d, DragDropEffects.Copy);
                                        });
                                    }
                                    catch (Exception) { }
                                });
                            });
                        }
                        catch (Exception) { }
                    });
                });
            };
            cc.DropResult += delegate(int id, byte result, string msg)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (disposed) return;
                    dropPending = false;
                    notice = result == 0 ? "已在远端放置文件" : "远端放置失败：" + msg;
                    noticeUntil = DateTime.Now.AddSeconds(6);
                    OnForwardDropResult(id, result, msg);
                });
            };
            cc.Invited += delegate
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (!disposed) OpenChat();
                });
            };
            cc.Disconnected += delegate(string msg)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (chatClient == cc) chatClient = null;
                    notice = "聊天通道已断开";
                    noticeUntil = DateTime.Now.AddSeconds(5);
                    if (dragPullWanted > 0)
                    {
                        dragPullWanted = 0;
                        dragPullPaths.Clear();
                        pullCurrentName = "";
                        pullDeadline = DateTime.MinValue;
                        pullExpectedNames.Clear();
                        pullExpectedSizes.Clear();
                        pullExpectedZipPrefixes.Clear();
                        ShowTransfer("传输通道已断开，拉取中断", 0, false);
                        HideTransferSoon(5000);
                    }
                    else if (dragSendActive)
                    {
                        dragSendActive = false;
                        ShowTransfer("传输通道已断开，发送中断", 0, false);
                        HideTransferSoon(5000);
                    }
                });
            };
            notice = "聊天通道已连接";
            noticeUntil = DateTime.Now.AddSeconds(3);
        }

        void SendSas()
        {
            string host = client.Host;
            int port = client.Port;
            string password = client.Password;
            notice = "正在发送 Ctrl+Alt+Del…";
            noticeUntil = DateTime.Now.AddSeconds(4);
            Task.Run((Action)delegate
            {
                try
                {
                    SasClient.Send(host, port, password);
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        notice = "已发送 Ctrl+Alt+Del";
                        noticeUntil = DateTime.Now.AddSeconds(4);
                    });
                }
                catch (Exception e)
                {
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        notice = "Ctrl+Alt+Del 失败：" + e.Message;
                        noticeUntil = DateTime.Now.AddSeconds(8);
                    });
                }
            });
        }

        // ── 拖拽传输进度 HUD ────────────────────────────────────────
        // 正向（拖到远端）用 ChatClient 的 SendProgress/Done/Failed/Rejected；
        // 反向（从远端拖出）用 ReceiveBegin/Progress/Failed + FileReceived。
        // 两条链路都不改协议，受控端不参与。

        void BuildTransferHud()
        {
            transferText = new TextBlock();
            transferText.Foreground = Brushes.White;
            transferText.FontSize = 12;
            transferText.TextTrimming = TextTrimming.CharacterEllipsis;
            transferText.TextWrapping = TextWrapping.NoWrap;

            transferBar = new ProgressBar();
            transferBar.Height = 4;
            transferBar.Minimum = 0;
            transferBar.Maximum = 100;
            transferBar.Margin = new Thickness(0, 6, 0, 0);
            transferBar.Foreground = new SolidColorBrush(Color.FromRgb(64, 120, 220));
            transferBar.Background = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255));
            transferBar.BorderThickness = new Thickness(0);

            StackPanel sp = new StackPanel();
            sp.Children.Add(transferText);
            sp.Children.Add(transferBar);

            transferPanel = new Border();
            transferPanel.Background = new SolidColorBrush(Color.FromArgb(210, 24, 26, 30));
            transferPanel.BorderBrush = new SolidColorBrush(Color.FromArgb(64, 255, 255, 255));
            transferPanel.BorderThickness = new Thickness(1);
            transferPanel.CornerRadius = new CornerRadius(8);
            transferPanel.Padding = new Thickness(12, 8, 12, 8);
            transferPanel.MinWidth = 360;
            transferPanel.MaxWidth = 680;
            transferPanel.HorizontalAlignment = HorizontalAlignment.Center;
            transferPanel.VerticalAlignment = VerticalAlignment.Bottom;
            transferPanel.Margin = new Thickness(0, 0, 0, 18);
            transferPanel.IsHitTestVisible = false;   // 不挡远程鼠标/键盘
            transferPanel.Visibility = Visibility.Collapsed;
            transferPanel.Child = sp;
            // 在远端光标叠层下面，避免盖住光标；在断线覆盖层和工具栏下面。
            Panel.SetZIndex(transferPanel, 90);
            view.Children.Add(transferPanel);

            transferHideTimer = new DispatcherTimer();
            transferHideTimer.Interval = TimeSpan.FromSeconds(2);
            transferHideTimer.Tick += delegate
            {
                transferHideTimer.Stop();
                HideTransferNow();
            };

            taskbarInfo = new TaskbarItemInfo();
            TaskbarItemInfo = taskbarInfo;
        }

        void ShowTransfer(string text, double pct, bool indeterminate)
        {
            if (disposed || transferPanel == null) return;
            transferHideTimer.Stop();
            if (text != null) transferText.Text = text;
            transferBar.IsIndeterminate = indeterminate;
            if (pct < 0) pct = 0;
            if (pct > 100) pct = 100;
            if (!indeterminate) transferBar.Value = pct;
            transferPanel.Visibility = Visibility.Visible;
            if (taskbarInfo != null)
            {
                try
                {
                    taskbarInfo.ProgressState = indeterminate
                        ? TaskbarItemProgressState.Indeterminate
                        : TaskbarItemProgressState.Normal;
                    if (!indeterminate) taskbarInfo.ProgressValue = pct / 100.0;
                }
                catch (Exception) { }
            }
        }

        /// <summary>进度事件很密（每个文件 5%/1%），UI 最多约 12 次/秒。</summary>
        void ShowTransferThrottled(string text, double pct, bool indeterminate)
        {
            if (disposed) return;
            DateTime now = DateTime.Now;
            if (!indeterminate && (now - transferLastUi).TotalMilliseconds < 80) return;
            transferLastUi = now;
            ShowTransfer(text, pct, indeterminate);
        }

        void HideTransferSoon(int ms)
        {
            if (transferHideTimer == null || disposed) return;
            transferHideTimer.Stop();
            transferHideTimer.Interval = TimeSpan.FromMilliseconds(ms);
            transferHideTimer.Start();
        }

        void HideTransferNow()
        {
            if (transferHideTimer != null) transferHideTimer.Stop();
            if (transferPanel != null) transferPanel.Visibility = Visibility.Collapsed;
            if (taskbarInfo != null)
            {
                try { taskbarInfo.ProgressState = TaskbarItemProgressState.None; } catch (Exception) { }
            }
        }

        void ResetTransferState()
        {
            HideTransferNow();
            dragSendIds.Clear();
            dragSendSizes.Clear();
            dragSendTotalItems = 0;
            dragSendFinishedItems = 0;
            dragSendFailedItems = 0;
            dragSendTotalBytes = 0;
            dragSendCompletedBytes = 0;
            dragSendCurrentId = -1;
            dragSendCurrentPct = 0;
            dragSendCurrentName = "";
            dragSendActive = false;
            dragSendWaitDrop = false;
            dragDropResult = 255;
            dragDropMsg = "";
            dragDropTimedOut = false;
            dragPullWanted = 0;
            dragPullPaths.Clear();
            pullExpectedNames.Clear();
            pullExpectedSizes.Clear();
            pullExpectedZipPrefixes.Clear();
            pullCurrentName = "";
            pullDeadline = DateTime.MinValue;
            transferLastUi = DateTime.MinValue;
        }

        static long SafeFileSize(string path)
        {
            try
            {
                FileInfo fi = new FileInfo(path);
                return fi.Exists ? fi.Length : 0;
            }
            catch (Exception) { return 0; }
        }

        void BeginForwardTransfer(List<string> singleFiles, List<string> dirFiles, bool willDrop)
        {
            ResetTransferState();
            dragSendActive = true;
            dragSendWaitDrop = willDrop;
            dragSendTotalItems = singleFiles.Count + dirFiles.Count;
            long total = 0;
            foreach (string f in singleFiles) total += SafeFileSize(f);
            foreach (string f in dirFiles) total += SafeFileSize(f);
            dragSendTotalBytes = total;
            ShowTransfer("正在准备发送到远端…", 0, true);
        }

        /// <summary>发送线程启动前由 SendFiles 回调，必须在 UI 线程登记 id。</summary>
        void RegisterForwardIds(int[] ids, List<string> paths)
        {
            if (disposed || !dragSendActive || ids == null || paths == null) return;
            int n = Math.Min(ids.Length, paths.Count);
            for (int i = 0; i < n; i++)
            {
                dragSendIds.Add(ids[i]);
                dragSendSizes[ids[i]] = SafeFileSize(paths[i]);
            }
            UpdateForwardHud(true);
        }

        void UpdateForwardHud(bool force)
        {
            if (!dragSendActive) return;
            long sent = dragSendCompletedBytes;
            if (dragSendCurrentId >= 0)
            {
                long sz;
                if (dragSendSizes.TryGetValue(dragSendCurrentId, out sz))
                    sent += sz * dragSendCurrentPct / 100;
            }
            double pct;
            if (dragSendTotalBytes > 0)
                pct = sent * 100.0 / dragSendTotalBytes;
            else
                pct = dragSendTotalItems > 0
                    ? dragSendFinishedItems * 100.0 / dragSendTotalItems : 0;
            int shown = dragSendFinishedItems + (dragSendCurrentId >= 0 ? 1 : 0);
            if (shown < 1) shown = 1;
            if (shown > dragSendTotalItems) shown = dragSendTotalItems;
            string name = string.IsNullOrEmpty(dragSendCurrentName) ? "准备中" : dragSendCurrentName;
            string text = string.Format("正在发送到远端 · {0}/{1} 项 · {2} {3}% · {4} / {5}",
                shown, dragSendTotalItems, name, dragSendCurrentPct,
                ChatFiles.FormatSize(sent), ChatFiles.FormatSize(dragSendTotalBytes));
            if (force) ShowTransfer(text, pct, false);
            else ShowTransferThrottled(text, pct, false);
        }

        void OnForwardSendProgress(int id, string name, int pct)
        {
            if (!dragSendActive || !dragSendIds.Contains(id)) return;
            dragSendCurrentId = id;
            dragSendCurrentName = name;
            dragSendCurrentPct = pct;
            UpdateForwardHud(false);
        }

        void OnForwardSendDone(int id)
        {
            if (!dragSendActive || !dragSendIds.Contains(id)) return;
            long sz;
            dragSendSizes.TryGetValue(id, out sz);
            dragSendCompletedBytes += sz;
            dragSendFinishedItems++;
            if (dragSendCurrentId == id)
            {
                dragSendCurrentId = -1;
                dragSendCurrentPct = 0;
                dragSendCurrentName = "";
            }
            if (dragSendFinishedItems >= dragSendTotalItems) FinishForwardTransfer();
            else UpdateForwardHud(true);
        }

        void OnForwardSendFailed(int id, string name, string message)
        {
            if (!dragSendActive || !dragSendIds.Contains(id)) return;
            dragSendFinishedItems++;
            dragSendFailedItems++;
            if (dragSendCurrentId == id)
            {
                dragSendCurrentId = -1;
                dragSendCurrentPct = 0;
                dragSendCurrentName = "";
            }
            if (dragSendFinishedItems >= dragSendTotalItems)
            {
                FinishForwardTransfer();
            }
            else
            {
                ShowTransfer("发送失败：" + name + " - " + message, 0, false);
                HideTransferSoon(4000);
            }
        }

        void OnForwardSendRejected(int id, string name, string message)
        {
            if (!dragSendIds.Contains(id)) return;
            dragSendFailedItems++;
            ShowTransfer("对方保存失败：" + name + " - " + message, 100, false);
            HideTransferSoon(5000);
        }

        /// <summary>聊天窗取消发送时，远控窗的进度 HUD 和输入锁也要同步收掉（F6）。</summary>
        void OnForwardSendCancelled(int id, string name)
        {
            if (!dragSendActive || !dragSendIds.Contains(id)) return;
            dragSendFinishedItems++;
            if (dragSendCurrentId == id)
            {
                dragSendCurrentId = -1;
                dragSendCurrentPct = 0;
                dragSendCurrentName = "";
            }
            bool wasDrop = dragSendWaitDrop;
            dragSendWaitDrop = false;
            if (wasDrop && dropPending)
            {
                // 单文件拖放还在等远端 0x28：取消后立即恢复输入，不必干等 35 秒。
                dropPending = false;
                dropPendingUntil = DateTime.MinValue;
                try { image.ReleaseMouseCapture(); } catch (Exception) { }
                notice = "已取消发送，恢复输入";
                noticeUntil = DateTime.Now.AddSeconds(4);
            }
            ShowTransfer("发送已取消：" + name, 0, false);
            if (dragSendFinishedItems >= dragSendTotalItems)
            {
                dragSendActive = false;
                HideTransferSoon(2000);
            }
            else HideTransferSoon(4000);
        }

        void OnForwardDropResult(int id, byte result, string message)
        {
            if (!dragSendIds.Contains(id)) return;
            dragDropResult = result;
            dragDropMsg = message == null ? "" : message;
            if (dragSendFinishedItems >= dragSendTotalItems) FinishForwardDrop();
            else ShowTransfer("已发送，等待远端放置…", 100, true);
        }

        void FinishForwardTransfer()
        {
            if (dragSendWaitDrop)
            {
                if (dragDropResult == 255)
                {
                    if (dragDropTimedOut)
                    {
                        ShowTransfer("发送完成，但远端放置结果超时", 100, false);
                        dragSendActive = false;
                        HideTransferSoon(5000);
                        return;
                    }
                    ShowTransfer("已发送，等待远端放置…", 100, true);
                    return;
                }
                FinishForwardDrop();
                return;
            }
            string text = dragSendFailedItems > 0
                ? string.Format("发送完成：{0} 项成功，{1} 项失败",
                    dragSendTotalItems - dragSendFailedItems, dragSendFailedItems)
                : string.Format("已发送到远端（{0} 项）", dragSendTotalItems);
            ShowTransfer(text, 100, false);
            dragSendActive = false;
            HideTransferSoon(dragSendFailedItems > 0 ? 5000 : 2000);
        }

        void FinishForwardDrop()
        {
            if (dragDropResult == 0)
            {
                ShowTransfer("已放到远端", 100, false);
                HideTransferSoon(2000);
            }
            else
            {
                ShowTransfer("远端放置失败：" + dragDropMsg, 100, false);
                HideTransferSoon(5000);
            }
            dragSendActive = false;
        }

        /// <summary>
        /// 收到的文件是否属于本次反向拖出请求。匹配成功即消费掉一条期望，
        /// 这样同名多份文件也能按数量对应；不匹配的（聊天附件）留给聊天窗口。
        /// </summary>
        bool IsExpectedPullFile(string name, string path)
        {
            string n = Path.GetFileName(name ?? "");
            if (string.IsNullOrEmpty(n)) n = Path.GetFileName(path ?? "");
            for (int i = 0; i < pullExpectedZipPrefixes.Count; i++)
            {
                string prefix = pullExpectedZipPrefixes[i];
                if (n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    pullExpectedZipPrefixes.RemoveAt(i);
                    return true;
                }
            }
            long len = -1;
            try { len = new FileInfo(path).Length; } catch (Exception) { }
            for (int i = 0; i < pullExpectedNames.Count; i++)
            {
                if (!string.Equals(n, pullExpectedNames[i], StringComparison.OrdinalIgnoreCase))
                    continue;
                if (pullExpectedSizes[i] >= 0 && len >= 0 && pullExpectedSizes[i] != len)
                    continue;
                pullExpectedNames.RemoveAt(i);
                pullExpectedSizes.RemoveAt(i);
                return true;
            }
            return false;
        }

        /// <summary>
        /// 被控端打包的文件夹叫 nlv5_pull_名字_b0_随机.zip（b0=不含根目录，b1=含根目录；
        /// 没有标记的是旧版，按含根目录处理）。b0 时不能再剥一层，否则父子同名会少一层（F12）。
        /// </summary>
        static void ParsePullZipName(string fileName, out string baseName, out bool includeBase)
        {
            baseName = fileName;
            includeBase = true;
            string nm = fileName ?? "";
            if (!nm.StartsWith("nlv5_pull_", StringComparison.OrdinalIgnoreCase) ||
                !nm.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                return;
            string body = nm.Substring("nlv5_pull_".Length);
            body = body.Substring(0, body.Length - 4);
            int cut2 = body.LastIndexOf('_');          // 随机后缀前
            string marker = "";
            int cut1 = -1;
            if (cut2 > 0)
            {
                cut1 = body.LastIndexOf('_', cut2 - 1);   // 标记 b0/b1 前
                if (cut1 > 0)
                    marker = body.Substring(cut1 + 1, cut2 - cut1 - 1);
            }
            if (cut1 > 0 && (marker == "b0" || marker == "b1"))
            {
                baseName = body.Substring(0, cut1);
                includeBase = marker == "b1";
            }
            else if (cut2 > 0)
            {
                // 旧版：没有标记，zip 含根目录
                baseName = body.Substring(0, cut2);
                includeBase = true;
            }
        }

        /// <summary>自检用：返回 "baseName|includeBase"，验证拖出 zip 的打包标记解析（F12）。</summary>
        internal static string DebugPullZipName(string name)
        {
            string baseName;
            bool includeBase;
            ParsePullZipName(name, out baseName, out includeBase);
            return baseName + "|" + (includeBase ? "1" : "0");
        }

        /// <summary>被控端打包的文件夹叫 nlv5_pull_名字_随机.zip，显示时还原名字。</summary>
        static string FriendlyPullName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "文件";
            if (name.StartsWith("nlv5_pull_", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                string baseName;
                bool includeBase;
                ParsePullZipName(name, out baseName, out includeBase);
                if (!string.IsNullOrEmpty(baseName)) return baseName + "（文件夹）";
            }
            return name;
        }

        void OnPullReceiveBegin(string name, long size)
        {
            if (dragPullWanted <= 0) return;
            pullDeadline = DateTime.Now.AddSeconds(30);
            pullCurrentName = FriendlyPullName(name);
            string text = string.Format("正在从远端拉取 · {0}/{1} 项 · {2} · {3}",
                dragPullGot + 1, dragPullWanted, pullCurrentName, ChatFiles.FormatSize(size));
            ShowTransfer(text, dragPullGot * 100.0 / dragPullWanted, false);
        }

        void OnPullReceiveProgress(string name, int pct)
        {
            if (dragPullWanted <= 0) return;
            pullDeadline = DateTime.Now.AddSeconds(30);
            double overall = (dragPullGot + pct / 100.0) * 100.0 / dragPullWanted;
            string text = string.Format("正在从远端拉取 · {0}/{1} 项 · {2} {3}%",
                dragPullGot + 1, dragPullWanted,
                string.IsNullOrEmpty(pullCurrentName) ? FriendlyPullName(name) : pullCurrentName,
                pct);
            ShowTransferThrottled(text, overall, false);
        }

        void OnPullReceiveFailed(string message)
        {
            if (dragPullWanted <= 0) return;
            dragPullWanted = 0;
            dragPullPaths.Clear();
            pullCurrentName = "";
            pullDeadline = DateTime.MinValue;
            pullExpectedNames.Clear();
            pullExpectedSizes.Clear();
            pullExpectedZipPrefixes.Clear();
            ShowTransfer("拉取失败：" + message, 0, false);
            HideTransferSoon(5000);
        }

        /// <summary>拖到远程画面：按落点坐标发文件，由被控端执行模拟拖放。</summary>
        void SendDropped(string[] files, int x, int y)
        {
            if (files == null || files.Length == 0) return;
            List<string> singleFiles = new List<string>();
            List<string> dirFiles = new List<string>();
            List<string> dirRels = new List<string>();
            List<string> dirMk = new List<string>();
            foreach (string f in files)
            {
                if (File.Exists(f)) { singleFiles.Add(f); continue; }
                if (Directory.Exists(f))
                {
                    // 递归收集：相对路径带根目录名，远端按目录树落盘
                    string root = Path.GetFileName(f.TrimEnd('\\', '/'));
                    if (string.IsNullOrEmpty(root)) root = "folder";
                    CollectFiles(f, root, dirFiles, dirRels, dirMk);
                }
            }
            // 空文件夹也要能拖过去：只发文件会把所有空目录（含顶层空目录）漏掉（F7）。
            if (singleFiles.Count == 0 && dirFiles.Count == 0 && dirMk.Count == 0) return;
            // 只有单文件会"模拟远端拖放"并回 0x28，才需要暂停鼠标；
            // 文件夹走相对路径直接落桌面，不会回结果——绝不能锁输入，
            // 否则拖完文件夹鼠标会一直发不出移动事件（要等 35 秒超时才恢复）。
            bool willDrop = singleFiles.Count > 0;
            BeginForwardTransfer(singleFiles, dirFiles, willDrop);
            if (willDrop)
            {
                dropPending = true;
                // 比远端 IDropSource 的 30 秒多 5 秒：等 0x28 回来再恢复，避免中途移动把落点带偏
                dropPendingUntil = DateTime.Now.AddSeconds(35);
                notice = "正在发送到远端光标位置…（期间请勿移动鼠标）";
            }
            else
            {
                notice = "正在发送文件夹到远端桌面…";
            }
            noticeUntil = DateTime.Now.AddSeconds(8);
            Task.Run(delegate
            {
                ChatClient cc = chatClient;
                if (cc == null)
                {
                    try { cc = ChatClient.Connect(client.Host, client.Port, client.Password); }
                    catch (Exception e)
                    {
                        Dispatcher.BeginInvoke((Action)delegate
                        {
                            notice = "发送失败：" + e.Message;
                            noticeUntil = DateTime.Now.AddSeconds(8);
                            dragSendActive = false;
                            ShowTransfer("发送失败：" + e.Message, 0, false);
                            HideTransferSoon(5000);
                        });
                        return;
                    }
                    ChatClient created = cc;
                    // 必须同步挂上事件再发：否则首个文件可能在 UI 订阅前就发完，
                    // SendProgress/SendDone 全丢，进度条停住。
                    try { Dispatcher.Invoke((Action)delegate { AttachChatClient(created); }); }
                    catch (Exception) { }
                }
                if (disposed) return;
                try
                {
                    // 单文件：按落点模拟拖放；目录：递归落盘到远端桌面，保持目录树。
                    // onQueued 在发送线程启动前把 id 交给 UI，用于过滤本次拖拽的进度事件。
                    if (dirMk.Count > 0)
                    {
                        // 先把目录树建出来（mkdir 幂等），再发文件；空目录因此也能保留。
                        cc.SendDirectories(dirMk.ToArray());
                    }
                    if (singleFiles.Count > 0)
                    {
                        cc.SendFiles(singleFiles.ToArray(), x, y, null, delegate(int[] ids)
                        {
                            try { Dispatcher.Invoke((Action)delegate { RegisterForwardIds(ids, singleFiles); }); }
                            catch (Exception) { }
                        });
                    }
                    if (dirFiles.Count > 0)
                    {
                        cc.SendFiles(dirFiles.ToArray(), int.MinValue, 0, dirRels.ToArray(), delegate(int[] ids)
                        {
                            try { Dispatcher.Invoke((Action)delegate { RegisterForwardIds(ids, dirFiles); }); }
                            catch (Exception) { }
                        });
                    }
                }
                catch (Exception e)
                {
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        dragSendActive = false;
                        ShowTransfer("发送失败：" + e.Message, 0, false);
                        HideTransferSoon(5000);
                    });
                }
            });
        }

        /// <summary>
        /// 同一批剪贴板内容里的相对路径去重：不同目录下的同名文件不能都叫"报告.xlsx"，
        /// 否则接收端后一份会覆盖前一份（F1）。目录项以 '/' 结尾，改名保留后缀。
        /// </summary>
        static string UniqueRelName(List<string> used, string rel)
        {
            rel = (rel ?? "").Replace('\\', '/');
            bool dir = rel.EndsWith("/");
            string body = dir ? rel.Substring(0, rel.Length - 1) : rel;
            int slash = body.LastIndexOf('/');
            string dirPart = slash >= 0 ? body.Substring(0, slash + 1) : "";
            string name = slash >= 0 ? body.Substring(slash + 1) : body;
            string ext = dir ? "" : Path.GetExtension(name);
            string stem = dir ? name : name.Substring(0, name.Length - ext.Length);
            string candidate = rel;
            int n = 1;
            while (used.Exists(delegate(string x)
            {
                // 目录项带结尾 '/'，与同名文件在 Windows 上仍会冲突：去掉斜杠比较。
                return string.Equals(x.TrimEnd('/'), candidate.TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase);
            }))
            {
                candidate = dirPart + stem + " (" + (n++) + ")" + ext + (dir ? "/" : "");
            }
            used.Add(candidate);
            return candidate;
        }

        /// <summary>自检用：同批两次同名相对路径去重结果。</summary>
        internal static string DebugUniqueRelName(string first, string second)
        {
            List<string> used = new List<string>();
            string a = UniqueRelName(used, first);
            string b = UniqueRelName(used, second);
            return a + "|" + b;
        }

        /// <summary>
        /// 剪贴板版本：目录项 rel 以 '/' 结尾（接收端据此重建目录树）。
        /// 不能复用 CollectFiles——那个只收文件，用于正向拖拽。
        /// </summary>
        static void CollectClipTree(string dir, string relDir, List<string> files, List<string> rels)
        {
            try
            {
                foreach (string f in Directory.EnumerateFiles(dir))
                {
                    try
                    {
                        // 跳过 junction/符号链接，和被动端 CollectClip 对齐
                        if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0) continue;
                        files.Add(f);
                        rels.Add(relDir + "/" + Path.GetFileName(f));
                    }
                    catch (Exception) { }
                }
                foreach (string d in Directory.EnumerateDirectories(dir))
                {
                    try
                    {
                        if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue;
                        string name = Path.GetFileName(d);
                        files.Add(d);
                        rels.Add(relDir + "/" + name + "/");
                        CollectClipTree(d, relDir + "/" + name, files, rels);
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        /// <summary>递归收集目录下的文件，rels 与 files 一一对应；dirs 收集目录树（含空目录，F7）。</summary>
        static void CollectFiles(string dir, string relDir, List<string> files, List<string> rels,
            List<string> dirs)
        {
            try
            {
                dirs.Add(relDir + "/");
                foreach (string f in Directory.EnumerateFiles(dir))
                {
                    files.Add(f);
                    rels.Add(relDir + "/" + Path.GetFileName(f));
                }
                foreach (string d in Directory.EnumerateDirectories(dir))
                {
                    CollectFiles(d, relDir + "/" + Path.GetFileName(d), files, rels, dirs);
                }
            }
            catch (Exception) { }
        }

        void OpenChat()
        {
            if (disposed) return;
            if (chatWindow != null) { chatWindow.Activate(); return; }
            ChatClient cc = chatClient;
            if (cc == null)
            {
                if (chatConnecting) return;
                chatConnecting = true;
                notice = "正在连接聊天通道…";
                noticeUntil = DateTime.Now.AddSeconds(6);
                Task.Run((Action)delegate
                {
                    ChatClient created = null;
                    try { created = ChatClient.Connect(client.Host, client.Port, client.Password); }
                    catch (Exception e) { Log.Write("chat channel: " + e.Message); }
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        chatConnecting = false;
                        if (created == null)
                        {
                            notice = "聊天通道连接失败";
                            noticeUntil = DateTime.Now.AddSeconds(8);
                            return;
                        }
                        if (disposed) { created.Dispose(); return; }
                        AttachChatClient(created);
                        OpenChat();
                    });
                });
                return;
            }
            chatWindow = new ChatWindow(cc, client.Host + ":" + client.Port);
            chatWindow.Owner = this;
            chatWindow.Closed += delegate { chatWindow = null; };
            chatWindow.Show();
            cc.OpenChat("SpanScreen 控制端");
        }

        /// <summary>
        /// 关窗前把帧缓冲快照交给后台线程生成缩略图。
        /// 只在真实会话结束时抓，不做周期性/后台定时抓图（会占被控端连接配额）。
        /// </summary>
        void CaptureThumbnail()
        {
            if (!ThumbCache.Enabled) return;
            try
            {
                Framebuffer fb = client != null ? client.Framebuffer : null;
                if (fb == null) return;
                int w, h;
                byte[] copy;
                lock (fb.Sync)
                {
                    if (subscreen && subW > 0 && subH > 0 &&
                        subX >= 0 && subY >= 0 && subX + subW <= fb.Width && subY + subH <= fb.Height)
                    {
                        // 副屏只读时桌面其余部分可能从未更新过，缩略图只取当前区域。
                        w = subW;
                        h = subH;
                        copy = new byte[w * h * 4];
                        for (int row = 0; row < h; row++)
                            Buffer.BlockCopy(fb.DisplayPixels, ((subY + row) * fb.Width + subX) * 4,
                                copy, row * w * 4, w * 4);
                    }
                    else
                    {
                        w = fb.Width;
                        h = fb.Height;
                        if (w <= 0 || h <= 0 || fb.DisplayPixels == null) return;
                        copy = new byte[fb.DisplayPixels.Length];
                        Buffer.BlockCopy(fb.DisplayPixels, 0, copy, 0, copy.Length);
                    }
                }
                string addr = client.Host + ":" + client.Port;
                Task.Run(delegate { ThumbCache.Save(addr, copy, w, h); });
            }
            catch (Exception) { }
        }

        void UpdateCursorBitmap()
        {
            CursorInfo c = client.Cursor;
            if (c == null || c.Width <= 0 || c.Height <= 0)
            {
                hasCursor = false;
                cursorImage.Source = null;
                cursorLayer.Visibility = Visibility.Collapsed;
                if (subscreen) HideCursorOverlay();
                else image.Cursor = Cursors.Arrow;
                return;
            }
            try
            {
                BitmapSource bmp = BitmapSource.Create(c.Width, c.Height, 96, 96, PixelFormats.Bgra32, null, c.Bgra, c.Width * 4);
                bmp.Freeze();
                cursorImage.Source = bmp;
                hasCursor = true;
                // 不要在这里直接设 None：鼠标在画面外时会 None→Arrow 闪一下，
                // 统一交给 UpdateCursorOverlay 按 mouseOverContent 决定。
                UpdateCursorOverlay();
            }
            catch (Exception) { }
        }

        /// <summary>隐藏远端光标叠层时，必须把系统光标恢复成箭头；只读副屏内则保持隐藏。</summary>
        void HideCursorOverlay()
        {
            cursorLayer.Visibility = Visibility.Collapsed;
            // 关键：CaptureMouse 期间 image.Cursor 会作用到整屏。
            // 拖出画面边界还留着 Cursors.None，本机鼠标会彻底消失（只剩叠层也藏了）。
            // 副屏只读时鼠标不应伪装成主机鼠标：画面内始终隐藏本地箭头，
            // 主机鼠标在区域外时也不画任何光标（与真实第二块屏一致）。
            Cursor desired = (subscreen && image.IsMouseOver) ? Cursors.None : Cursors.Arrow;
            if (image.Cursor != desired) image.Cursor = desired;
        }

        void UpdateCursorOverlay()
        {
            if (!hasCursor || cursorImage.Source == null || image.Visibility != Visibility.Visible)
            {
                HideCursorOverlay();
                return;
            }
            CursorInfo c = client.Cursor;
            if (c == null) { HideCursorOverlay(); return; }
            double elW = image.ActualWidth;
            double elH = image.ActualHeight;
            if (elW <= 0 || elH <= 0) { HideCursorOverlay(); return; }
            Point origin = image.TranslatePoint(new Point(0, 0), view);

            if (subscreen)
            {
                if (!remotePointerValid) { HideCursorOverlay(); return; }
                int vx = VisibleX;
                int vy = VisibleY;
                int vw = VisibleW;
                int vh = VisibleH;
                int rx = remotePointerX - vx;
                int ry = remotePointerY - vy;
                // 主机鼠标不在请求的虚拟屏里：不显示任何光标，避免把本地箭头误当成主机鼠标。
                if (vw <= 0 || vh <= 0 || rx < 0 || ry < 0 || rx >= vw || ry >= vh)
                {
                    HideCursorOverlay();
                    return;
                }
                double scale = elW / vw;
                double x = origin.X + rx * scale - c.HotspotX * scale;
                double y = origin.Y + ry * scale - c.HotspotY * scale;
                cursorImage.Width = Math.Max(1, c.Width * scale);
                cursorImage.Height = Math.Max(1, c.Height * scale);
                Canvas.SetLeft(cursorImage, x);
                Canvas.SetTop(cursorImage, y);
                cursorLayer.Visibility = Visibility.Visible;
                if (image.Cursor != Cursors.None) image.Cursor = Cursors.None;
                return;
            }

            if (!mouseOverContent)
            {
                HideCursorOverlay();
                return;
            }
            if (client.Width <= 0) { HideCursorOverlay(); return; }
            double normalScale = elW / client.Width;
            double nx = origin.X + lastX * normalScale - c.HotspotX * normalScale;
            double ny = origin.Y + lastY * normalScale - c.HotspotY * normalScale;
            cursorImage.Width = Math.Max(1, c.Width * normalScale);
            cursorImage.Height = Math.Max(1, c.Height * normalScale);
            Canvas.SetLeft(cursorImage, nx);
            Canvas.SetTop(cursorImage, ny);
            cursorLayer.Visibility = Visibility.Visible;
            if (image.Cursor != Cursors.None) image.Cursor = Cursors.None;
        }

        static bool IsLocalHost(string host)
        {
            try
            {
                if (string.IsNullOrEmpty(host)) return false;
                IPAddress[] targets = Dns.GetHostAddresses(host);
                foreach (IPAddress t in targets)
                {
                    if (IPAddress.IsLoopback(t)) return true;
                    foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (ni.OperationalStatus != OperationalStatus.Up) continue;
                        foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                        {
                            if (ua.Address.Equals(t)) return true;
                        }
                    }
                }
            }
            catch (Exception) { }
            return false;
        }

        void SetLocalClipboard(string text)
        {
            if (!clipboardSync || text == null) return;
            try
            {
                Clipboard.SetText(text);
                lastClipboard = text;
                lastClipRich = "";
                lastClipImageHash = "";
                lastClipSeq = NativeClipboardWpf.GetClipboardSequenceNumber();
            }
            catch (Exception) { }
        }

        /// <summary>写富文本剪贴板：同时放富格式与纯文本，粘到记事本也不会丢内容。</summary>
        void SetLocalClipboardRich(int format, string plain, string rich)
        {
            if (!clipboardSync || string.IsNullOrEmpty(rich)) return;
            try
            {
                DataObject dobj = new DataObject();
                if (format == 4) dobj.SetData(DataFormats.Rtf, rich);
                else dobj.SetData(DataFormats.Html, ClipHtml.Build(rich));
                if (!string.IsNullOrEmpty(plain)) dobj.SetData(DataFormats.UnicodeText, plain);
                Clipboard.SetDataObject(dobj, true);
                lastClipboard = plain ?? "";
                lastClipRich = HashBytes(Encoding.UTF8.GetBytes(rich));
                lastClipImageHash = "";
                lastClipSeq = NativeClipboardWpf.GetClipboardSequenceNumber();
            }
            catch (Exception e) { Log.Write("clipboard set rich: " + e.Message); }
        }

        void SetLocalClipboardImage(byte[] png)
        {
            if (!clipboardSync || png == null || png.Length == 0) return;
            if (PngTooLarge(png)) return;
            try
            {
                BitmapImage bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.StreamSource = new MemoryStream(png);
                bi.EndInit();
                bi.Freeze();
                Clipboard.SetImage(bi);
                lastClipImageHash = HashBytes(png);
                lastClipboard = "";
                lastClipRich = "";
                lastClipSeq = NativeClipboardWpf.GetClipboardSequenceNumber();
            }
            catch (Exception) { }
        }
        static bool PngTooLarge(byte[] png)
        {
            if (png == null || png.Length < 24) return true;
            if (png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47) return true;
            uint w = (uint)((png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19]);
            uint h = (uint)((png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23]);
            return w == 0 || h == 0 || (long)w * h > 16000000;
        }
    }
}
