using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace NewLanVncViewer
{
    internal enum HostCardState
    {
        Idle,        // 从未连接 / 未在线
        Connecting,  // 正在连接
        Failed,      // 上次连接失败
        Connected    // 当前已打开会话
    }

    /// <summary>
    /// 首页的一张主机卡片：缩略图占位 + 别名 + 地址 + 状态点。
    /// 1a 只做占位图；1b 再接真实缩略图缓存。
    /// </summary>
    internal sealed class HostCard : Border
    {
        public HostEntry Entry { get; private set; }
        public HostCardState State { get; private set; }

        /// <summary>是否在线：已建立会话，或后台探测可达。</summary>
        public bool IsOnline
        {
            get { return State == HostCardState.Connected || (reachableKnown && reachable); }
        }
        // 文档截图：不要读真实缩略图缓存（可能包含用户桌面）。
        internal static bool DebugNoThumb;

        readonly Image thumbImage;
        readonly TextBlock thumbText;
        readonly Border staleBadge;
        readonly TextBlock title;
        readonly TextBlock subtitle;
        readonly TextBlock addrLine;
        readonly Ellipse dot;
        bool selected;
        bool reachableKnown;
        bool reachable;
        ContentControl actionSlot;
        Button moreBtn;
        string actionText = "";

        internal string DebugActionText { get { return actionText; } }

        public event Action<HostCard> DoubleClicked;
        public event Action<HostCard> ConnectRequested;
        public event Action<HostCard> CollabRequested;
        public event Action<HostCard> AppShareRequested;
        public event Action<HostCard> OptionsRequested;
        public event Action<HostCard> RenameRequested;
        public event Action<HostCard> ClearThumbRequested;
        public event Action<HostCard> DeleteRequested;
        /// <summary>卡片被单击选中（用于工作台清除上一张的选中态）。</summary>
        public event Action<HostCard> Selected;
        /// <summary>状态灯变化（连接中/已连接/在线/离线/失败）后通知工作台刷新计数。</summary>
        public event Action<HostCard> StateChanged;

        internal bool DebugSelected { get { return selected; } }

        public HostCard(HostEntry entry)
        {
            Entry = entry;
            Width = 200;
            Height = 174;
            Margin = new Thickness(6);
            // 走统一主题令牌：工作台/连接页在深色主题下不会是白块。
            Background = NewLanVnc.Theme.Brush("surface");
            BorderBrush = NewLanVnc.Theme.Brush("border");
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(8);
            Focusable = true;
            Cursor = Cursors.Hand;
            SnapsToDevicePixels = true;

            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(8);
            Child = sp;

            Grid thumbGrid = new Grid();
            thumbGrid.Height = 60;
            thumbGrid.ClipToBounds = true;
            Border thumbBg = new Border();
            thumbBg.CornerRadius = new CornerRadius(6);
            thumbBg.Background = new SolidColorBrush(Color.FromRgb(43, 47, 54));
            thumbGrid.Children.Add(thumbBg);

            thumbImage = new Image();
            // Uniform（不是 UniformToFill）：16:10/4:3 的远端留黑边，不裁掉任务栏
            thumbImage.Stretch = Stretch.Uniform;
            thumbImage.Visibility = Visibility.Collapsed;
            thumbGrid.Children.Add(thumbImage);

            thumbText = new TextBlock();
            thumbText.Foreground = new SolidColorBrush(Color.FromRgb(150, 156, 168));
            thumbText.FontSize = 26;
            thumbText.HorizontalAlignment = HorizontalAlignment.Center;
            thumbText.VerticalAlignment = VerticalAlignment.Center;
            thumbGrid.Children.Add(thumbText);

            staleBadge = new Border();
            staleBadge.Background = new SolidColorBrush(Color.FromArgb(190, 0, 0, 0));
            staleBadge.CornerRadius = new CornerRadius(3);
            staleBadge.Padding = new Thickness(5, 1, 5, 1);
            staleBadge.HorizontalAlignment = HorizontalAlignment.Right;
            staleBadge.VerticalAlignment = VerticalAlignment.Bottom;
            staleBadge.Margin = new Thickness(0, 0, 6, 6);
            staleBadge.Visibility = Visibility.Collapsed;
            TextBlock staleText = new TextBlock();
            staleText.Text = "缓存画面";
            staleText.Foreground = Brushes.White;
            staleText.FontSize = 12;
            staleBadge.Child = staleText;
            thumbGrid.Children.Add(staleBadge);

            sp.Children.Add(thumbGrid);

            Grid info = new Grid();
            info.Margin = new Thickness(2, 8, 2, 0);
            info.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            info.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel texts = new StackPanel();
            title = new TextBlock();
            title.FontSize = 13;
            title.FontWeight = FontWeights.SemiBold;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            title.Foreground = NewLanVnc.Theme.Brush("text");
            texts.Children.Add(title);

            addrLine = new TextBlock();
            addrLine.FontSize = 12;
            addrLine.FontFamily = new FontFamily("Consolas, Courier New");
            addrLine.Foreground = NewLanVnc.Theme.Brush("muted");
            addrLine.Margin = new Thickness(0, 2, 0, 0);
            addrLine.TextTrimming = TextTrimming.CharacterEllipsis;
            texts.Children.Add(addrLine);

            subtitle = new TextBlock();
            subtitle.FontSize = 12;
            subtitle.Foreground = NewLanVnc.Theme.Brush("muted");
            subtitle.Margin = new Thickness(0, 3, 0, 0);
            subtitle.TextTrimming = TextTrimming.CharacterEllipsis;
            texts.Children.Add(subtitle);
            Grid.SetColumn(texts, 0);
            info.Children.Add(texts);

            dot = new Ellipse();
            dot.Width = 8;
            dot.Height = 8;
            dot.VerticalAlignment = VerticalAlignment.Center;
            dot.Margin = new Thickness(6, 0, 0, 0);
            Grid.SetColumn(dot, 1);
            info.Children.Add(dot);

            sp.Children.Add(info);

            // 显式动作：连接 / 切换到窗口 / 重试 + 更多（保留双击连接）。
            Grid acts = new Grid();
            acts.Margin = new Thickness(2, 5, 2, 0);
            acts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            acts.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            actionSlot = new ContentControl();
            actionSlot.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(actionSlot, 0);
            acts.Children.Add(actionSlot);
            moreBtn = NewLanVnc.UiKit.IconButton("more", "更多（重命名 / 删除 / 连接选项）",
                NewLanVnc.BtnKind.Ghost, NewLanVnc.BtnSize.Sm);
            moreBtn.Width = 28;
            moreBtn.Height = 26;
            moreBtn.MinHeight = 26;
            moreBtn.MinWidth = 28;
            moreBtn.Margin = new Thickness(6, 0, 0, 0);
            moreBtn.Click += delegate(object s, RoutedEventArgs e)
            {
                e.Handled = true;
                if (ContextMenu == null) return;
                ContextMenu.PlacementTarget = moreBtn;
                ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                ContextMenu.IsOpen = true;
            };
            Grid.SetColumn(moreBtn, 1);
            acts.Children.Add(moreBtn);
            sp.Children.Add(acts);

            Refresh();
            SetState(HostCardState.Idle);

            // Border 没有 MouseDoubleClick：用 ClickCount 判断双击。
            MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                // 点在「连接/更多」按钮上时交给按钮，避免第二次点击被当成卡片双击。
                if (actionSlot != null && (actionSlot.IsMouseOver || moreBtn.IsMouseOver)) return;
                Focus();
                Select(true);
                if (e.ClickCount == 2)
                {
                    Action<HostCard> h = DoubleClicked;
                    if (h != null) h(this);
                    e.Handled = true;
                }
            };
            KeyDown += OnKeyDown;

            ContextMenu menu = new ContextMenu();
            MenuItem connect = new MenuItem();
            connect.Header = "连接 / 激活";
            connect.Click += delegate { Fire(ConnectRequested); };
            menu.Items.Add(connect);
            MenuItem collabItem = new MenuItem();
            collabItem.Header = "多屏协同连接";
            collabItem.Click += delegate { Fire(CollabRequested); };
            menu.Items.Add(collabItem);
            MenuItem appShareItem = new MenuItem();
            appShareItem.Header = "应用共享（借用 AI）";
            appShareItem.Click += delegate { Fire(AppShareRequested); };
            menu.Items.Add(appShareItem);
            MenuItem options = new MenuItem();
            options.Header = "连接选项…";
            options.Click += delegate { Fire(OptionsRequested); };
            menu.Items.Add(options);
            MenuItem rename = new MenuItem();
            rename.Header = "重命名";
            rename.Click += delegate { Fire(RenameRequested); };
            menu.Items.Add(rename);
            MenuItem clearThumb = new MenuItem();
            clearThumb.Header = "清除此主机缩略图";
            clearThumb.Click += delegate { Fire(ClearThumbRequested); };
            menu.Items.Add(clearThumb);
            menu.Items.Add(new Separator());
            MenuItem del = new MenuItem();
            del.Header = "删除";
            del.Click += delegate { Fire(DeleteRequested); };
            menu.Items.Add(del);
            ContextMenu = menu;
        }

        public void Refresh()
        {
            string name = string.IsNullOrEmpty(Entry.Name) ? AddressOnly() : Entry.Name;
            title.Text = name;
            if (addrLine != null) addrLine.Text = Entry.Address;
            subtitle.Text = (StateText() + TimeText()).TrimStart(' ', '·');
            thumbText.Text = string.IsNullOrEmpty(name) ? "?" : name.Substring(0, 1).ToUpperInvariant();
            ApplyLook();
            UpdateAction();

            // 只在还没加载过时读盘；会话结束/切换开关后 Source 为 null 会重新加载
            if (thumbImage.Source == null && !DebugNoThumb)
            {
                ImageSource img = ThumbCache.Load(Entry.Address);
                if (img != null)
                {
                    thumbImage.Source = img;
                    thumbImage.Visibility = Visibility.Visible;
                    thumbText.Visibility = Visibility.Collapsed;
                    staleBadge.Visibility = ThumbCache.IsStale(Entry.Address)
                        ? Visibility.Visible : Visibility.Collapsed;
                }
            }

            ToolTip = Entry.Address + (Entry.LastConnected > 0
                ? "\r\n上次连接：" + new DateTime(Entry.LastConnected, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : "\r\n从未连接");
        }

        string AddressOnly()
        {
            string a = Entry.Address ?? "";
            int i = a.LastIndexOf(':');
            return i > 0 ? a.Substring(0, i) : a;
        }

        public void SetState(HostCardState state)
        {
            State = state;
            switch (state)
            {
                case HostCardState.Connecting:
                    dot.Fill = NewLanVnc.Theme.Brush("amber");
                    break;
                case HostCardState.Connected:
                    // 蓝 = 我的会话（与"在线"的绿区分开）。
                    dot.Fill = NewLanVnc.Theme.Brush("accent");
                    break;
                case HostCardState.Failed:
                    dot.Fill = NewLanVnc.Theme.Brush("red");
                    break;
                default:
                    dot.Fill = NewLanVnc.Theme.Brush(reachableKnown && !reachable ? "faint"
                        : reachable ? "green" : "faint");
                    break;
            }
            Refresh();
            Fire(StateChanged);
        }

        /// <summary>
        /// 空闲状态灯（由后台探测驱动）：不可达=灰；可达=绿。
        /// 正在连接/已连接的会话状态优先，探测不覆盖。
        /// </summary>
        public void SetReachable(bool isReachable, bool verified)
        {
            reachableKnown = true;
            reachable = isReachable;
            if (State == HostCardState.Connecting || State == HostCardState.Connected) return;
            dot.Fill = NewLanVnc.Theme.Brush(isReachable ? "green" : "faint");
            ApplyLook();
            Refresh();
            Fire(StateChanged);
        }

        public void Select(bool on)
        {
            selected = on;
            ApplyLook();
            if (on) Fire(Selected);
        }

        void ApplyLook()
        {
            string border;
            if (selected) border = "accent";
            else if (State == HostCardState.Connected) border = "accentBorder";
            else if (State == HostCardState.Failed) border = "redBorder";
            else if (reachableKnown && reachable) border = "greenBorder";
            else border = "border";
            BorderBrush = NewLanVnc.Theme.Brush(border);
            BorderThickness = new Thickness(selected ? 2 : 1);
            Background = NewLanVnc.Theme.Brush(selected ? "accentSoft" : "surface");
        }

        /// <summary>卡片底部的显式动作按钮：连接 / 切换到窗口 / 重试。</summary>
        void UpdateAction()
        {
            if (actionSlot == null) return;
            string icon;
            string text;
            NewLanVnc.BtnKind kind = NewLanVnc.BtnKind.Normal;
            bool enabled = true;
            switch (State)
            {
                case HostCardState.Connecting:
                    icon = "link"; text = "连接中…"; enabled = false;
                    break;
                case HostCardState.Connected:
                    icon = "window"; text = "切换到窗口"; kind = NewLanVnc.BtnKind.Primary;
                    break;
                case HostCardState.Failed:
                    icon = "refresh"; text = "重试";
                    break;
                default:
                    icon = "link"; text = "连接";
                    break;
            }
            Button b = NewLanVnc.UiKit.Button(null, kind, NewLanVnc.BtnSize.Sm);
            b.Height = 26;
            b.Padding = new Thickness(8, 0, 8, 0);
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.IsEnabled = enabled;
            string tone = kind == NewLanVnc.BtnKind.Primary ? "onAccent" : "text2";
            StackPanel row = new StackPanel();
            row.Orientation = Orientation.Horizontal;
            row.HorizontalAlignment = HorizontalAlignment.Center;
            row.VerticalAlignment = VerticalAlignment.Center;
            FrameworkElement ic = NewLanVnc.Icons.Create(icon, 13, tone);
            ic.Margin = new Thickness(0, 0, 5, 0);
            row.Children.Add(ic);
            row.Children.Add(NewLanVnc.UiKit.Text(text, NewLanVnc.Theme.FsSub, tone, true));
            b.Content = row;
            b.Click += delegate { Fire(ConnectRequested); };
            actionSlot.Content = b;
            actionText = text;
        }

        /// <summary>查看窗关闭后新缩略图已异步写好：清掉旧 Source 才会重新读盘。</summary>
        public void ReloadThumb()
        {
            thumbImage.Source = null;
            thumbImage.Visibility = Visibility.Collapsed;
            thumbText.Visibility = Visibility.Visible;
            staleBadge.Visibility = Visibility.Collapsed;
            Refresh();
        }

        /// <summary>副标题里的相对时间，不用悬停也能看出多久没连过。</summary>
        string TimeText()
        {
            if (Entry.LastConnected <= 0) return "  · 从未连接";
            DateTime t = new DateTime(Entry.LastConnected, DateTimeKind.Utc).ToLocalTime();
            TimeSpan d = DateTime.Now - t;
            if (d.TotalMinutes < 1) return "  · 刚刚";
            if (d.TotalHours < 1) return "  · " + (int)d.TotalMinutes + " 分钟前";
            if (d.TotalDays < 1) return "  · " + (int)d.TotalHours + " 小时前";
            if (d.TotalDays < 7) return "  · " + (int)d.TotalDays + " 天前";
            return "  · " + t.ToString("MM-dd");
        }

        string StateText()
        {
            switch (State)
            {
                case HostCardState.Connecting: return "  · 连接中…";
                case HostCardState.Connected: return "  · 已连接";
                case HostCardState.Failed: return "  · 上次失败";
                default:
                    return reachableKnown ? (reachable ? "  · 在线" : "  · 离线") : "";
            }
        }

        void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Left) { MoveFocus(new TraversalRequest(FocusNavigationDirection.Left)); e.Handled = true; }
            else if (e.Key == Key.Right) { MoveFocus(new TraversalRequest(FocusNavigationDirection.Right)); e.Handled = true; }
            else if (e.Key == Key.Up) { MoveFocus(new TraversalRequest(FocusNavigationDirection.Up)); e.Handled = true; }
            else if (e.Key == Key.Down) { MoveFocus(new TraversalRequest(FocusNavigationDirection.Down)); e.Handled = true; }
            else if (e.Key == Key.Enter) { Fire(ConnectRequested); e.Handled = true; }
            else if (e.Key == Key.F2) { Fire(RenameRequested); e.Handled = true; }
            else if (e.Key == Key.Delete) { Fire(DeleteRequested); e.Handled = true; }
        }

        void Fire(Action<HostCard> handler)
        {
            if (handler != null) handler(this);
        }
    }
}
