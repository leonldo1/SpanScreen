using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace NewLanVncViewer
{
    /// <summary>
    /// 控制端首页：卡片网格 + 顶部地址/搜索 + 底部状态。
    /// 连接逻辑（TLS/证书/打开查看窗/多会话）保持原样，只换界面。
    /// </summary>
    internal sealed class ConnectionWindow : Window
    {
        readonly TextBox filter;
        readonly WrapPanel cardsPanel;
        readonly TextBlock status;
        readonly Dictionary<string, ViewerWindow> openViews = new Dictionary<string, ViewerWindow>();
        readonly Dictionary<string, HostCard> cards = new Dictionary<string, HostCard>();
        // 正在连接的 key（host:port）：防止同一台被点两次；不同主机可并发。
        readonly HashSet<string> connecting = new HashSet<string>();
        HwndSource hwndSource;
        bool inviteOpen;
        uint lastInviteSeq;
        DispatcherTimer inviteTimer;
        const int WM_CLIPBOARDUPDATE = 0x031D;

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool AddClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll")]
        static extern uint GetClipboardSequenceNumber();

        public ConnectionWindow()
        {
            Title = "SpanScreen 控制端";
            Width = 1000;
            Height = 700;
            MinWidth = 760;
            MinHeight = 520;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Microsoft YaHei UI");
            FontSize = 13;
            Background = new SolidColorBrush(Color.FromRgb(245, 246, 248));

            Grid root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Content = root;

            // ── 顶栏 ───────────────────────────────────────────────
            Border top = new Border();
            top.Background = Brushes.White;
            top.BorderBrush = new SolidColorBrush(Color.FromRgb(228, 230, 235));
            top.BorderThickness = new Thickness(0, 0, 0, 1);
            top.Padding = new Thickness(20, 14, 20, 14);
            Grid.SetRow(top, 0);
            root.Children.Add(top);

            Grid topGrid = new Grid();
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.Child = topGrid;

            StackPanel brand = new StackPanel();
            brand.VerticalAlignment = VerticalAlignment.Center;
            brand.Margin = new Thickness(0, 0, 18, 0);
            TextBlock title = new TextBlock();
            title.Text = "SpanScreen";
            title.FontSize = 17;
            title.FontWeight = FontWeights.SemiBold;
            brand.Children.Add(title);
            TextBlock sub = new TextBlock();
            sub.Text = "控制端";
            sub.FontSize = 11;
            sub.Foreground = Brushes.Gray;
            brand.Children.Add(sub);
            Grid.SetColumn(brand, 0);
            topGrid.Children.Add(brand);

            filter = new TextBox();
            filter.Height = 34;
            filter.Padding = new Thickness(10, 0, 10, 0);
            filter.VerticalContentAlignment = VerticalAlignment.Center;
            filter.FontSize = 13;
            filter.BorderBrush = new SolidColorBrush(Color.FromRgb(210, 214, 220));
            filter.BorderThickness = new Thickness(1);
            filter.ToolTip = "输入 IP:端口 回车直接连接；输入文字筛选主机";
            filter.TextChanged += delegate { ApplyFilter(); };
            filter.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Return) { TryConnectFromInput(); e.Handled = true; }
            };
            Grid.SetColumn(filter, 1);
            topGrid.Children.Add(filter);

            Button add = new Button();
            add.Content = "连接";
            add.Height = 34;
            add.Width = 76;
            add.Margin = new Thickness(10, 0, 0, 0);
            add.Click += delegate { TryConnectFromInput(); };
            Grid.SetColumn(add, 2);
            topGrid.Children.Add(add);

            // ── 卡片区 ─────────────────────────────────────────────
            ScrollViewer scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            scroll.Padding = new Thickness(12);
            Grid.SetRow(scroll, 1);
            root.Children.Add(scroll);

            cardsPanel = new WrapPanel();
            cardsPanel.Orientation = Orientation.Horizontal;
            cardsPanel.Margin = new Thickness(4);
            scroll.Content = cardsPanel;

            // ── 状态栏 ─────────────────────────────────────────────
            Border bottom = new Border();
            bottom.Background = Brushes.White;
            bottom.BorderBrush = new SolidColorBrush(Color.FromRgb(228, 230, 235));
            bottom.BorderThickness = new Thickness(0, 1, 0, 0);
            bottom.Padding = new Thickness(16, 6, 16, 6);
            Grid.SetRow(bottom, 2);
            root.Children.Add(bottom);

            Grid bottomGrid = new Grid();
            bottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bottom.Child = bottomGrid;

            status = new TextBlock();
            status.Foreground = Brushes.DimGray;
            status.VerticalAlignment = VerticalAlignment.Center;
            status.Text = "就绪";
            Grid.SetColumn(status, 0);
            bottomGrid.Children.Add(status);

            // 「缓存缩略图」勾选已移除：固定为总是缓存。
            // 之前被关掉的话这里要恢复，否则旧配置会让缩略图一直不显示。
            if (!ThumbCache.Enabled) ThumbCache.SetEnabled(true);

            TextBlock ver = new TextBlock();
            // 版本号读程序集，不硬编码（避免每次升级忘改）
            ver.Text = "TLS 加密 · v" + typeof(ConnectionWindow).Assembly.GetName().Version.ToString(4);
            ver.Foreground = Brushes.Gray;
            ver.FontSize = 11;
            ver.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(ver, 2);
            bottomGrid.Children.Add(ver);

            Loaded += delegate
            {
                lastInviteSeq = GetClipboardSequenceNumber();
                LoadHosts();
                if (!string.IsNullOrEmpty(Program.StartupAddress))
                {
                    filter.Text = Program.StartupAddress;
#if DEBUG
                    string testPw = Environment.GetEnvironmentVariable("NEWLANVNC_TEST_PASSWORD");
                    if (!string.IsNullOrEmpty(testPw))
                    {
                        Dispatcher.BeginInvoke((Action)delegate
                        {
                            TryConnectFromInput(testPw);
                        });
                        return;
                    }
#endif
                }
                filter.Focus();
                StartProbe();
            };

            SourceInitialized += delegate
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                hwndSource = HwndSource.FromHwnd(hwnd);
                if (hwndSource != null) hwndSource.AddHook(WndProc);
                try { AddClipboardFormatListener(hwnd); } catch (Exception) { }
            };

            // 剪贴板监听用消息 + 1 秒轮询双保险：某些桌面/安全软件会吞 WM_CLIPBOARDUPDATE。
            inviteTimer = new DispatcherTimer();
            inviteTimer.Interval = TimeSpan.FromSeconds(1);
            inviteTimer.Tick += delegate { CheckClipboardInvite(); };
            inviteTimer.Start();

            Closed += delegate
            {
                inviteTimer.Stop();
                if (hwndSource != null)
                {
                    try { RemoveClipboardFormatListener(hwndSource.Handle); } catch (Exception) { }
                    hwndSource.RemoveHook(WndProc);
                    hwndSource = null;
                }
                StopProbe();   // 关掉主界面就不再探测
                ViewerWindow[] all;
                lock (openViews)
                {
                    all = new ViewerWindow[openViews.Count];
                    openViews.Values.CopyTo(all, 0);
                    openViews.Clear();
                }
                foreach (ViewerWindow v in all)
                {
                    try { v.Close(); } catch (Exception) { }
                }
            };
        }

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_CLIPBOARDUPDATE)
            {
                Dispatcher.BeginInvoke((Action)CheckClipboardInvite);
            }
            return IntPtr.Zero;
        }

        /// <summary>剪贴板里出现受控端“一键复制”的连接信息时，只弹确认窗，不自动连接。</summary>
        void CheckClipboardInvite()
        {
            if (inviteOpen || !IsLoaded) return;
            uint seq = GetClipboardSequenceNumber();
            if (seq != 0 && seq == lastInviteSeq) return;
            // 协助通道刚写进来的剪贴板（本机被控端会话助手写的）：不弹邀请框。
            if (AssistClipMarker.IsAssistWrite(seq)) { lastInviteSeq = seq; return; }
            string text;
            try
            {
                if (!Clipboard.ContainsText()) return;
                text = Clipboard.GetText();
            }
            catch (Exception) { return; }
            lastInviteSeq = seq;
            string address, password, expiry;
            if (!InviteParser.TryParse(text, out address, out password, out expiry)) return;
            if (InviteParser.IsSelfInvite(address, password, 0, null)) return;


            inviteOpen = true;
            try
            {
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Show();
                Activate();
                ConnectInviteDialog dlg = new ConnectInviteDialog(address, password, expiry);
                dlg.Owner = this;
                if (dlg.ShowDialog() == true)
                {
                    filter.Text = address;
                    TryConnectFromInput(password);
                }
            }
            catch (Exception e) { Log.Write("clipboard invite dialog: " + e); }
            finally { inviteOpen = false; }
        }

        // ── 卡片与数据 ─────────────────────────────────────────────

        void LoadHosts()
        {
            cardsPanel.Children.Clear();
            cards.Clear();

            List<HostEntry> list = HostStore.Load();
            if (list.Count == 0)
            {
                foreach (string s in RecentStore.Load())
                {
                    HostEntry e = new HostEntry();
                    e.Address = s;
                    list.Add(e);
                }
                if (list.Count > 0) HostStore.Save(list);
            }

            list.Sort(delegate(HostEntry a, HostEntry b)
            {
                if (a.LastConnected != b.LastConnected) return b.LastConnected.CompareTo(a.LastConnected);
                return string.Compare(a.Address, b.Address, StringComparison.OrdinalIgnoreCase);
            });

            foreach (HostEntry e in list)
            {
                HostCard card = new HostCard(e);
                card.DoubleClicked += delegate(HostCard c) { ConnectCard(c); };
                card.ConnectRequested += delegate(HostCard c) { ConnectCard(c); };
                // 存了密码的主机也能从这里改「标准 VNC（明文）」等选项
                card.OptionsRequested += delegate(HostCard c) { ConnectCard(c, null, true); };
                card.RenameRequested += delegate(HostCard c) { RenameHost(c); };
                card.ClearThumbRequested += delegate(HostCard c)
                {
                    ThumbCache.Delete(c.Entry.Address);
                    c.ReloadThumb();
                    status.Text = "已清除缩略图：" + c.Entry.Address;
                };
                card.DeleteRequested += delegate(HostCard c) { DeleteHost(c); };
                string key = HostKey(e.Address);
                cards[key] = card;
                cardsPanel.Children.Add(card);
            }

            cardsPanel.Children.Add(BuildAddCard());

            if (list.Count == 0)
                status.Text = "还没有主机。在上方输入 IP:端口 回车即可连接，成功后会自动加入这里。";
        }

        Border BuildAddCard()
        {
            Border b = new Border();
            b.Width = 196;
            b.Height = 152;
            b.Margin = new Thickness(8);
            b.CornerRadius = new CornerRadius(8);
            b.BorderThickness = new Thickness(1);
            b.BorderBrush = new SolidColorBrush(Color.FromRgb(210, 214, 220));
            b.Background = new SolidColorBrush(Color.FromRgb(250, 251, 253));
            b.Cursor = Cursors.Hand;

            StackPanel sp = new StackPanel();
            sp.HorizontalAlignment = HorizontalAlignment.Center;
            sp.VerticalAlignment = VerticalAlignment.Center;
            TextBlock plus = new TextBlock();
            plus.Text = "＋";
            plus.FontSize = 26;
            plus.Foreground = new SolidColorBrush(Color.FromRgb(120, 128, 140));
            plus.HorizontalAlignment = HorizontalAlignment.Center;
            sp.Children.Add(plus);
            TextBlock label = new TextBlock();
            label.Text = "添加主机";
            label.FontSize = 12;
            label.Foreground = Brushes.Gray;
            label.HorizontalAlignment = HorizontalAlignment.Center;
            sp.Children.Add(label);
            b.Child = sp;

            b.MouseLeftButtonDown += delegate
            {
                // 「添加主机」= 只保存 IP:端口 / 密码 / 名称，不连接。
                AddHostDialog dlg = new AddHostDialog();
                dlg.Owner = this;
                if (dlg.ShowDialog() != true || dlg.Result == null) return;
                HostEntry added = dlg.Result;
                string key = HostKey(added.Address);
                HostStore.Update(delegate(List<HostEntry> list)
                {
                    // 同地址已存在就覆盖，不重复加
                    list.RemoveAll(delegate(HostEntry e) { return HostKey(e.Address) == key; });
                    list.Add(added);
                });
                RebuildCards();
                status.Text = "已保存：" + added.Address + "（未连接）";
            };
            return b;
        }

        void ApplyFilter()
        {
            string q = (filter.Text ?? "").Trim();
            if (q.Length == 0)
            {
                foreach (HostCard c in cards.Values) c.Visibility = Visibility.Visible;
                return;
            }
            foreach (KeyValuePair<string, HostCard> kv in cards)
            {
                HostEntry e = kv.Value.Entry;
                bool hit = (e.Address ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                    || (e.Name ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
                kv.Value.Visibility = hit ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        // ── 连接 ───────────────────────────────────────────────────

        void TryConnectFromInput(string passwordOverride = null)
        {
            string text = (filter.Text ?? "").Trim();
            string host;
            int port;
            if (!ParseAddress(text, out host, out port))
            {
                // 不是地址：若过滤后只剩一张卡片，回车直接连它（输入"产线"就能连）
                HostCard only = null;
                int hit = 0;
                foreach (KeyValuePair<string, HostCard> kv in cards)
                {
                    if (kv.Value.Visibility != Visibility.Visible) continue;
                    only = kv.Value;
                    hit++;
                }
                if (hit == 1 && only != null) { ConnectCard(only); return; }
                status.Text = "地址格式不对，例如 10.1.2.3:16000";
                return;
            }
            string key = host + ":" + port;
            HostCard card;
            if (cards.TryGetValue(key, out card))
            {
                ConnectCard(card, passwordOverride);
                return;
            }
            // 不在列表里：临时建一个 entry 连接，成功后（记住密码）才落盘
            HostEntry entry = new HostEntry();
            entry.Address = key;
            HostCard temp = new HostCard(entry);
            ConnectEntry(temp, passwordOverride, false);
        }

        void ConnectCard(HostCard card, string passwordOverride = null, bool forceDialog = false)
        {
            ViewerWindow opened;
            lock (openViews) openViews.TryGetValue(HostKey(card.Entry.Address), out opened);
            if (opened != null)
            {
                if (opened.WindowState == WindowState.Minimized)
                    opened.WindowState = WindowState.Normal;
                opened.Activate();
                status.Text = "该主机已连接，已切换到现有窗口：" + card.Entry.Address;
                return;
            }
            ConnectEntry(card, passwordOverride, true, forceDialog);
        }

        void ConnectEntry(HostCard card, string passwordOverride, bool knownHost,
            bool forceDialog = false)
        {
            string host, key;
            int port;
            if (!ParseAddress(card.Entry.Address, out host, out port))
            {
                status.Text = "地址无效：" + card.Entry.Address;
                return;
            }
            // 合二为一后本机也在 16000 上监听：连本机正在监听的端口就是连自己
            //（会弹证书确认、会话状态混乱），直接拒绝。
            if (IsSelfEndpoint(host, port))
            {
                status.Text = "这是本机正在监听的端口，不能连接自己。";
                return;
            }
            key = host + ":" + port;

            // 删主机后重新输入同一地址：已在会话中就直接激活，别再开第二个窗口
            ViewerWindow opened;
            lock (openViews) openViews.TryGetValue(key, out opened);
            if (opened != null)
            {
                if (opened.WindowState == WindowState.Minimized)
                    opened.WindowState = WindowState.Normal;
                opened.Activate();
                status.Text = "该主机已连接，已切换到现有窗口：" + key;
                return;
            }

            if (connecting.Contains(key)) return;

            string pw = passwordOverride;
            bool remember = false;
            bool plain = card.Entry.Plain;
            if (string.IsNullOrEmpty(pw))
            {
                pw = card.Entry.Password;
                remember = !string.IsNullOrEmpty(pw);
            }
            if (forceDialog || string.IsNullOrEmpty(pw))
            {
                ConnectDialog.Result r = ConnectDialog.Ask(this, key, pw ?? "", plain);
                if (r == null) return;
                pw = r.Password;
                remember = r.Remember;
                plain = r.PlainVnc;
            }

            connecting.Add(key);
            card.SetState(HostCardState.Connecting);
            status.Text = "正在连接 " + key + "（TLS）…";
            string addr = key;

            Task.Run((Action)delegate
            {
                RfbClient client = null;
                try
                {
                    client = RfbConnector.Connect(host, port, pw, this, plain);
                    RecentStore.Add(addr);
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        connecting.Remove(key);
                        // 成功才落盘：记住密码才写密码；否则只更新最近连接时间
                        TouchHost(addr, remember ? pw : null, plain);
                        card.SetState(HostCardState.Connected);
                        if (!knownHost) RebuildCards();
                        OpenViewer(client, addr);
                    });
                }
                catch (Exception e)
                {
                    if (client != null) client.Dispose();
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        connecting.Remove(key);
                        // 用异常类型判断，不依赖提示文案（改文案不会静默失效）
                        bool certCancelled = e is CertNotTrustedException;
                        card.SetState(certCancelled ? HostCardState.Idle : HostCardState.Failed);
                        string failMsg = "连接失败：" + e.Message;
                        status.Text = failMsg;
                        if (knownHost) card.Refresh();
                        // 必须弹窗：只在卡片上显示"失败"用户看不到原因，还会以为卡住了。
                        // 证书变化由 CertTrustDialog 弹框，用户主动取消不弹，避免重复/打扰。
                        if (!certCancelled && !(e is CertMismatchException))
                        {
                            try
                            {
                                MessageBox.Show(this, failMsg, "连接失败",
                                    MessageBoxButton.OK, MessageBoxImage.Warning);
                            }
                            catch (Exception) { }
                        }
                    });
                }
            });
        }

        /// <summary>连接成功：更新最近连接时间；密码非空则同时更新保存的密码。</summary>
        void TouchHost(string addr, string passwordOrNull, bool plain)
        {
            try
            {
                string key = HostKey(addr);
                // 整段锁：两个会话同时结束时不会互相覆盖
                HostStore.Update(delegate(List<HostEntry> list)
                {
                    HostEntry entry = null;
                    foreach (HostEntry e in list)
                    {
                        if (HostKey(e.Address) == key) { entry = e; break; }
                    }
                    if (entry == null)
                    {
                        entry = new HostEntry();
                        entry.Address = key;
                        list.Add(entry);
                    }
                    if (!string.IsNullOrEmpty(passwordOrNull)) entry.Password = passwordOrNull;
                    entry.Plain = plain;
                    entry.LastConnected = DateTime.UtcNow.Ticks;
                });
                MaybeUpdateSavedPassword(key, passwordOrNull);
            }
            catch (Exception) { }
        }

        void RebuildCards()
        {
            string q = filter.Text;
            LoadHosts();
            ApplyFilter();
            filter.Text = q;
        }

        // ── 卡片操作 ───────────────────────────────────────────────

        void RenameHost(HostCard card)
        {
            string name = PromptDialog.Ask(this, "重命名主机", card.Entry.Address, card.Entry.Name);
            if (name == null) return;
            string key = HostKey(card.Entry.Address);
            HostStore.Update(delegate(List<HostEntry> list)
            {
                foreach (HostEntry e in list)
                {
                    if (HostKey(e.Address) != key) continue;
                    e.Name = name.Trim();
                    break;
                }
            });
            card.Entry.Name = name.Trim();
            card.Refresh();
            status.Text = "已重命名：" + (name.Trim().Length > 0 ? name.Trim() : card.Entry.Address);
        }

        void DeleteHost(HostCard card)
        {
            if (MessageBox.Show(this,
                "确定删除这台主机吗？\r\n" + card.Entry.Address + "\r\n\r\n（不会断开当前已打开的会话）",
                "删除主机", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
            string key = HostKey(card.Entry.Address);
            HostStore.Update(delegate(List<HostEntry> list)
            {
                list.RemoveAll(delegate(HostEntry e) { return HostKey(e.Address) == key; });
            });
            // 删主机连带删缩略图：缓存里可能含对方屏幕内容
            ThumbCache.Delete(card.Entry.Address);
            status.Text = "已删除：" + card.Entry.Address;
            LoadHosts();
        }

        // ── 查看窗 ─────────────────────────────────────────────────

        void OpenViewer(RfbClient client, string addr)
        {
            try
            {
                string key = HostKey(client.Host + ":" + client.Port);
                ViewerWindow viewer = new ViewerWindow(client, addr);
                lock (openViews) openViews[key] = viewer;
                viewer.Closed += delegate
                {
                    lock (openViews)
                    {
                        ViewerWindow cur;
                        if (openViews.TryGetValue(key, out cur) && cur == viewer) openViews.Remove(key);
                    }
                    HostCard card;
                    if (cards.TryGetValue(key, out card))
                    {
                        card.SetState(HostCardState.Idle);
                        // 缩略图是关窗后异步写的：稍等再读，否则会读到旧图
                        Task.Delay(800).ContinueWith(delegate
                        {
                            try { Dispatcher.BeginInvoke((Action)card.ReloadThumb); } catch (Exception) { }
                        });
                    }
                    status.Text = "已断开：" + key;
                    Activate();
                };
                viewer.Show();
                status.Text = "已连接：" + key;
            }
            catch (Exception e)
            {
                client.Dispose();
                status.Text = "无法打开查看窗口：" + e.Message;
            }
        }

        /// <summary>连接成功后：若该主机存过密码且与本次不一致，询问是否更新。</summary>
        void MaybeUpdateSavedPassword(string key, string usedPassword)
        {
            if (string.IsNullOrEmpty(usedPassword)) return;
            List<HostEntry> list = HostStore.Load();
            HostEntry entry = null;
            foreach (HostEntry e in list)
                if (HostKey(e.Address) == key) { entry = e; break; }
            if (entry == null || entry.Password.Length == 0 || entry.Password == usedPassword) return;
            if (MessageBox.Show(this,
                "该主机本次密码与保存的密码不一致，是否更新？",
                "更新常用主机密码", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            HostStore.Update(delegate(List<HostEntry> all)
            {
                foreach (HostEntry e in all)
                {
                    if (HostKey(e.Address) != key) continue;
                    e.Password = usedPassword;
                    break;
                }
            });
        }

        // ── 地址解析 ───────────────────────────────────────────────

        static bool ParseAddress(string text, out string host, out int port)
        {
            host = text == null ? "" : text.Trim();
            port = 16000;
            if (host.Length == 0) return false;

            // [::1]:16000 —— 方括号形式
            if (host[0] == '[')
            {
                int close = host.IndexOf(']');
                if (close < 0) return false;
                string inner = host.Substring(1, close - 1).Trim();
                string rest = host.Substring(close + 1).Trim();
                host = inner;
                if (rest.StartsWith(":", StringComparison.Ordinal))
                {
                    int p;
                    if (!int.TryParse(rest.Substring(1).Trim(), out p) || p <= 0 || p > 65535) return false;
                    port = p;
                }
                return host.Length > 0;
            }

            int idx = host.LastIndexOf(':');
            if (idx > 0 && host.IndexOf(':') == idx)
            {
                int p;
                if (int.TryParse(host.Substring(idx + 1).Trim(), out p) && p > 0 && p <= 65535)
                {
                    port = p;
                    host = host.Substring(0, idx).Trim();
                }
            }
            return host.Length > 0;
        }

        // ── 状态灯探测（只在主界面打开期间，每 30 秒一次 TCP 探测）────────────
        System.Windows.Threading.DispatcherTimer probeTimer;
        int probing;

        void StartProbe()
        {
            if (probeTimer != null) return;
            probeTimer = new System.Windows.Threading.DispatcherTimer();
            probeTimer.Interval = TimeSpan.FromSeconds(30);
            probeTimer.Tick += delegate { ProbeAll(); };
            probeTimer.Start();
            ProbeAll();   // 打开主界面立刻探一次
        }

        void StopProbe()
        {
            if (probeTimer == null) return;
            probeTimer.Stop();
            probeTimer = null;
        }

        /// <summary>
        /// 灰=不可达；黄=对方已开协助（端口通）；绿=上次用保存的密码连上过。
        /// 只做 TCP 连接，不登录、不占被控端会话。
        /// </summary>
        void ProbeAll()
        {
            if (System.Threading.Interlocked.Exchange(ref probing, 1) == 1) return;
            List<HostCard> snapshot = new List<HostCard>(cards.Values);
            Task.Run((Action)delegate
            {
                try
                {
                    foreach (HostCard card in snapshot)
                    {
                        HostEntry e = card.Entry;
                        string host;
                        int port;
                        if (!ParseAddress(e.Address, out host, out port)) continue;
                        // 本机地址不探测：合二为一后自己就在监听，探自己没有意义。
                        if (IsLocalAddress(host)) continue;
                        bool ok = TcpProbe(host, port);
                        bool verified = e.LastConnected > 0 && !string.IsNullOrEmpty(e.Password);
                        HostCard c = card;
                        Dispatcher.BeginInvoke((Action)delegate
                        {
                            if (!cards.ContainsValue(c)) return;   // 期间被删了
                            c.SetReachable(ok, verified);
                        });
                    }
                }
                finally { System.Threading.Interlocked.Exchange(ref probing, 0); }
            });
        }

        static bool TcpProbe(string host, int port)
        {
            System.Net.Sockets.TcpClient tcp = new System.Net.Sockets.TcpClient();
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

        /// <summary>地址是不是本机（回环 / 本机任一网卡的 IPv4/IPv6）。主机名按非本机处理。</summary>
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
                    {
                        if (ua.Address.Equals(ip)) return true;
                    }
                }
            }
            catch (Exception) { }
            return false;
        }

        /// <summary>本机地址 + 本机该端口已有人在监听（多半就是本机的协助服务）= 连自己。</summary>
        static bool IsSelfEndpoint(string host, int port)
        {
            if (!IsLocalAddress(host)) return false;
            System.Net.Sockets.TcpListener probe =
                new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
            try
            {
                probe.Start();
                probe.Stop();
                return false;   // 没人监听：不是自连（连了也会失败）
            }
            catch (System.Net.Sockets.SocketException) { return true; }
            finally { try { probe.Stop(); } catch (Exception) { } }
        }

        /// <summary>主机归一化标识：IP[:端口] 与 IP:16000 视为同一台。</summary>
        static string HostKey(string addr)
        {
            string host;
            int port;
            if (!ParseAddress(addr, out host, out port)) return (addr ?? "").Trim().ToLowerInvariant();
            return (host + ":" + port).ToLowerInvariant();
        }
    }
}
