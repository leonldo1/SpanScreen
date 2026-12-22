using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using NewLanVnc;

namespace NewLanVncViewer
{
    /// <summary>
    /// 远程控制窗的"外框"：悬浮工具栏（分组）、左下状态胶囊 + 连接信息面板、
    /// 顶部消息区（通知 / 传输进度）、右下键盘捕获胶囊、更多菜单。
    ///
    /// 单独放在 partial 文件里，避免把 3600 行的看屏/输入逻辑搅在一起。
    /// 主题切换时整块重建（画面、光标层、覆盖层不动）。
    /// </summary>
    internal sealed partial class ViewerWindow
    {
        // ---- 新 chrome ----
        Grid chrome;                       // 覆盖层容器（工具栏/胶囊/消息区）
        // 空闲/引导时长的唯一来源（与设计稿对齐：3 秒进入空闲，引导 8 秒自动收起）。
        const int IdleFadeSeconds = 3;
        const int CoachSeconds = 8;

        Canvas menuLayer;                  // 菜单画布
        Border pill;                       // 左下状态胶囊
        TextBlock pillSec;
        TextBlock pillFps;
        TextBlock pillKb;
        TextBlock pillMode;
        StackPanel blStack;                // 左下竖向堆叠：面板 / 本机被查看 / 胶囊
        Border pillLocal;                  // "本机正在被查看"提示
        TextBlock pillLocalText;
        Border infoPanel;                  // 连接信息面板
        StackPanel infoRows;
        StackPanel notes;                  // 顶部消息区
        Border noteBar;
        TextBlock noteText;
        Button noteAction;
        Action noticeAction;
        string noticeActionText;
        // 顶部模式横幅（副屏只读 / 扩展屏）：替代原来的左上角标和居中卡片。
        Border subscreenBanner;
        TextBlock subscreenBannerText;
        Border extensionBanner;
        TextBlock extensionBannerText;
        Border extensionSharpSwitch;
        Border kbdChip;
        TextBlock kbdText;
        UiKit.Menu moreMenu;
        Button segFit, segOne;
        Button toolKbd, toolClip, toolSas, toolChat, toolAudio, toolMode, toolMore, toolDisconnect;
        Button toolFull;
        Button toolQuick1, toolQuick2;   // 工具栏快捷启动 1/2（替代原「画质」按钮的位置）
        ScrollViewer toolbarScroll;       // 窄窗横向滚动兜底
        Border toolbarHost;
        readonly List<Button> toolbarTextButtons = new List<Button>();
        bool toolbarCompactHooked;
        bool toolbarCompact;
        Border tbHandle;
        Border coach;
        DispatcherTimer coachTimer;
        bool docShotMode;                 // 文档截图：把明文会话的禁用项临时当成正常 TLS 会话
        bool? lastFullscreenShown;
        TextBox zoomBoxField;   // 工具栏缩放框（字段化以便与 ApplyMode 同步）
        bool chromeHooked;
        double perfFpsShown;
        DispatcherTimer localWatch;
        int localViewers;
        DispatcherTimer idleTimer;
        bool idleHooked;
        bool chromeIdle;
        bool showCornerOverlays = true;
        bool cornerOverlayInit;
        TranslateTransform blDragTransform;
        TranslateTransform kbdDragTransform;

        /// <summary>构造末尾调用：建 chrome（工具栏替换 topBar 的子元素，其余叠在画面上）。</summary>
        void BuildChrome()
        {
            if (!cornerOverlayInit)
            {
                cornerOverlayInit = true;
                showCornerOverlays = ViewerSettings.ReadFlag("show_corner_overlays", true);
            }
            if (chrome == null)
            {
                // 关键：Background 必须是 null 才是"鼠标穿透"。
                // Brushes.Transparent 在 WPF 里是实心命中层，会把整块画面的鼠标事件全吃掉
                //（表现就是"远程画面点不动，重连也没用"）。子元素（工具栏/胶囊/横幅）自己可命中。
                chrome = new Grid();
                chrome.Background = null;
                Panel.SetZIndex(chrome, 120);
                view.Children.Add(chrome);

                menuLayer = new Canvas();
                menuLayer.Background = null;          // 平时不拦鼠标
                Panel.SetZIndex(menuLayer, 140);
                view.Children.Add(menuLayer);

                moreMenu = new UiKit.Menu(menuLayer);
            }
            chrome.Children.Clear();
            // 主题重建会替换工具栏按钮；先把旧锚点上的菜单收起，避免 shownAnchor 失效。
            if (moreMenu != null) moreMenu.Hide();

            BuildToolbar();
            BuildNotes();
            BuildPill();
            BuildInfoPanel();
            BuildKbdChip();
            BuildHandleAndCoach();

            // 传输进度条原来在画面底部，移到顶部消息区下方（与通知同一列）。
            if (transferPanel != null)
            {
                if (transferPanel.Parent is Panel) ((Panel)transferPanel.Parent).Children.Remove(transferPanel);
                transferPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
                transferPanel.VerticalAlignment = VerticalAlignment.Top;
                transferPanel.Margin = new Thickness(0, 8, 0, 0);
                transferPanel.MinWidth = 0;
                transferPanel.MaxWidth = double.PositiveInfinity;
                transferPanel.Background = Theme.Brush("glass2");
                transferPanel.BorderBrush = Theme.Brush("glassBorder");
                notes.Children.Add(transferPanel);
            }

            if (!chromeHooked)
            {
                chromeHooked = true;
                Theme.Changed += OnThemeChanged;
                Closed += delegate
                {
                    Theme.Changed -= OnThemeChanged;
                    if (idleTimer != null) idleTimer.Stop();
                    if (localWatch != null) localWatch.Stop();
                };
            }

            StartLocalWatch();
            HookIdleFade();
            SetChromeIdle(chromeIdle);
        }

        /// <summary>鼠标静止 3 秒后把悬浮胶囊变淡，避免挡住远端任务栏/内容。</summary>
        void HookIdleFade()
        {
            if (idleHooked) return;
            idleHooked = true;
            idleTimer = new DispatcherTimer();
            idleTimer.Interval = TimeSpan.FromSeconds(IdleFadeSeconds);
            idleTimer.Tick += delegate(object s, EventArgs e)
            {
                idleTimer.Stop();
                SetChromeIdle(true);
            };
            if (view != null)
            {
                view.PreviewMouseMove += delegate
                {
                    SetChromeIdle(false);
                    if (idleTimer != null) { idleTimer.Stop(); idleTimer.Start(); }
                };
            }
            idleTimer.Start();
        }

        void SetChromeIdle(bool idle)
        {
            chromeIdle = idle;
            // 只淡背景，不淡文字：叠在远端画面上时 ovDim 文字仍需可读。
            if (pill != null) pill.Background = Theme.Brush(idle ? "ovBgIdle" : "ovBg");
            if (kbdChip != null) kbdChip.Background = Theme.Brush(idle ? "ovBgIdle" : "ovBg");
            if (pillLocal != null) pillLocal.Background = Theme.Brush(idle ? "ovBgIdle" : "ovBg");
        }

        // ---------------- 自检钩子 ----------------
        /// <summary>自检：菜单能打开（TransformToVisual 路径）且不抛异常。</summary>
        internal void DebugExerciseMenus()
        {
            // 菜单锚点在工具栏里；工具栏默认折叠，先展开并跑一次布局，
            // 否则 ScrollViewer 模板尚未应用，锚点还没进入可视树。
            ShowTopBar();
            UpdateLayout();
            OpenModeMenu();
            if (!moreMenu.IsOpenFor(toolMode))
                throw new InvalidOperationException("mode menu did not open");
            // 同一锚点再点一次必须收起（用户反馈的"只能展开、收不回去"）。
            OpenModeMenu();
            if (moreMenu.IsOpenFor(toolMode))
                throw new InvalidOperationException("mode menu did not toggle closed");
            OpenMoreMenu();
            if (!moreMenu.IsOpenFor(toolMore))
                throw new InvalidOperationException("more menu did not open");
            OpenMoreMenu();
            if (moreMenu.IsOpenFor(toolMore))
                throw new InvalidOperationException("more menu did not toggle closed");
        }

        /// <summary>自检：按给定视口宽度直接跑一次收起/恢复逻辑（窗口尺寸消息在离屏检查里不投递）。</summary>
        internal void DebugApplyCompactWidth(double width)
        {
            ApplyToolbarCompact(width > 0 && width < 1180);
        }

        /// <summary>自检：窄窗下工具栏文字是否全部收起（只剩图标）。</summary>
        internal bool DebugToolbarCompact()
        {
            if (toolbarTextButtons.Count == 0) return false;
            for (int i = 0; i < toolbarTextButtons.Count; i++)
            {
                Button b = toolbarTextButtons[i];
                TextBlock t = b == null ? null : b.Tag as TextBlock;
                if (t != null && t.Visibility != Visibility.Collapsed) return false;
            }
            return true;
        }

        /// <summary>自检：宽窗下工具栏文字是否全部恢复。</summary>
        internal bool DebugToolbarExpanded()
        {
            if (toolbarTextButtons.Count == 0) return false;
            for (int i = 0; i < toolbarTextButtons.Count; i++)
            {
                Button b = toolbarTextButtons[i];
                TextBlock t = b == null ? null : b.Tag as TextBlock;
                if (t != null && t.Visibility != Visibility.Visible) return false;
            }
            return true;
        }

        /// <summary>自检：左下三层（连接信息 / 本机被查看 / 状态胶囊）必须纵向排列，不重叠。</summary>
        internal bool DebugBottomLayersDoNotOverlap()
        {
            if (chrome == null || infoPanel == null || pillLocal == null || pill == null) return false;
            Visibility oldInfo = infoPanel.Visibility;
            Visibility oldLocal = pillLocal.Visibility;
            Visibility oldPill = pill.Visibility;
            try
            {
                pill.Visibility = Visibility.Visible;
                infoPanel.Visibility = Visibility.Visible;
                FillInfoPanel();
                pillLocalText.Text = "本机正在被查看（1）";
                pillLocal.Visibility = Visibility.Visible;
                UpdateLayout();

                Rect info = BoundsInChrome(infoPanel);
                Rect local = BoundsInChrome(pillLocal);
                Rect pillRect = BoundsInChrome(pill);
                if (info.Height <= 0 || local.Height <= 0 || pillRect.Height <= 0) return false;
                return info.Bottom <= local.Top + 0.5 && local.Bottom <= pillRect.Top + 0.5;
            }
            finally
            {
                infoPanel.Visibility = oldInfo;
                pillLocal.Visibility = oldLocal;
                pill.Visibility = oldPill;
                UpdateLayout();
            }
        }

        /// <summary>自检：工具栏展开时，左右空白处（与工具栏同一 Y 轴）不能被 topBar 或 toolbarScroll 拦截命中。</summary>
        internal bool DebugTopBarSideHitTestPassesThrough()
        {
            if (view == null || topBar == null || toolbarHost == null) return false;
            ShowTopBar();
            UpdateLayout();
            double vw = view.ActualWidth;
            double tw = topBar.ActualWidth;
            if (vw <= 0 || tw <= 0) return false;
            if (vw >= 1200 && tw >= vw - 20) return false;
            Point hostPos = toolbarHost.TransformToAncestor(view).Transform(new Point(0, 0));
            double testY = hostPos.Y + Math.Min(16, toolbarHost.ActualHeight / 2);
            double leftX = Math.Max(4, hostPos.X - 24);
            double rightX = Math.Min(vw - 4, hostPos.X + toolbarHost.ActualWidth + 24);
            if (leftX >= hostPos.X - 2 || rightX <= hostPos.X + toolbarHost.ActualWidth + 2) return true;
            return !HitsTopBar(new Point(leftX, testY)) && !HitsTopBar(new Point(rightX, testY));
        }

        bool HitsTopBar(Point pt)
        {
            HitTestResult hit = VisualTreeHelper.HitTest(view, pt);
            DependencyObject cur = hit == null ? null : hit.VisualHit;
            while (cur != null)
            {
                if (cur == topBar || cur == toolbarScroll) return true;
                cur = VisualTreeHelper.GetParent(cur);
            }
            return false;
        }

        Rect BoundsInChrome(FrameworkElement el)
        {
            Point p = el.TransformToAncestor(chrome).Transform(new Point(0, 0));
            return new Rect(p.X, p.Y, el.ActualWidth, el.ActualHeight);
        }

        /// <summary>自检：显示工具栏并展开「更多」，供离屏截图核对布局。</summary>
        internal void DebugShowToolbarAndMore()
        {
            ShowTopBar();
            // 刚设为 Visible 时布局还没跑，toolMore 的 ActualWidth/坐标仍是 0，
            // 菜单会贴到左上角；先强制布局再定位。
            UpdateLayout();
            OpenMoreMenu();
            UpdateLayout();
        }

        /// <summary>自检：只显示工具栏（不展开菜单），供文档截图。</summary>
        internal void DebugShowToolbarOnly()
        {
            ShowTopBar();
            UpdateLayout();
        }

        /// <summary>自检：显示工具栏并展开「模式」菜单。</summary>
        internal void DebugShowToolbarAndMode()
        {
            ShowTopBar();
            UpdateLayout();
            if (!moreMenu.IsOpenFor(toolMode))
            {
                if (menuLayer != null) { menuLayer.IsEnabled = true; menuLayer.Opacity = 1.0; }
                if (chrome != null) chrome.IsEnabled = true;
                OpenModeMenu();
                // 文档截图不展示“扩展屏/清晰优先”的禁用态，统一画成可选。
                moreMenu.DebugEnableAll();
                UpdateLayout();
            }
        }

        /// <summary>
        /// 文档截图：隐藏远端画面/提示/胶囊，换成纯色底，并强制启用明文下被禁用的按钮，
        /// 让工具栏看起来像正常 TLS 会话（实际仍是回环明文，只用于出图）。
        /// </summary>
        internal void DebugPrepareDocShot()
        {
            try
            {
                docShotMode = true;
                if (renderTimer != null) renderTimer.Stop();
                // 深色主题出图用深色画布，否则工具栏/菜单是深色的、背景却是浅灰。
                Color canvasColor = Theme.IsDark
                    ? Theme.ColorOf("bg")
                    : Color.FromRgb(0xE9, 0xED, 0xF3);
                SolidColorBrush canvas = new SolidColorBrush(canvasColor);
                // Window/根面板/view 三层都设成浅色：只改 view 时，Window 的黑色背景
                // 仍会从边角透出来（实测出图是纯黑）。
                Background = canvas;
                if (Content is Panel) ((Panel)Content).Background = canvas;
                if (view != null) view.Background = canvas;
                // ScrollViewer 是 view 里最大的一层不透明黑底，必须一起换掉。
                if (scroll != null) scroll.Background = canvas;
                if (image != null)
                {
                    image.Source = null;
                    image.Visibility = Visibility.Collapsed;
                }
                if (cursorLayer != null) cursorLayer.Visibility = Visibility.Collapsed;
                if (notes != null) notes.Visibility = Visibility.Collapsed;
                if (tbHandle != null) tbHandle.Visibility = Visibility.Collapsed;
                if (coach != null) coach.Visibility = Visibility.Collapsed;
                if (coachTimer != null) coachTimer.Stop();
                if (pill != null) pill.Visibility = Visibility.Collapsed;
                if (pillLocal != null) pillLocal.Visibility = Visibility.Collapsed;
                if (kbdChip != null) kbdChip.Visibility = Visibility.Collapsed;
                if (reconnectOverlay != null) reconnectOverlay.Visibility = Visibility.Collapsed;
                if (transferPanel != null) transferPanel.Visibility = Visibility.Collapsed;
                // 回环会话是明文，BuildToolbar 会禁用聊天/剪贴板/SAS；出图时恢复成正常会话的样子。
                if (toolSas != null) toolSas.IsEnabled = true;
                if (toolChat != null) toolChat.IsEnabled = true;
                if (toolAudio != null) toolAudio.IsEnabled = true;
                if (toolClip != null) toolClip.IsEnabled = true;
                if (toolKbd != null) toolKbd.IsEnabled = true;
                // 快捷按钮名字来自用户 viewer.ini（可能是历史乱码），出图用固定演示名。
                SetToolButtonText(toolQuick1, "浏览器");
                SetToolButtonText(toolQuick2, "共享文件夹");
                UpdateLayout();
            }
            catch (Exception) { }
        }

        /// <summary>文档截图：工具栏按钮与当前菜单相对窗口内容的坐标（DIP）。</summary>
        internal Dictionary<string, double[]> DebugRects()
        {
            Dictionary<string, double[]> d = new Dictionary<string, double[]>();
            AddDocRect(d, "fit", segFit);
            AddDocRect(d, "one", segOne);
            AddDocRect(d, "zoom", zoomBoxField);
            AddDocRect(d, "kbd", toolKbd);
            AddDocRect(d, "clip", toolClip);
            AddDocRect(d, "sas", toolSas);
            AddDocRect(d, "chat", toolChat);
            AddDocRect(d, "audio", toolAudio);
            AddDocRect(d, "quick1", toolQuick1);
            AddDocRect(d, "quick2", toolQuick2);
            AddDocRect(d, "mode", toolMode);
            AddDocRect(d, "full", toolFull);
            AddDocRect(d, "more", toolMore);
            AddDocRect(d, "disconnect", toolDisconnect);
            if (moreMenu.IsOpen) AddDocRect(d, "menu", moreMenu.RootElement);
            return d;
        }

        void AddDocRect(Dictionary<string, double[]> d, string name, FrameworkElement el)
        {
            if (el == null || Content == null) return;
            try
            {
                if (el.ActualWidth <= 0 || el.ActualHeight <= 0) return;
                FrameworkElement content = Content as FrameworkElement;
                if (content == null) return;
                Point p = el.TransformToVisual(content).Transform(new Point(0, 0));
                d[name] = new double[] { p.X, p.Y, el.ActualWidth, el.ActualHeight };
            }
            catch (Exception) { }
        }

        /// <summary>自检：画面中心的鼠标命中的是 image，而不是被覆盖层挡住。</summary>
        internal bool DebugHitTestPassesToImage()
        {
            if (image == null || view == null) return false;
            if (view.ActualWidth <= 0 || view.ActualHeight <= 0) return false;
            System.Windows.Media.HitTestResult r = VisualTreeHelper.HitTest(
                view, new Point(view.ActualWidth / 2, view.ActualHeight / 2));
            if (r == null) return false;
            DependencyObject o = r.VisualHit;
            while (o != null)
            {
                if (ReferenceEquals(o, image)) return true;
                o = VisualTreeHelper.GetParent(o);
            }
            return false;
        }

        void OnThemeChanged()
        {
            if (disposed) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (!disposed) BuildChrome();
                }));
            }
            catch (Exception) { }
        }

        // ------------------------------------------------------------------
        // 工具栏
        // ------------------------------------------------------------------
        void BuildToolbar()
        {
            toolbarTextButtons.Clear();
            StackPanel groups = new StackPanel();
            groups.Orientation = Orientation.Horizontal;
            groups.VerticalAlignment = VerticalAlignment.Center;

            // ---- 视图 ----
            segFit = SegButton("适应", delegate { SetMode(ViewMode.Fit); });
            segOne = SegButton("1:1", delegate { SetMode(ViewMode.Actual); });
            // 「填充」已删除：双屏 3840 宽进单屏会被居中裁掉左右且滚动条被禁用，远程办公无实用价值。
            Border seg = new Border();
            seg.Background = Theme.Brush("seg");
            seg.CornerRadius = new CornerRadius(Theme.RBtn);
            seg.Padding = new Thickness(2);
            StackPanel segRow = new StackPanel();
            segRow.Orientation = Orientation.Horizontal;
            segRow.Children.Add(segFit);
            segRow.Children.Add(segOne);
            seg.Child = segRow;
            groups.Children.Add(seg);

            TextBox zbox;
            Button zminus, zplus;
            StackPanel stepper = UiKit.ZoomStepper(out zbox, out zminus, out zplus);
            zoomBoxField = zbox;
            stepper.Margin = new Thickness(6, 0, 0, 0);
            zbox.Text = zoomText.Text;
            zbox.ToolTip = "可直接输入 25%–400%，Enter 生效；Ctrl+滚轮 也可缩放";
            zbox.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter)
                {
                    zoomText.Text = zbox.Text;   // 交给原来的提交逻辑（它读 zoomText）
                    OnZoomTextKeyDown(zoomText, e);
                    e.Handled = true;
                }
            };
            zbox.LostFocus += delegate
            {
                zoomText.Text = zbox.Text;
                CommitZoomText();
            };
            zminus.Click += delegate { ZoomStep(-1); SyncZoomBox(zbox); };
            zplus.Click += delegate { ZoomStep(1); SyncZoomBox(zbox); };
            zbox.Tag = "zoombox";
            groups.Children.Add(stepper);

            groups.Children.Add(ToolSep());

            // ---- 输入 ----
            toolKbd = UiKit.Toggle("keyboard", "键盘", "键盘已捕获 · 点击释放（Ctrl+Alt+Shift+F12）", keyboardCaptured);
            toolKbd.Click += delegate
            {
                if (subscreen) return;
                if (keyboardCaptured) ReleaseKeyboard();
                else { keyboardCaptured = true; image.Focus(); }
                SyncInputToggles();
            };
            groups.Children.Add(toolKbd);

            toolClip = UiKit.Toggle("clipboard", "剪贴板", "剪贴板同步（默认关闭）", clipboardSync);
            toolClip.Click += delegate
            {
                if (subscreen || client.Plain) return;
                chkClip.IsChecked = !(chkClip.IsChecked == true);
                SyncInputToggles();
            };
            RegisterToggleLabel(toolKbd);
            RegisterToggleLabel(toolClip);
            groups.Children.Add(toolClip);

            toolSas = ToolButton("lock", "Ctrl+Alt+Del", "让被控端发送 Ctrl+Alt+Del（服务模式下可进入登录/锁屏界面）",
                delegate { SendSas(); });
            groups.Children.Add(toolSas);

            groups.Children.Add(ToolSep());
            // ---- 协作 ----
            toolChat = ToolButton("chat", "聊天", "聊天 / 传文件", delegate { OpenChat(); });
            groups.Children.Add(toolChat);

            toolAudio = ToolButton("volume", "语音", "远程音频（听主机声音 / 传本机麦克风到主机会议 · 右键快速闭麦）",
                delegate { OpenAudio(); });
            toolAudio.MouseRightButtonUp += delegate
            {
                if (audioClient != null && audioClient.IsConnected && audioClient.UplinkEnabled)
                {
                    audioClient.SetMicMuted(!audioClient.MicMuted);
                    notice = audioClient.MicMuted ? "远程麦克风已闭麦" : "远程麦克风已开麦";
                    noticeUntil = DateTime.Now.AddSeconds(3);
                    RefreshAudioButton();
                }
            };
            groups.Children.Add(toolAudio);

            // 快捷启动 1/2：放在原「画质」按钮的位置（画质已移入「更多」）。
            // 左键执行、右键编辑；右侧小箭头打开「执行 / 设置…」。
            toolQuick1 = ToolButton(QuickToolIcon(1), QuickToolLabel(1),
                QuickToolTip(1), delegate { RunQuick(1); }, true);
            toolQuick1.MouseRightButtonUp += delegate { ShowQuickMenu(toolQuick1, 1); };
            toolQuick1.PreviewMouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (toolQuick1.ActualWidth > 0 &&
                    e.GetPosition(toolQuick1).X > toolQuick1.ActualWidth - 20)
                {
                    e.Handled = true;
                    ShowQuickMenu(toolQuick1, 1);
                }
            };
            groups.Children.Add(toolQuick1);
            toolQuick2 = ToolButton(QuickToolIcon(2), QuickToolLabel(2),
                QuickToolTip(2), delegate { RunQuick(2); }, true);
            toolQuick2.MouseRightButtonUp += delegate { ShowQuickMenu(toolQuick2, 2); };
            toolQuick2.PreviewMouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (toolQuick2.ActualWidth > 0 &&
                    e.GetPosition(toolQuick2).X > toolQuick2.ActualWidth - 20)
                {
                    e.Handled = true;
                    ShowQuickMenu(toolQuick2, 2);
                }
            };
            groups.Children.Add(toolQuick2);

            toolMode = ToolButton("displays", "模式", "显示模式：副屏只读 / 作为扩展屏", delegate { OpenModeMenu(); }, true);
            groups.Children.Add(toolMode);

            groups.Children.Add(ToolSep());

            // 全屏是高频操作，直接放工具栏（也在"更多"里保留一份）。
            toolFull = ToolButton("fullscreen", "全屏", "全屏 / 退出全屏（F11）", delegate { ToggleFullscreen(); });
            groups.Children.Add(toolFull);

            toolMore = UiKit.IconButton("more", "更多", BtnKind.Ghost, BtnSize.Md);
            toolMore.Width = Theme.HMd;
            toolMore.Click += delegate { OpenMoreMenu(); };
            groups.Children.Add(toolMore);

            groups.Children.Add(ToolSep());

            toolDisconnect = ToolButton("power", "断开", "断开连接（会先确认）",
                delegate { ConfirmDisconnect(); });
            // ToolButton 的内容自建 TextBlock/图标，外层 Foreground 覆盖不到，这里重建一份红色内容。
            {
                StackPanel redRow = new StackPanel();
                redRow.Orientation = Orientation.Horizontal;
                redRow.VerticalAlignment = VerticalAlignment.Center;
                FrameworkElement redIc = Icons.Create("power", 16, "red");
                redIc.Margin = new Thickness(0, 0, 6, 0);
                redRow.Children.Add(redIc);
                TextBlock redText = UiKit.Text("断开", Theme.FsSub, "red");
                redRow.Children.Add(redText);
                toolDisconnect.Content = redRow;
                toolDisconnect.Tag = redText;
                toolbarTextButtons.Add(toolDisconnect);
            }
            groups.Children.Add(toolDisconnect);

            Border host = new Border();
            toolbarHost = host;
            host.Background = Theme.Brush("glass");
            host.BorderBrush = Theme.Brush("glassBorder");
            host.BorderThickness = new Thickness(1);
            host.CornerRadius = new CornerRadius(12);
            host.Padding = new Thickness(6);
            host.HorizontalAlignment = HorizontalAlignment.Center;
            host.VerticalAlignment = VerticalAlignment.Top;
            host.Margin = new Thickness(0, 8, 0, 0);
            host.Child = groups;

            // 窄窗兜底：横向滚动 + 收起文字。
            // 关键：topBar 与 toolbarScroll 必须 HorizontalAlignment.Center 且 Focusable=false，
            // 否则 ScrollViewer 默认横向铺满整个视口并处理鼠标按下，会吃掉工具栏左右两侧的远端点击（如关闭按钮）。
            toolbarScroll = new ScrollViewer();
            toolbarScroll.Background = null;
            toolbarScroll.Focusable = false;
            toolbarScroll.HorizontalAlignment = HorizontalAlignment.Center;
            toolbarScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            toolbarScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            toolbarScroll.HorizontalContentAlignment = HorizontalAlignment.Center;
            toolbarScroll.VerticalAlignment = VerticalAlignment.Top;
            toolbarScroll.PanningMode = PanningMode.HorizontalOnly;
            toolbarScroll.Content = host;

            topBar.Background = null;
            topBar.Height = double.NaN;
            topBar.HorizontalAlignment = HorizontalAlignment.Center;
            topBar.VerticalAlignment = VerticalAlignment.Top;
            topBar.Child = toolbarScroll;

            if (!toolbarCompactHooked)
            {
                toolbarCompactHooked = true;
                view.SizeChanged += delegate
                {
                    if (!disposed)
                    {
                        ApplyToolbarCompact(view.ActualWidth > 0 && view.ActualWidth < 1180);
                        ClampOverlayTransforms();
                    }
                };
            }
            ApplyToolbarCompact(view.ActualWidth > 0 && view.ActualWidth < 1180);

            // 明文 VNC：这些通道不存在，直接禁用并说明。
            if (client.Plain)
            {
                toolSas.IsEnabled = false;
                toolSas.ToolTip = "标准 VNC 模式不支持 Ctrl+Alt+Del";
                MarkUnsupported(toolSas, false);
                toolChat.IsEnabled = false;
                toolChat.ToolTip = "标准 VNC 模式不支持聊天/文件传输";
                MarkUnsupported(toolChat, false);
                toolAudio.IsEnabled = false;
                toolAudio.ToolTip = "标准 VNC 模式不支持远程音频/麦克风转发";
                MarkUnsupported(toolAudio, false);
                toolClip.IsEnabled = false;
                toolClip.ToolTip = "标准 VNC 模式不支持剪贴板同步";
                MarkUnsupported(toolClip, true);
            }
            // UI-01: 主题切换重建工具栏时同步保留副屏只读的按钮禁用态。
            if (subscreen) UpdateSubscreenUi();
            else SyncInputToggles();
            RefreshAudioButton();
        }

        void CloseAudioResources()
        {
            NewLanVnc.Audio.AudioControlDialog dlg = audioDialog;
            audioDialog = null;
            if (dlg != null) { try { dlg.ForceClose(); } catch (Exception) { } }
            NewLanVnc.Audio.AudioClient ac = audioClient;
            audioClient = null;
            if (ac != null) { try { ac.Dispose(); } catch (Exception) { } }
            audioConnecting = false;
            RefreshAudioButton();
        }

        void OpenAudio()
        {
            if (disposed || client == null) return;
            if (client.Plain)
            {
                notice = "标准明文 VNC 不支持远程音频转发，请使用 TLS 加密连接";
                noticeUntil = DateTime.Now.AddSeconds(5);
                return;
            }
            if (audioClient != null && audioClient.IsConnected)
            {
                ShowAudioDialog();
                return;
            }
            if (audioConnecting)
            {
                notice = "正在连接远程音频通道…";
                noticeUntil = DateTime.Now.AddSeconds(3);
                return;
            }

            audioConnecting = true;
            notice = "正在连接远程音频通道…";
            noticeUntil = DateTime.Now.AddSeconds(6);
            string h = client.Host;
            int p = client.Port;
            string pw = client.Password;
            System.Threading.Thread t = new System.Threading.Thread(delegate()
            {
                try
                {
                    NewLanVnc.Audio.AudioClient cli = NewLanVnc.Audio.AudioClient.Connect(h, p, pw);
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        audioConnecting = false;
                        if (disposed) { cli.Dispose(); return; }
                        CloseAudioResources();
                        audioClient = cli;
                        audioClient.StateChanged += delegate
                        {
                            try { Dispatcher.BeginInvoke((Action)delegate { RefreshAudioButton(); }); }
                            catch (Exception) { }
                        };
                        audioClient.Closed += delegate(string reason)
                        {
                            try
                            {
                                Dispatcher.BeginInvoke((Action)delegate
                                {
                                    if (ReferenceEquals(audioClient, cli))
                                    {
                                        if (audioDialog != null) { audioDialog.ForceClose(); audioDialog = null; }
                                        audioClient = null;
                                        RefreshAudioButton();
                                        if (!disposed)
                                        {
                                            notice = "远程音频已断开：" + (reason ?? "");
                                            noticeUntil = DateTime.Now.AddSeconds(5);
                                        }
                                    }
                                });
                            }
                            catch (Exception) { }
                        };
                        notice = "远程音频已就绪，可自由开启听音或麦克风";
                        noticeUntil = DateTime.Now.AddSeconds(4);
                        RefreshAudioButton();
                        ShowAudioDialog();
                    });
                }
                catch (Exception ex)
                {
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        audioConnecting = false;
                        if (!disposed)
                        {
                            notice = "远程音频连接失败：" + ex.Message;
                            noticeUntil = DateTime.Now.AddSeconds(7);
                        }
                    });
                }
            });
            t.IsBackground = true;
            t.Name = "AudioConnect";
            t.Start();
        }

        void ShowAudioDialog()
        {
            if (audioClient == null || !audioClient.IsConnected) return;
            if (audioDialog == null)
                audioDialog = new NewLanVnc.Audio.AudioControlDialog(this, audioClient);
            audioDialog.SyncFromClient();
            audioDialog.Show();
            audioDialog.Activate();
        }

        void RefreshAudioButton()
        {
            if (toolAudio == null || (client != null && client.Plain)) return;
            bool down = audioClient != null && audioClient.IsConnected && audioClient.DownlinkEnabled;
            bool up = audioClient != null && audioClient.IsConnected && audioClient.UplinkEnabled;
            bool muted = up && audioClient.MicMuted;

            string icon = up ? (muted ? "mic-off" : "mic") : "volume";
            string label = up ? (muted ? "已闭麦" : "语音中") : (down ? "听音中" : "语音");
            string brush = up ? (muted ? "amberInk" : "greenInk") : (down ? "accentInk" : "text2");

            StackPanel sp = new StackPanel();
            sp.Orientation = Orientation.Horizontal;
            sp.VerticalAlignment = VerticalAlignment.Center;
            FrameworkElement ic = Icons.Create(icon, 16, brush);
            ic.Margin = new Thickness(0, 0, 6, 0);
            sp.Children.Add(ic);
            TextBlock tb = UiKit.Text(label, Theme.FsSub, brush);
            tb.Margin = new Thickness(0, 0, 4, 0);
            tb.Visibility = toolbarCompact ? Visibility.Collapsed : Visibility.Visible;
            sp.Children.Add(tb);
            toolAudio.Content = sp;
            toolAudio.Tag = tb;
        }

        /// <summary>明文 VNC 不可用的按钮：尾部加锁图标并降透明度（文字被窄窗收起时仍可辨认）。</summary>
        static void MarkUnsupported(Button b, bool toggle)
        {
            StackPanel sp = b == null ? null : b.Content as StackPanel;
            if (sp == null) return;
            FrameworkElement lk = Icons.Create("lock", 12, "faint");
            lk.Margin = new Thickness(4, 0, 0, 0);
            if (toggle && sp.Children.Count > 0) sp.Children.Insert(sp.Children.Count - 1, lk);
            else sp.Children.Add(lk);
            b.Opacity = 0.55;
        }

        /// <summary>收起工具栏文字（窄窗）：只留图标，宽度回到约 600px。</summary>
        void ApplyToolbarCompact(bool compact)
        {
            toolbarCompact = compact;
            for (int i = 0; i < toolbarTextButtons.Count; i++)
            {
                Button b = toolbarTextButtons[i];
                if (b == null) continue;
                TextBlock t = b.Tag as TextBlock;
                if (t != null) t.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
                b.Padding = compact ? new Thickness(0) : new Thickness(10, 0, 10, 0);
                b.MinWidth = compact ? 30 : 0;
            }
        }

        /// <summary>工具栏隐藏时的顶部把手 + 首次引导气泡。</summary>
        void BuildHandleAndCoach()
        {
            tbHandle = new Border();
            tbHandle.Width = 56;
            tbHandle.Height = 14;
            tbHandle.HorizontalAlignment = HorizontalAlignment.Center;
            tbHandle.VerticalAlignment = VerticalAlignment.Top;
            tbHandle.Margin = new Thickness(0, 2, 0, 0);
            tbHandle.Background = null;
            tbHandle.Cursor = Cursors.Hand;
            tbHandle.ToolTip = "显示工具栏";
            Border grip = new Border();
            grip.Width = 36;
            grip.Height = 4;
            grip.CornerRadius = new CornerRadius(2);
            grip.Background = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255));
            grip.BorderBrush = new SolidColorBrush(Color.FromArgb(80, 0, 0, 0));
            grip.BorderThickness = new Thickness(1);
            grip.HorizontalAlignment = HorizontalAlignment.Center;
            grip.VerticalAlignment = VerticalAlignment.Center;
            tbHandle.Child = grip;
            tbHandle.MouseLeftButtonUp += delegate { ShowTopBar(); };
            chrome.Children.Add(tbHandle);
            Panel.SetZIndex(tbHandle, 5);
            SetToolbarHandleVisible(true);

            coach = new Border();
            coach.Background = Theme.Brush("accentBtn");
            coach.CornerRadius = new CornerRadius(10);
            coach.Padding = new Thickness(14, 8, 14, 8);
            coach.HorizontalAlignment = HorizontalAlignment.Center;
            coach.VerticalAlignment = VerticalAlignment.Top;
            coach.Margin = new Thickness(0, 22, 0, 0);
            coach.MaxWidth = 680;
            coach.Cursor = Cursors.Hand;
            coach.Visibility = Visibility.Collapsed;
            TextBlock ct = UiKit.Text(
                "鼠标移到屏幕顶部显示工具栏 · F11 全屏 · Ctrl+Alt+Shift+F12 释放键盘",
                Theme.FsSub, "onAccent", false, true);
            ct.TextWrapping = TextWrapping.Wrap;
            ct.TextAlignment = TextAlignment.Center;
            coach.Child = ct;
            coach.MouseLeftButtonUp += delegate { HideCoach(); };
            chrome.Children.Add(coach);
            Panel.SetZIndex(coach, 6);

            bool seen = false;
            try { seen = ViewerSettings.ReadValue("viewercoach") == "1"; } catch (Exception) { }
            if (!seen)
            {
                coach.Visibility = Visibility.Visible;
                coachTimer = new DispatcherTimer();
                coachTimer.Interval = TimeSpan.FromSeconds(CoachSeconds);
                coachTimer.Tick += delegate { HideCoach(); };
                coachTimer.Start();
            }
        }

        internal void SetToolbarHandleVisible(bool visible)
        {
            if (tbHandle != null)
                tbHandle.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        void HideCoach()
        {
            if (coachTimer != null) coachTimer.Stop();
            if (coach != null) coach.Visibility = Visibility.Collapsed;
            try { ViewerSettings.WriteValue("viewercoach", "1"); } catch (Exception) { }
        }

        /// <summary>断开前二次确认，避免误点把正在传输的会话丢掉。</summary>
        // 自检：置 true 后打开断开确认框会自动点「取消」，用于验证取消不会关窗。
        internal static bool DebugAutoCancelDisconnect;

        void ConfirmDisconnect()
        {
            Window dlg = UiKit.DialogShell("断开连接", 430, 200);
            StackPanel col = new StackPanel();
            col.Margin = new Thickness(20);
            col.Children.Add(UiKit.Text("断开当前远程连接？", Theme.FsBody, "text", true));
            TextBlock d = UiKit.Text("正在传输文件或对方正在操作时，连接会立即中断。",
                Theme.FsSub, "muted", false, true);
            d.Margin = new Thickness(0, 6, 0, 12);
            col.Children.Add(d);
            Button cancel = UiKit.Button("取消", BtnKind.Normal, BtnSize.Md);
            Button ok = UiKit.Button("断开", BtnKind.Danger, BtnSize.Md);
            cancel.Width = 92;
            ok.Width = 92;
            cancel.IsCancel = true;
            cancel.IsDefault = true;
            Theme.Id(cancel, "DisconnectNo");
            Theme.Id(ok, "DisconnectYes");
            ok.Click += delegate { dlg.DialogResult = true; };
            cancel.Click += delegate { dlg.DialogResult = false; };
            StackPanel row = UiKit.ButtonRow(cancel, ok);
            row.HorizontalAlignment = HorizontalAlignment.Right;
            col.Children.Add(row);
            dlg.Content = col;
            dlg.Owner = this;
            if (DebugAutoCancelDisconnect)
            {
                dlg.Loaded += delegate
                {
                    dlg.Dispatcher.BeginInvoke(new Action(delegate
                    {
                        try
                        {
                            cancel.RaiseEvent(new RoutedEventArgs(
                                System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        }
                        catch (Exception) { }
                    }));
                };
            }
            try { if (dlg.ShowDialog() == true) Close(); }
            catch (Exception) { }
        }

        /// <summary>自检：打开断开确认框并自动取消；返回窗口是否仍然可见（未被误关）。</summary>
        internal bool DebugDisconnectCancelKeepsWindow()
        {
            DebugAutoCancelDisconnect = true;
            try { ConfirmDisconnect(); }
            finally { DebugAutoCancelDisconnect = false; }
            return IsVisible && !disposed;
        }

        void RegisterToggleLabel(Button b)
        {
            if (b == null) return;
            StackPanel sp = b.Content as StackPanel;
            if (sp == null) return;
            for (int i = 0; i < sp.Children.Count; i++)
            {
                TextBlock t = sp.Children[i] as TextBlock;
                if (t != null)
                {
                    b.Tag = t;
                    toolbarTextButtons.Add(b);
                    return;
                }
            }
        }

        Button ToolButton(string icon, string text, string tooltip, Action click, bool dropdown = false)
        {
            Button b = UiKit.Button(null, BtnKind.Ghost, BtnSize.Md);
            b.Padding = new Thickness(10, 0, 10, 0);
            StackPanel sp = new StackPanel();
            sp.Orientation = Orientation.Horizontal;
            sp.VerticalAlignment = VerticalAlignment.Center;
            FrameworkElement ic = Icons.Create(icon, 16, "text2");
            ic.Margin = new Thickness(0, 0, 6, 0);
            sp.Children.Add(ic);
            if (!string.IsNullOrEmpty(text))
            {
                TextBlock t = UiKit.Text(text, Theme.FsSub, "text2");
                t.Margin = new Thickness(0, 0, 4, 0);
                sp.Children.Add(t);
                b.Tag = t;
                toolbarTextButtons.Add(b);
            }
            if (dropdown) sp.Children.Add(Icons.Create("chevron-down", 12, "textDim"));
            b.Content = sp;
            if (!string.IsNullOrEmpty(tooltip)) b.ToolTip = tooltip;
            b.Click += delegate { click(); };
            return b;
        }

        Button SegButton(string text, Action click)
        {
            Button b = UiKit.Button(text, BtnKind.Ghost, BtnSize.Sm);
            b.Height = Theme.HS + 2;
            b.MinHeight = Theme.HS + 2;
            b.Padding = new Thickness(10, 0, 10, 0);
            b.BorderThickness = new Thickness(0);
            b.Click += delegate { click(); SyncSeg(); };
            return b;
        }

        void SyncSeg()
        {
            if (segFit == null) return;
            PaintSeg(segFit, viewMode == ViewMode.Fit, "适应");
            PaintSeg(segOne, viewMode == ViewMode.Actual, "1:1");
        }

        static void PaintSeg(Button b, bool on, string text)
        {
            b.Content = text;
            b.Background = Theme.Brush(on ? "segOn" : "seg");
            b.Foreground = Theme.Brush(on ? "text" : "muted");
            b.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }

        Border ToolSep()
        {
            Border b = new Border();
            b.Width = 1;
            b.Height = 20;
            b.Background = Theme.Brush("sep");
            b.Margin = new Thickness(6, 0, 6, 0);
            b.VerticalAlignment = VerticalAlignment.Center;
            return b;
        }

        void SyncInputToggles()
        {
            if (toolKbd != null) UiKit.SetToggle(toolKbd, !subscreen && keyboardCaptured);
            if (toolClip != null) UiKit.SetToggle(toolClip, !subscreen && chkClip != null && chkClip.IsChecked == true);
            if (toolKbd != null) toolKbd.IsEnabled = !subscreen;
            if (toolClip != null) toolClip.IsEnabled = !subscreen && !client.Plain;
            if (toolSas != null) toolSas.IsEnabled = !subscreen && !client.Plain;
        }

        void SyncZoomBox(TextBox box)
        {
            try
            {
                box.Text = string.Format("{0:F0}%", (viewMode == ViewMode.Zoom ? zoom : effectiveScale) * 100);
            }
            catch (Exception) { }
        }

        // ------------------------------------------------------------------
        // 顶部消息区
        // ------------------------------------------------------------------
        void BuildNotes()
        {
            notes = new StackPanel();
            notes.HorizontalAlignment = HorizontalAlignment.Center;
            notes.VerticalAlignment = VerticalAlignment.Top;
            notes.Margin = new Thickness(0, 58, 0, 0);
            notes.MaxWidth = 680;
            notes.IsHitTestVisible = true;
            chrome.Children.Add(notes);

            subscreenBanner = ModeBanner("amber", "eye", "副屏只读", null,
                "退出副屏", delegate { ToggleSubscreen(); }, out subscreenBannerText);
            notes.Children.Add(subscreenBanner);

            extensionBanner = ModeBanner("accent", "displays", "扩展屏模式", null,
                "退出扩展屏", delegate
                {
                    extensionUiUpdating = true;
                    extendCheck.IsChecked = false;
                    extensionUiUpdating = false;
                    StopExtension();
                }, out extensionBannerText);
            notes.Children.Add(extensionBanner);

            noteBar = new Border();
            noteBar.Background = Theme.Brush("glass2");
            noteBar.BorderBrush = Theme.Brush("glassBorder");
            noteBar.BorderThickness = new Thickness(1);
            noteBar.CornerRadius = new CornerRadius(Theme.RBtn);
            noteBar.Padding = new Thickness(12, 9, 12, 9);
            noteBar.Margin = new Thickness(0, 0, 0, 8);
            noteBar.Visibility = Visibility.Collapsed;

            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            FrameworkElement ni = Icons.Create("info", 16, "glassAccentText");
            ni.Margin = new Thickness(0, 1, 9, 0);
            ni.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetColumn(ni, 0);
            g.Children.Add(ni);
            noteText = UiKit.Text("", Theme.FsSub, "text", false, true);
            noteText.TextWrapping = TextWrapping.Wrap;
            Grid.SetColumn(noteText, 1);
            g.Children.Add(noteText);
            noteAction = UiKit.Button("", BtnKind.Normal, BtnSize.Sm);
            noteAction.Margin = new Thickness(8, 0, 0, 0);
            noteAction.VerticalAlignment = VerticalAlignment.Center;
            noteAction.Visibility = Visibility.Collapsed;
            noteAction.Click += delegate
            {
                Action a = noticeAction;
                noticeUntil = DateTime.MinValue;
                noticeAction = null;
                noticeActionText = null;
                if (noteBar != null) noteBar.Visibility = Visibility.Collapsed;
                if (a != null) a();
            };
            Grid.SetColumn(noteAction, 2);
            g.Children.Add(noteAction);
            Button close = UiKit.IconButton("x", "关闭提示", BtnKind.Ghost, BtnSize.Sm);
            close.Margin = new Thickness(8, 0, 0, 0);
            close.Click += delegate { noticeUntil = DateTime.MinValue; noteBar.Visibility = Visibility.Collapsed; };
            Grid.SetColumn(close, 3);
            g.Children.Add(close);
            noteBar.Child = g;
            notes.Children.Add(noteBar);
        }

        /// <summary>通知条可带一个动作（如「立即重试」「刷新画面」）。</summary>
        void SetNotice(string text, double seconds, string actionText, Action action)
        {
            notice = text;
            noticeUntil = DateTime.Now.AddSeconds(seconds);
            noticeActionText = actionText;
            noticeAction = action;
        }

        /// <summary>顶部模式横幅：左侧图标 + 标题 + 说明，右侧可选开关和退出按钮。</summary>
        Border ModeBanner(string tone, string icon, string title, string sub,
            string actionText, Action action, out TextBlock textOut)
        {
            string bg = tone == "amber" ? "amberBg" : "accentBg";
            string border = tone == "amber" ? "amberBannerBorder" : "accentBannerBorder";
            string fg = tone == "amber" ? "amberBannerText" : "accentBannerText";

            Border b = new Border();
            b.Background = Theme.Brush(bg);
            b.BorderBrush = Theme.Brush(border);
            b.BorderThickness = new Thickness(1);
            b.CornerRadius = new CornerRadius(Theme.RCard);
            b.Padding = new Thickness(12, 7, 8, 7);
            b.Margin = new Thickness(0, 0, 0, 8);
            b.Visibility = Visibility.Collapsed;

            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel left = new StackPanel();
            left.Orientation = Orientation.Horizontal;
            left.VerticalAlignment = VerticalAlignment.Center;
            FrameworkElement ic = Icons.Create(icon, 16, fg);
            ic.Margin = new Thickness(0, 0, 8, 0);
            left.Children.Add(ic);
            TextBlock t = UiKit.Text(title, Theme.FsSub, fg, true);
            left.Children.Add(t);
            TextBlock subText = UiKit.Text("", Theme.FsSub, fg);
            subText.Opacity = 0.85;
            subText.Margin = new Thickness(8, 0, 0, 0);
            left.Children.Add(subText);
            textOut = subText;
            Grid.SetColumn(left, 0);
            g.Children.Add(left);

            StackPanel right = new StackPanel();
            right.Orientation = Orientation.Horizontal;
            right.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(right, 2);

            if (tone == "accent")
            {
                // 清晰优先开关（只在扩展屏横幅上出现）
                TextBlock sl = UiKit.Text("清晰优先", Theme.FsHint, fg);
                sl.Margin = new Thickness(0, 0, 6, 0);
                right.Children.Add(sl);
                extensionSharpSwitch = UiKit.Switch(extendSharpCheck.IsChecked == true, delegate(bool on)
                {
                    extendSharpCheck.IsChecked = on;
                });
                extensionSharpSwitch.Margin = new Thickness(0, 0, 10, 0);
                right.Children.Add(extensionSharpSwitch);
            }

            Button act = UiKit.Button(actionText, BtnKind.Ghost, BtnSize.Sm);
            act.BorderBrush = Theme.Brush(border);
            act.Foreground = Theme.Brush(fg);
            act.Click += delegate { action(); };
            right.Children.Add(act);
            g.Children.Add(right);

            b.Child = g;
            return b;
        }

        /// <summary>按当前模式状态刷新两个横幅（1Hz + 模式切换时调用）。</summary>
        void RefreshModeBanners()
        {
            if (subscreenBanner != null)
            {
                bool on = subscreen;
                subscreenBanner.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                if (on)
                    subscreenBannerText.Text = string.Format("只看不操作 · 区域 {0},{1} {2}×{3}",
                        subX, subY, subW, subH);
            }
            if (extensionBanner != null)
            {
                bool extOn = extension != null;
                bool extStarting = extensionStarting;
                extensionBanner.Visibility = (extOn || extStarting) ? Visibility.Visible : Visibility.Collapsed;
                if (extOn)
                    extensionBannerText.Text = "远程画面已暂停 · 把窗口拖到右侧虚拟屏";
                else if (extStarting)
                    extensionBannerText.Text = "正在启动…";
                if (extensionSharpSwitch != null)
                {
                    // 启动中不允许改；运行中按当前设置显示。
                    SetSwitchVisual(extensionSharpSwitch, extendSharpCheck.IsChecked == true);
                    extensionSharpSwitch.IsEnabled = extOn;
                    extensionSharpSwitch.Opacity = extOn ? 1.0 : 0.5;
                }
            }
        }

        /// <summary>自检用：把两个模式横幅强制显示一次，让布局/主题重建真正跑到。</summary>
        internal void DebugShowModeBanners()
        {
            if (subscreenBanner != null)
            {
                subscreenBanner.Visibility = Visibility.Visible;
                subscreenBannerText.Text = "只看不操作 · 区域 0,0 1920×1080";
            }
            if (extensionBanner != null)
            {
                extensionBanner.Visibility = Visibility.Visible;
                extensionBannerText.Text = "远程画面已暂停 · 把窗口拖到右侧虚拟屏";
            }
        }

        static void SetSwitchVisual(Border sw, bool on)
        {
            sw.Background = Theme.Brush(on ? "accent" : "borderStrong");
            if (sw.Child is Ellipse)
                ((Ellipse)sw.Child).HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }

        // ------------------------------------------------------------------
        // 左下状态胶囊
        // ------------------------------------------------------------------
        void BuildPill()
        {
            if (blDragTransform == null) blDragTransform = new TranslateTransform();
            blStack = new StackPanel();
            blStack.Orientation = Orientation.Vertical;
            blStack.HorizontalAlignment = HorizontalAlignment.Left;
            blStack.VerticalAlignment = VerticalAlignment.Bottom;
            // 默认抬高到任务栏上方（54px），避免挡住远端左下角“开始”按钮；并支持自由拖动。
            blStack.Margin = new Thickness(12, 0, 0, 54);
            blStack.RenderTransform = blDragTransform;
            chrome.Children.Add(blStack);

            StackPanel cells = new StackPanel();
            cells.Orientation = Orientation.Horizontal;
            cells.VerticalAlignment = VerticalAlignment.Center;

            pillSec = Cell(cells, "lock", "TLS", "ovGreen");
            CellSep(cells);
            pillFps = Cell(cells, "play", "—", "ovDim");
            CellSep(cells);
            pillKb = Cell(cells, "stats", "—", "ovDim");
            CellSep(cells);
            pillMode = Cell(cells, "fit", "适应", "ovDim");

            pill = new Border();
            // 悬浮在远端画面上的胶囊固定用深色半透明：浅色主题下也不会白得刺眼。
            pill.Background = Theme.Brush("ovBg");
            pill.BorderBrush = Theme.Brush("ovBorder");
            pill.BorderThickness = new Thickness(1);
            pill.CornerRadius = new CornerRadius(Theme.RPill);
            pill.Padding = new Thickness(11, 4, 11, 4);
            pill.Margin = new Thickness(0);
            pill.Cursor = Cursors.Hand;
            pill.ToolTip = "点击查看连接信息 · 按住可拖动 · 可在顶部「更多」隐藏";
            StackPanel row = new StackPanel();
            row.Orientation = Orientation.Horizontal;
            row.Children.Add(cells);
            row.Children.Add(Icons.Create("chevron-down", 12, "ovDim"));
            pill.Child = row;
            AttachOverlayDrag(pill, blStack, blDragTransform, delegate { ToggleInfoPanel(); });
            pill.MouseEnter += delegate { pill.Background = Theme.Brush("ovBg"); };
            pill.MouseLeave += delegate { if (chromeIdle) pill.Background = Theme.Brush("ovBgIdle"); };
            pill.Visibility = showCornerOverlays ? Visibility.Visible : Visibility.Collapsed;

            // "本机正在被查看"：合二为一后完全可能出现"你在帮别人，同时有人在帮你"。
            pillLocalText = UiKit.Text("", Theme.FsHint, "ovAmber", true);
            pillLocal = new Border();
            pillLocal.Background = Theme.Brush("ovBg");
            pillLocal.BorderBrush = Theme.Brush("ovBorder");
            pillLocal.BorderThickness = new Thickness(1);
            pillLocal.CornerRadius = new CornerRadius(Theme.RPill);
            pillLocal.Padding = new Thickness(9, 4, 9, 4);
            pillLocal.Margin = new Thickness(0, 0, 0, 6);
            pillLocal.Child = pillLocalText;
            pillLocal.Visibility = Visibility.Collapsed;
            blStack.Children.Add(pillLocal);
            blStack.Children.Add(pill);
        }

        TextBlock Cell(StackPanel cells, string icon, string text, string token)
        {
            StackPanel one = new StackPanel();
            one.Orientation = Orientation.Horizontal;
            one.VerticalAlignment = VerticalAlignment.Center;
            FrameworkElement ic = Icons.Create(icon, 13, token);
            ic.Margin = new Thickness(0, 0, 5, 0);
            one.Children.Add(ic);
            TextBlock t = UiKit.Text(text, Theme.FsHint, token);
            t.FontFamily = Theme.Mono;
            one.Children.Add(t);
            cells.Children.Add(one);
            return t;
        }

        void CellSep(StackPanel cells)
        {
            Border b = new Border();
            b.Width = 1;
            b.Height = 11;
            b.Background = Theme.Brush("ovBorder");
            b.Margin = new Thickness(9, 0, 9, 0);
            b.VerticalAlignment = VerticalAlignment.Center;
            cells.Children.Add(b);
        }

        // ------------------------------------------------------------------
        // 连接信息面板
        // ------------------------------------------------------------------
        void BuildInfoPanel()
        {
            infoRows = new StackPanel();
            infoPanel = new Border();
            infoPanel.Background = Theme.Brush("glass2");
            infoPanel.BorderBrush = Theme.Brush("glassBorder");
            infoPanel.BorderThickness = new Thickness(1);
            infoPanel.CornerRadius = new CornerRadius(12);
            infoPanel.Padding = new Thickness(14, 12, 14, 12);
            infoPanel.Width = 328;
            infoPanel.Margin = new Thickness(0, 0, 0, 8);
            infoPanel.Visibility = Visibility.Collapsed;

            StackPanel col = new StackPanel();
            TextBlock head = UiKit.Text("连接信息", Theme.FsHint, "textDim", true);
            head.Margin = new Thickness(0, 0, 0, 8);
            col.Children.Add(head);
            col.Children.Add(infoRows);

            StackPanel acts = new StackPanel();
            acts.Orientation = Orientation.Horizontal;
            acts.Margin = new Thickness(0, 10, 0, 0);
            Button copy = UiKit.Button("复制诊断信息", BtnKind.Normal, BtnSize.Sm);
            copy.Margin = new Thickness(0, 0, 6, 0);
            copy.Click += delegate { CopyDiagnostics(); };
            Button refresh = UiKit.Button("刷新画面", BtnKind.Normal, BtnSize.Sm);
            refresh.Click += delegate
            {
                client.RequestFullRefresh();
                notice = "已请求刷新画面…";
                noticeUntil = DateTime.Now.AddSeconds(5);
            };
            acts.Children.Add(copy);
            acts.Children.Add(refresh);
            col.Children.Add(acts);
            infoPanel.Child = col;
            blStack.Children.Insert(0, infoPanel);
        }

        void ToggleInfoPanel()
        {
            if (infoPanel == null) return;
            bool show = infoPanel.Visibility != Visibility.Visible;
            infoPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show) FillInfoPanel();
        }

        void FillInfoPanel()
        {
            if (infoRows == null) return;
            infoRows.Children.Clear();
            Row("主机", hostAddress);
            Row("加密", client.Plain ? "明文（未加密）" : "TLS 1.2 · 已加密",
                client.Plain ? "amberInk" : "greenInk");
            Row("远端分辨率", client.Width + " × " + client.Height);
            Row("编码", client.EncodingSummary);
            string kbps = lastKbps >= 1024
                ? string.Format("{0:F1} MB/s", lastKbps / 1024.0)
                : string.Format("{0:F0} KB/s", lastKbps);
            Row("帧率 / 带宽", string.Format("{0:F0} FPS · {1}", perfFpsShown, kbps));
            Row("视图", ModeText());
            Row("键盘", keyboardCaptured ? "已捕获" : "已释放");
            string fp = client.TlsFingerprint;
            if (!string.IsNullOrEmpty(fp))
            {
                TextBlock t = UiKit.Text("证书指纹", Theme.FsHint, "textDim");
                t.Margin = new Thickness(0, 8, 0, 4);
                infoRows.Children.Add(t);
                TextBlock v = UiKit.Text(fp, 10.5, "text");
                v.FontFamily = Theme.Mono;
                v.TextWrapping = TextWrapping.Wrap;
                v.LineHeight = 16;
                infoRows.Children.Add(v);
            }
        }

        void Row(string k, string v, string vToken = "text")
        {
            Grid g = new Grid();
            g.Margin = new Thickness(0, 3, 0, 3);
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            TextBlock kt = UiKit.Text(k, Theme.FsHint, "textDim");
            kt.Width = 76;
            Grid.SetColumn(kt, 0);
            g.Children.Add(kt);
            TextBlock vt = UiKit.Text(v ?? "", Theme.FsHint, vToken);
            vt.FontFamily = Theme.Mono;
            vt.HorizontalAlignment = HorizontalAlignment.Right;
            vt.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(vt, 1);
            g.Children.Add(vt);
            infoRows.Children.Add(g);
        }

        string ModeText()
        {
            switch (viewMode)
            {
                case ViewMode.Fit: return string.Format("适应 {0:F0}%", effectiveScale * 100);
                case ViewMode.Fill: return string.Format("填充 {0:F0}%", effectiveScale * 100);
                case ViewMode.Actual: return "1:1";
                default: return string.Format("缩放 {0:F0}%", zoom * 100);
            }
        }

        void CopyDiagnostics()
        {
            try
            {
                string text =
                    "SpanScreen 连接诊断\r\n" +
                    "主机：" + hostAddress + "\r\n" +
                    "加密：" + (client.Plain ? "明文" : "TLS") + "\r\n" +
                    "远端分辨率：" + client.Width + " × " + client.Height + "\r\n" +
                    "编码：" + client.EncodingSummary + "\r\n" +
                    "帧率：" + string.Format("{0:F0}", perfFpsShown) + " FPS\r\n" +
                    "带宽：" + string.Format("{0:F0}", lastKbps) + " KB/s\r\n" +
                    "视图：" + ModeText() + "\r\n" +
                    "键盘：" + (keyboardCaptured ? "已捕获" : "已释放") + "\r\n" +
                    "指纹：" + (client.TlsFingerprint ?? "") + "\r\n";
                System.Windows.Clipboard.SetText(text);
                notice = "诊断信息已复制";
                noticeUntil = DateTime.Now.AddSeconds(3);
            }
            catch (Exception e)
            {
                notice = "复制失败：" + e.Message;
                noticeUntil = DateTime.Now.AddSeconds(6);
            }
        }

        // ------------------------------------------------------------------
        // 右下键盘胶囊
        // ------------------------------------------------------------------
        void BuildKbdChip()
        {
            if (kbdDragTransform == null) kbdDragTransform = new TranslateTransform();
            kbdText = UiKit.Text("", Theme.FsHint, "ovText");
            kbdChip = new Border();
            kbdChip.Background = Theme.Brush("ovBg");
            kbdChip.BorderBrush = Theme.Brush("ovBorder");
            kbdChip.BorderThickness = new Thickness(1);
            kbdChip.CornerRadius = new CornerRadius(Theme.RPill);
            kbdChip.Padding = new Thickness(11, 4, 11, 4);
            kbdChip.HorizontalAlignment = HorizontalAlignment.Right;
            kbdChip.VerticalAlignment = VerticalAlignment.Bottom;
            // 默认抬高到任务栏上方（54px），避免挡住远端右下角系统托盘与时间；并支持自由拖动。
            kbdChip.Margin = new Thickness(0, 0, 12, 54);
            kbdChip.RenderTransform = kbdDragTransform;
            kbdChip.Cursor = Cursors.Hand;
            kbdChip.ToolTip = "点击释放/恢复键盘捕获 · 按住可拖动 · 可在顶部「更多」隐藏";

            StackPanel row = new StackPanel();
            row.Orientation = Orientation.Horizontal;
            row.VerticalAlignment = VerticalAlignment.Center;
            FrameworkElement ic = Icons.Create("keyboard", 13, "ovDim");
            ic.Margin = new Thickness(0, 0, 6, 0);
            row.Children.Add(ic);
            row.Children.Add(kbdText);
            Border kb = new Border();
            kb.Background = Theme.Brush("ovBorder");
            kb.BorderBrush = Theme.Brush("ovBorder");
            kb.BorderThickness = new Thickness(1);
            kb.CornerRadius = new CornerRadius(5);
            kb.Padding = new Thickness(5, 1, 5, 1);
            kb.Margin = new Thickness(8, 0, 0, 0);
            TextBlock kt = UiKit.Text("Ctrl+Alt+Shift+F12", 12, "ovDim");
            kt.FontFamily = Theme.Mono;
            kb.Child = kt;
            row.Children.Add(kb);
            kbdChip.Child = row;
            AttachOverlayDrag(kbdChip, kbdChip, kbdDragTransform, delegate
            {
                if (keyboardCaptured) ReleaseKeyboard();
                else { keyboardCaptured = true; image.Focus(); }
                SyncInputToggles();
            });
            kbdChip.MouseEnter += delegate { kbdChip.Background = Theme.Brush("ovBg"); };
            kbdChip.MouseLeave += delegate { if (chromeIdle) kbdChip.Background = Theme.Brush("ovBgIdle"); };
            kbdChip.Visibility = (showCornerOverlays && !subscreen) ? Visibility.Visible : Visibility.Collapsed;
            chrome.Children.Add(kbdChip);
        }

        /// <summary>
        /// 给底部悬浮胶囊加“按住自由拖动 + 单击执行原功能”能力：
        /// 移动超过 4px 视作拖动并夹紧在画面视口内，绝不把点击透传给远端画面。
        /// </summary>
        void AttachOverlayDrag(Border handle, FrameworkElement target, TranslateTransform tr, Action onClick)
        {
            OverlayDragState st = new OverlayDragState(target, tr, onClick);
            handle.Tag = st;

            handle.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (chrome == null) return;
                st.Begin(e.GetPosition(chrome));
                handle.CaptureMouse();
                e.Handled = true;
            };
            handle.MouseMove += delegate(object s, MouseEventArgs e)
            {
                if (!handle.IsMouseCaptured || chrome == null) return;
                st.Move(e.GetPosition(chrome), ClampOverlayTransform);
                e.Handled = true;
            };
            handle.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (!handle.IsMouseCaptured) return;
                // 必须在 ReleaseMouseCapture() 之前读取并清零 moved：
                // WPF 释放捕获会同步触发 LostMouseCapture，若先释放会把 moved 清掉导致拖完误单击。
                bool wasDrag = st.ConsumeMoved();
                handle.ReleaseMouseCapture();
                e.Handled = true;
                if (!wasDrag && st.OnClick != null) st.OnClick();
            };
            handle.LostMouseCapture += delegate { st.Cancel(); };
        }

        sealed class OverlayDragState
        {
            public readonly FrameworkElement Target;
            public readonly TranslateTransform Transform;
            public readonly Action OnClick;
            Point startMouse;
            double startX, startY;
            bool moved;

            public OverlayDragState(FrameworkElement target, TranslateTransform tr, Action onClick)
            {
                Target = target;
                Transform = tr;
                OnClick = onClick;
            }

            public void Begin(Point pt)
            {
                startMouse = pt;
                startX = Transform.X;
                startY = Transform.Y;
                moved = false;
            }

            public void Move(Point cur, Action<FrameworkElement, TranslateTransform> clamp)
            {
                double dx = cur.X - startMouse.X;
                double dy = cur.Y - startMouse.Y;
                if (!moved && (Math.Abs(dx) > 4 || Math.Abs(dy) > 4)) moved = true;
                if (moved)
                {
                    Transform.X = startX + dx;
                    Transform.Y = startY + dy;
                    if (clamp != null) clamp(Target, Transform);
                }
            }

            public bool ConsumeMoved()
            {
                bool r = moved;
                moved = false;
                return r;
            }

            public void Cancel()
            {
                moved = false;
            }
        }

        /// <summary>自检：拖动左下/右下胶囊并在释放前模拟同步 LostMouseCapture，松手不得误触发单击。</summary>
        internal string DebugTestOverlayDragDoesNotClick()
        {
            if (pill == null || kbdChip == null || infoPanel == null) return "missing overlay controls";
            Visibility oldInfo = infoPanel.Visibility;
            bool oldKbd = keyboardCaptured;
            double oldBlX = blDragTransform == null ? 0 : blDragTransform.X;
            double oldBlY = blDragTransform == null ? 0 : blDragTransform.Y;
            double oldKbdX = kbdDragTransform == null ? 0 : kbdDragTransform.X;
            double oldKbdY = kbdDragTransform == null ? 0 : kbdDragTransform.Y;
            try
            {
                infoPanel.Visibility = Visibility.Collapsed;
                OverlayDragState stPill = pill.Tag as OverlayDragState;
                OverlayDragState stKbd = kbdChip.Tag as OverlayDragState;
                if (stPill == null || stKbd == null) return "missing drag state";

                // 模拟左下胶囊拖动 30px 后释放（含同步 LostMouseCapture）：不应展开 infoPanel
                stPill.Begin(new Point(20, 600));
                stPill.Move(new Point(50, 560), ClampOverlayTransform);
                bool wasDrag1 = stPill.ConsumeMoved();
                stPill.Cancel(); // 模拟 ReleaseMouseCapture 同步触发 LostMouseCapture
                if (!wasDrag1) return "pill drag not detected";
                if (!wasDrag1 && stPill.OnClick != null) stPill.OnClick();
                if (infoPanel.Visibility == Visibility.Visible) return "pill drag toggled infoPanel";

                // 模拟右下胶囊拖动 30px 后释放（含同步 LostMouseCapture）：不应切换 keyboardCaptured
                stKbd.Begin(new Point(1100, 600));
                stKbd.Move(new Point(1060, 560), ClampOverlayTransform);
                bool wasDrag2 = stKbd.ConsumeMoved();
                stKbd.Cancel();
                if (!wasDrag2) return "kbdChip drag not detected";
                if (!wasDrag2 && stKbd.OnClick != null) stKbd.OnClick();
                if (keyboardCaptured != oldKbd) return "kbdChip drag toggled keyboardCaptured";

                // 模拟纯单击（移动 1px）：应正常触发单击展开 infoPanel
                stPill.Begin(new Point(20, 600));
                stPill.Move(new Point(21, 600), ClampOverlayTransform);
                bool wasDrag3 = stPill.ConsumeMoved();
                stPill.Cancel();
                if (wasDrag3) return "pill click misdetected as drag";
                if (!wasDrag3 && stPill.OnClick != null) stPill.OnClick();
                if (infoPanel.Visibility != Visibility.Visible) return "pill click did not toggle infoPanel";

                return "OK";
            }
            finally
            {
                infoPanel.Visibility = oldInfo;
                keyboardCaptured = oldKbd;
                if (blDragTransform != null) { blDragTransform.X = oldBlX; blDragTransform.Y = oldBlY; }
                if (kbdDragTransform != null) { kbdDragTransform.X = oldKbdX; kbdDragTransform.Y = oldKbdY; }
            }
        }

        void ClampOverlayTransforms()
        {
            if (blStack != null && blDragTransform != null) ClampOverlayTransform(blStack, blDragTransform);
            if (kbdChip != null && kbdDragTransform != null) ClampOverlayTransform(kbdChip, kbdDragTransform);
        }

        void ClampOverlayTransform(FrameworkElement target, TranslateTransform tr)
        {
            if (chrome == null || target == null || tr == null) return;
            double cw = chrome.ActualWidth;
            double ch = chrome.ActualHeight;
            double tw = target.ActualWidth;
            double th = target.ActualHeight;
            if (cw <= 0 || ch <= 0 || tw <= 0 || th <= 0) return;

            // 计算 target 去掉 TranslateTransform 后的基准位置，再把目标框夹紧在 [8, cw-8] × [8, ch-8]。
            double baseX = target.HorizontalAlignment == HorizontalAlignment.Right
                ? (cw - target.Margin.Right - tw)
                : target.Margin.Left;
            double baseY = target.VerticalAlignment == VerticalAlignment.Bottom
                ? (ch - target.Margin.Bottom - th)
                : target.Margin.Top;
            double minX = 8 - baseX;
            double maxX = Math.Max(minX, cw - 8 - tw - baseX);
            double minY = 8 - baseY;
            double maxY = Math.Max(minY, ch - 8 - th - baseY);
            if (tr.X < minX) tr.X = minX;
            if (tr.X > maxX) tr.X = maxX;
            if (tr.Y < minY) tr.Y = minY;
            if (tr.Y > maxY) tr.Y = maxY;
        }

        void SetCornerOverlaysVisible(bool visible)
        {
            showCornerOverlays = visible;
            try { ViewerSettings.WriteValue("show_corner_overlays", visible ? "1" : "0"); } catch (Exception) { }
            if (pill != null) pill.Visibility = (!docShotMode && visible) ? Visibility.Visible : Visibility.Collapsed;
            if (kbdChip != null) kbdChip.Visibility = (!docShotMode && visible && !subscreen) ? Visibility.Visible : Visibility.Collapsed;
            if (visible) ClampOverlayTransforms();
            notice = visible ? "已显示底部状态角标（可按住拖动）" : "已隐藏底部状态角标（可在顶部「更多」重新显示）";
            noticeUntil = DateTime.Now.AddSeconds(3);
        }

        // ------------------------------------------------------------------
        // 菜单
        // ------------------------------------------------------------------
        /// <summary>工具栏快捷按钮的短标签：未设置显示「快捷 N」，设置后用配置里的名字。</summary>
        string QuickToolLabel(int n)
        {
            string cfg = ViewerSettings.ReadValue("quick" + n);
            if (string.IsNullOrEmpty(cfg)) return "设置快捷 " + n + "…";
            string[] p = cfg.Split('|');
            string name = p.Length >= 2 ? p[1] : "";
            if (string.IsNullOrEmpty(name)) return "设置快捷 " + n + "…";
            if (name.Length > 8) name = name.Substring(0, 8) + "…";
            return name;
        }

        static string QuickToolIcon(int n)
        {
            string cfg = ViewerSettings.ReadValue("quick" + n);
            if (!string.IsNullOrEmpty(cfg))
            {
                string[] p = cfg.Split('|');
                byte k;
                if (p.Length >= 1 && byte.TryParse(p[0], out k) && k != 0)
                    return "folder";
            }
            return "open";
        }

        static string QuickToolTip(int n)
        {
            string cfg = ViewerSettings.ReadValue("quick" + n);
            if (!string.IsNullOrEmpty(cfg))
            {
                string[] p = cfg.Split('|');
                if (p.Length >= 3 && !string.IsNullOrEmpty(p[2]))
                {
                    byte k;
                    string kindLabel = (byte.TryParse(p[0], out k) && k != 0) ? "资源管理器" : "浏览器";
                    return kindLabel + "：" + p[2] + "（右键或下拉箭头编辑）";
                }
            }
            return "快捷启动 " + n + "：左键执行，右键或下拉箭头编辑";
        }

        /// <summary>设置变化后刷新工具栏两个快捷按钮的文字、图标与提示。</summary>
        void RefreshQuickToolButtons()
        {
            UpdateQuickToolButton(toolQuick1, 1);
            UpdateQuickToolButton(toolQuick2, 2);
        }

        void UpdateQuickToolButton(Button b, int n)
        {
            if (b == null) return;
            SetToolButtonText(b, QuickToolLabel(n));
            b.ToolTip = QuickToolTip(n);
            StackPanel sp = b.Content as StackPanel;
            if (sp != null && sp.Children.Count > 0)
            {
                FrameworkElement ic = Icons.Create(QuickToolIcon(n), 14, "text");
                sp.Children.RemoveAt(0);
                sp.Children.Insert(0, ic);
            }
        }

        static void SetToolButtonText(Button b, string text)
        {
            if (b == null) return;
            StackPanel sp = b.Content as StackPanel;
            if (sp == null) return;
            for (int i = 0; i < sp.Children.Count; i++)
            {
                TextBlock t = sp.Children[i] as TextBlock;
                if (t != null) { t.Text = text; return; }
            }
        }

        /// <summary>画质：-1 = 始终无损；>=0 = 动态 JPEG（停手回无损并整屏补清）。</summary>
        void ApplyQuality(int level)
        {
            HostPrefs.WriteQuality(hostAddress, level < 0 ? "lossless" : "medium");
            if (client != null)
            {
                client.AutoQuality = level >= 0;
                client.SetQualityLevel(level);
                // 从流畅切回高清时，屏幕上已有的 JPEG 帧不会自己变清楚；
                // 主动要一次全量刷新，静止画面也能立刻变成无损（S6）。
                if (level < 0) client.RequestFullRefresh();
            }
            UpdateQualityButton();
            notice = level < 0
                ? "画质：高清（始终无损，已即时生效）"
                : "画质：流畅（拖动自动 JPEG，停手 1 秒补无损，已即时生效）";
            noticeUntil = DateTime.Now.AddSeconds(3);
            if (image != null) image.Focus();
        }

        void OpenModeMenu()
        {
            // 同一个按钮再点一次要收起（原来只会反复展开）。
            if (moreMenu.IsOpenFor(toolMode)) { moreMenu.Hide(); return; }
            moreMenu.Clear();
            moreMenu.AddTitle("显示模式");
            bool normalMode = !subscreen && extendCheck.IsChecked != true;
            moreMenu.AddItem("monitor", "普通远程", delegate { SwitchToNormalMode(); },
                false, false, null, normalMode);
            moreMenu.AddItem("eye", subscreen ? "退出副屏只读" : "副屏只读…", delegate { ToggleSubscreen(); },
                false, false, subscreen ? null : "只看不操作", subscreen);
            moreMenu.AddItem("displays", extendCheck.IsChecked == true ? "退出扩展屏" : "作为扩展屏",
                delegate { extendCheck.IsChecked = !(extendCheck.IsChecked == true); },
                false, client.Plain && !docShotMode, "需对方授权",
                extendCheck.IsChecked == true);
            moreMenu.AddItem("window", "多屏协同",
                delegate { SwitchToCollabMode(); },
                false, client.Plain && !docShotMode, "双机桌面 · 窗口互拖",
                false);
            moreMenu.Show(toolMode);
        }

        void SwitchToCollabMode()
        {
            if (client == null || client.Plain) return;
            if (extendCheck.IsChecked == true)
            {
                extensionUiUpdating = true;
                extendCheck.IsChecked = false;
                extensionUiUpdating = false;
                StopExtension();
            }
            if (OpenCollabHandler != null)
            {
                OpenCollabHandler(client.Host, client.Port, client.Password, this);
                notice = "正在切换至多屏协同模式…";
                noticeUntil = DateTime.Now.AddSeconds(4);
            }
            else
            {
                notice = "请在主工作台选择「多屏协同」模式连接";
                noticeUntil = DateTime.Now.AddSeconds(4);
            }
        }

        void SwitchToNormalMode()
        {
            if (extendCheck.IsChecked == true)
            {
                extensionUiUpdating = true;
                extendCheck.IsChecked = false;
                extensionUiUpdating = false;
                StopExtension();
            }
            if (subscreen) ExitSubscreen();
        }

        void OpenMoreMenu()
        {
            // 同一个按钮再点一次要收起（原来只会反复展开）。
            if (moreMenu.IsOpenFor(toolMore)) { moreMenu.Hide(); return; }
            moreMenu.Clear();
            moreMenu.AddItem("refresh", "刷新画面", delegate
            {
                client.RequestFullRefresh();
                notice = "已请求刷新画面…";
                noticeUntil = DateTime.Now.AddSeconds(5);
            }, false, false, "纠正残留");
            moreMenu.AddSeparator();
            // 画质块：标题带图标、两档等分、下面补一行说明，融入菜单而不是“工具栏零件”。
            StackPanel qh = new StackPanel();
            qh.Orientation = Orientation.Horizontal;
            qh.Margin = new Thickness(9, 6, 9, 4);
            FrameworkElement qic = Icons.Create("hd", 13, "textDim");
            qic.Margin = new Thickness(0, 0, 6, 0);
            qh.Children.Add(qic);
            qh.Children.Add(UiKit.Text("画质", Theme.FsHint, "textDim"));
            moreMenu.AddContent(qh);
            int cur = ViewerSettings.JpegQualityLevelFor(hostAddress);
            string[] qualityNames = { "高清（无损）", "流畅" };
            moreMenu.AddSegmented(qualityNames, cur < 0 ? 0 : 1,
                delegate(int i)
                {
                    ApplyQuality(i == 0 ? -1 : 7);
                    moreMenu.Hide();
                });
            StackPanel qhint = new StackPanel();
            qhint.Orientation = Orientation.Horizontal;
            qhint.Margin = new Thickness(9, 0, 9, 6);
            FrameworkElement hic = Icons.Create("info", 13, "textDim");
            hic.Margin = new Thickness(0, 0, 6, 0);
            qhint.Children.Add(hic);
            qhint.Children.Add(UiKit.Text("切换立即生效，无需重连", Theme.FsHint, "textDim"));
            moreMenu.AddContent(qhint);
            moreMenu.AddSeparator();
            moreMenu.AddItem("volume", "远程音频 / 会议麦克风…", delegate
            {
                OpenAudio();
            }, false, client.Plain, client.Plain ? "需 TLS" : "听声音 / 麦转发");
            moreMenu.AddItem("eye", showCornerOverlays ? "隐藏底部状态角标" : "显示底部状态角标", delegate
            {
                SetCornerOverlaysVisible(!showCornerOverlays);
            }, false, false, showCornerOverlays ? "左下/右下胶囊" : "已隐藏", !showCornerOverlays);
            moreMenu.AddItem("stats", "连接信息与统计", delegate
            {
                if (infoPanel.Visibility != Visibility.Visible) ToggleInfoPanel();
                else FillInfoPanel();
            });
            moreMenu.AddItem("help", "快捷键", delegate { ShowShortcuts(); });
            moreMenu.Show(toolMore);
        }

        void ShowShortcuts()
        {
            moreMenu.Clear();
            moreMenu.AddTitle("快捷键");
            moreMenu.AddKeyRow("F11", "全屏 / 退出全屏");
            moreMenu.AddKeyRow("Ctrl+Alt+Shift+F12", "释放键盘");
            moreMenu.AddKeyRow("Ctrl+滚轮", "缩放");
            moreMenu.AddKeyRow("Enter", "缩放框提交");
            moreMenu.AddKeyRow("Esc", "取消远端拖放 / 还原缩放");
            moreMenu.Show(toolMore);
        }

        // ------------------------------------------------------------------
        // 数据刷新
        // ------------------------------------------------------------------
        void RefreshChromeState()
        {
            if (pill == null) return;

            bool plain = client.Plain;
            pillSec.Text = plain ? "明文" : "TLS";
            pillSec.Foreground = Theme.Brush(plain ? "ovAmber" : "ovGreen");

            pillFps.Text = perfFpsShown > 0 ? string.Format("{0:F0} FPS", perfFpsShown) : "—";
            pillKb.Text = lastKbps >= 1024
                ? string.Format("{0:F1} MB/s", lastKbps / 1024.0)
                : string.Format("{0:F0} KB/s", lastKbps);
            pillMode.Text = ModeText();

            if (kbdText != null)
            {
                // 捕获态不重复“键盘已捕获”：只留图标 + 快捷键；释放态才展开提示。
                kbdText.Text = "键盘已释放 · 点击画面重新捕获";
                kbdText.Visibility = keyboardCaptured ? Visibility.Collapsed : Visibility.Visible;
                kbdText.Foreground = Theme.Brush(keyboardCaptured ? "ovText" : "ovAmber");
            }
            if (kbdChip != null)
                kbdChip.BorderBrush = Theme.Brush(keyboardCaptured ? "ovBorder" : "ovAmber");

            SyncSeg();
            SyncInputToggles();

            if (zoomBoxField != null && !zoomBoxField.IsKeyboardFocusWithin)
                zoomBoxField.Text = string.Format("{0:F0}%", (viewMode == ViewMode.Zoom ? zoom : effectiveScale) * 100);

            if (toolFull != null && lastFullscreenShown != fullscreen)
            {
                lastFullscreenShown = fullscreen;
                string label = fullscreen ? "退出全屏" : "全屏";
                string icon = fullscreen ? "fullscreen-exit" : "fullscreen";
                StackPanel sp = new StackPanel();
                sp.Orientation = Orientation.Horizontal;
                sp.VerticalAlignment = VerticalAlignment.Center;
                FrameworkElement ic = Icons.Create(icon, 16, "text2");
                ic.Margin = new Thickness(0, 0, 6, 0);
                sp.Children.Add(ic);
                TextBlock fullText = UiKit.Text(label, Theme.FsSub, "text2");
                sp.Children.Add(fullText);
                toolFull.Content = sp;
                // 重建内容后必须同步 Tag：窄窗收起文字靠 Tag 找 TextBlock。
                toolFull.Tag = fullText;
                fullText.Visibility = toolbarCompact ? Visibility.Collapsed : Visibility.Visible;
            }

            if (infoPanel != null && infoPanel.Visibility == Visibility.Visible) FillInfoPanel();

            // 通知 → 顶部消息区（全屏也可见）
            bool showNotice = notice != null && DateTime.Now < noticeUntil;
            if (noteBar != null)
            {
                if (showNotice)
                {
                    noteText.Text = notice;
                    bool bad = notice.IndexOf("失败", StringComparison.Ordinal) >= 0
                            || notice.IndexOf("错误", StringComparison.Ordinal) >= 0
                            || notice.IndexOf("超时", StringComparison.Ordinal) >= 0;
                    noteBar.BorderBrush = Theme.Brush(bad ? "redBorder" : "glassBorder");
                    noteBar.Visibility = Visibility.Visible;
                    bool hasAction = !string.IsNullOrEmpty(noticeActionText) && noticeAction != null;
                    noteAction.Visibility = hasAction ? Visibility.Visible : Visibility.Collapsed;
                    if (hasAction) noteAction.Content = noticeActionText;
                }
                else
                {
                    noteBar.Visibility = Visibility.Collapsed;
                    noticeAction = null;
                    noticeActionText = null;
                }
            }

            // 副屏只读或用户隐藏角标时同步可见性
            if (pill != null)
                pill.Visibility = (!docShotMode && showCornerOverlays) ? Visibility.Visible : Visibility.Collapsed;
            if (kbdChip != null)
                kbdChip.Visibility = (!docShotMode && showCornerOverlays && !subscreen) ? Visibility.Visible : Visibility.Collapsed;

            RefreshModeBanners();
            // 旧的居中扩展屏卡片与左上角标已被横幅替代：始终保持隐藏。
            if (extensionCard != null) extensionCard.Visibility = Visibility.Collapsed;
            if (subscreenBadge != null) subscreenBadge.Visibility = Visibility.Collapsed;
        }

        // ------------------------------------------------------------------
        // 本机正在被查看
        // ------------------------------------------------------------------
        void StartLocalWatch()
        {
            if (localWatch != null) return;
            localWatch = new DispatcherTimer();
            localWatch.Interval = TimeSpan.FromSeconds(5);
            localWatch.Tick += delegate(object s, EventArgs e) { PollLocalViewers(); };
            localWatch.Start();
            PollLocalViewers();
        }

        /// <summary>从远程控制窗「模式 → 多屏协同」切入多屏协同的回调（由工作台注入）。</summary>
        internal static Action<string, int, string, Window> OpenCollabHandler;

        /// <summary>
        /// "本机正在被多少人查看"的数据来源。合二为一的入口在启动时注入；
        /// 单独编译控制端（没有协助侧）时为 null，这段提示自然不显示。
        /// </summary>
        internal static Func<int> LocalViewersProvider;

        void PollLocalViewers()
        {
            try
            {
                localViewers = LocalViewersProvider != null ? LocalViewersProvider() : 0;
            }
            catch (Exception) { localViewers = 0; }
            if (pillLocal == null) return;
            if (localViewers > 0)
            {
                pillLocalText.Text = "本机正在被 " + localViewers + " 人查看";
                pillLocal.Visibility = Visibility.Visible;
            }
            else
            {
                pillLocal.Visibility = Visibility.Collapsed;
            }
        }
    }
}
