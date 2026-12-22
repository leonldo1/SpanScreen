using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NewLanVnc;

namespace NewLanVncViewer
{
    /// <summary>
    /// 控制端聊天窗：文本 + 文件/图片，记录不保存。
    /// 接收文件默认保存到 下载\LAN-VNC接收，可另存为。
    /// </summary>
    internal sealed class ChatWindow : Window
    {
        readonly ChatClient client;
        readonly ScrollViewer scroll;
        readonly StackPanel messages;
        readonly TextBox input;
        readonly TextBlock statusText;
        readonly Button btnSend;
        /// <summary>一个发送项 = 一张卡片。用文件 id 做键，同名文件不再互相覆盖。</summary>
        sealed class SendItem
        {
            public int Id;
            public string Name;
            public string SourcePath;
            public Border Card;
            public ProgressBar Bar;
            public TextBlock Title;
            public Button Cancel;
            public bool Started;
            public bool Finished;
        }

        readonly Dictionary<int, SendItem> sendItems = new Dictionary<int, SendItem>();
        readonly HashSet<string> tempFiles = new HashSet<string>();
        bool accepted;
        volatile bool peerClosed;
        volatile bool windowClosed;
        Action cancelActiveConfirm;

        public ChatWindow(ChatClient client, string address)
        {
            this.client = client;
            Title = "聊天（可传文件） - " + address;
            Width = 780;
            Height = 580;
            MinWidth = 520;
            MinHeight = 400;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = NewLanVnc.Theme.Brush("bg");
            Foreground = NewLanVnc.Theme.Brush("text");
            NewLanVnc.Theme.ApplyWindowChrome(this);
            FontFamily = new FontFamily("Microsoft YaHei UI");
            FontSize = 13;
            AllowDrop = true;
            Drop += OnDrop;
            DragEnter += OnDragEnter;
            DragOver += OnDragOver;
            DragLeave += OnDragLeave;
            PreviewKeyDown += OnPreviewKeyDown;

            DockPanel root = new DockPanel();
            Content = root;

            Border tip = new Border();
            tip.Background = NewLanVnc.Theme.Brush("surface");
            tip.BorderBrush = NewLanVnc.Theme.Brush("border");
            tip.BorderThickness = new Thickness(0, 0, 0, 1);
            tip.Height = 30;
            DockPanel.SetDock(tip, Dock.Top);
            TextBlock tipText = new TextBlock();
            tipText.Text = "聊天记录不保存；可直接拖入文件/图片，Ctrl+V 粘贴图片，Ctrl+Enter 发送。";
            tipText.VerticalAlignment = VerticalAlignment.Center;
            tipText.Margin = new Thickness(10, 0, 10, 0);
            tipText.Foreground = NewLanVnc.Theme.Brush("muted");
            tip.Child = tipText;
            root.Children.Add(tip);

            messages = new StackPanel();
            messages.Background = NewLanVnc.Theme.Brush("bg");
            messages.Margin = new Thickness(0, 4, 0, 4);

            scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.Background = NewLanVnc.Theme.Brush("bg");
            scroll.Content = messages;

            Grid bottom = new Grid();
            bottom.Height = 98;
            bottom.Background = NewLanVnc.Theme.Brush("surface");
            bottom.ColumnDefinitions.Add(new ColumnDefinition());
            bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
            bottom.RowDefinitions.Add(new RowDefinition { Height = new GridLength(64) });
            bottom.RowDefinitions.Add(new RowDefinition { Height = new GridLength(34) });
            DockPanel.SetDock(bottom, Dock.Bottom);

            input = new TextBox();
            // 不参与拖放命中：文件拖到输入框上时事件冒泡到窗口，否则只认文本、显示禁止符号
            input.AllowDrop = false;
            input.AcceptsReturn = true;
            input.TextWrapping = TextWrapping.Wrap;
            input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            input.Background = NewLanVnc.Theme.Brush("surface2");
            input.Foreground = NewLanVnc.Theme.Brush("text");
            input.BorderBrush = NewLanVnc.Theme.Brush("borderStrong");
            input.CaretBrush = NewLanVnc.Theme.Brush("text");
            input.Margin = new Thickness(10, 8, 8, 4);
            input.Padding = new Thickness(4);
            Grid.SetRow(input, 0);
            Grid.SetColumn(input, 0);
            bottom.Children.Add(input);

            btnSend = new Button();
            btnSend.Content = "发送";
            btnSend.Background = NewLanVnc.Theme.Brush("accentBtn");
            btnSend.Foreground = NewLanVnc.Theme.Brush("onAccent");
            btnSend.BorderBrush = NewLanVnc.Theme.Brush("accentBtn");
            btnSend.Margin = new Thickness(0, 8, 10, 4);
            btnSend.Click += delegate { SendInput(); };
            Grid.SetRow(btnSend, 0);
            Grid.SetColumn(btnSend, 1);
            bottom.Children.Add(btnSend);

            StackPanel actions = new StackPanel();
            actions.Orientation = Orientation.Horizontal;
            actions.Margin = new Thickness(10, 0, 0, 0);
            Grid.SetRow(actions, 1);
            Grid.SetColumnSpan(actions, 2);
            bottom.Children.Add(actions);

            Button btnFile = MakeSmallButton("发送文件…");
            btnFile.Click += delegate { PickFiles(); };
            actions.Children.Add(btnFile);

            Button btnFolder = MakeSmallButton("打开接收文件夹");
            btnFolder.Click += delegate { OpenReceiveFolder(); };
            actions.Children.Add(btnFolder);

            Border statusBorder = new Border();
            statusBorder.Background = NewLanVnc.Theme.Brush("surface2");
            statusBorder.Height = 24;
            DockPanel.SetDock(statusBorder, Dock.Bottom);

            statusText = new TextBlock();
            statusText.Foreground = NewLanVnc.Theme.Brush("text2");
            statusText.VerticalAlignment = VerticalAlignment.Center;
            statusText.Margin = new Thickness(10, 0, 10, 0);
            statusText.Text = "正在等待对方进入聊天…";
            statusBorder.Child = statusText;

            // 停靠顺序：顶部提示 → 底部状态栏 → 输入区 → 消息区填充剩余空间。
            root.Children.Add(statusBorder);
            root.Children.Add(bottom);
            root.Children.Add(scroll);

            client.Accepted += ClientAccepted;
            client.TextReceived += ClientText;
            client.PeerClosed += ClientPeerClosed;
            client.Disconnected += ClientDisconnected;
            client.ReceiveBegin += ClientReceiveBegin;
            client.ReceiveProgress += ClientReceiveProgress;
            client.FileReceived += ClientFileReceived;
            client.ReceiveFailed += ClientReceiveFailed;
            client.SendProgress += ClientSendProgress;
            client.SendDone += ClientSendDone;
            client.SendFailed += ClientSendFailed;
            client.SendCancelled += ClientSendCancelled;
            client.SendRejected += ClientSendRejected;
            // UI-12 / VR-04: 聊天窗打开期间，非可执行大文件自动接收；可执行/脚本/快捷方式弹 30s 自动超时的非阻塞确认窗，
            // 绝不以无超时同步 MessageBox 卡死 ChatClient.ReaderLoop。
            Func<string, long, bool> prevConfirm = client.ConfirmReceive;
            client.ConfirmReceive = delegate(string name, long size)
            {
                if (!ChatFiles.NeedsConfirm(name, 0)) return true;
                if (windowClosed) return false;
                return ConfirmReceiveWithTimeout(name, size, 30);
            };

            NewLanVnc.Theme.Changed += ApplyThemeNow;
            Closed += delegate { NewLanVnc.Theme.Changed -= ApplyThemeNow; };
            Closed += delegate
            {
                windowClosed = true;
                Action cancel = cancelActiveConfirm;
                cancelActiveConfirm = null;
                if (cancel != null) { try { cancel(); } catch (Exception) { } }
                client.Accepted -= ClientAccepted;
                client.TextReceived -= ClientText;
                client.PeerClosed -= ClientPeerClosed;
                client.Disconnected -= ClientDisconnected;
                client.ReceiveBegin -= ClientReceiveBegin;
                client.ReceiveProgress -= ClientReceiveProgress;
                client.FileReceived -= ClientFileReceived;
                client.ReceiveFailed -= ClientReceiveFailed;
                client.SendProgress -= ClientSendProgress;
                client.SendDone -= ClientSendDone;
                client.SendFailed -= ClientSendFailed;
                client.SendCancelled -= ClientSendCancelled;
                client.SendRejected -= ClientSendRejected;
                client.ConfirmReceive = prevConfirm;
                CleanupAllTemp();
                if (!peerClosed) client.CloseChat();
            };

            Loaded += delegate { input.Focus(); };
        }

        bool ConfirmReceiveWithTimeout(string name, long size, int timeoutSec)
        {
            using (System.Threading.ManualResetEventSlim done = new System.Threading.ManualResetEventSlim(false))
            {
                bool allowed = false;
                Window dlg = null;
                try
                {
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        if (windowClosed) { done.Set(); return; }
                        dlg = NewLanVnc.UiKit.DialogShell("确认接收高危文件", 440, 200);
                        dlg.Height = double.NaN;
                        dlg.SizeToContent = SizeToContent.Height;
                        dlg.MinHeight = 160;
                        dlg.Owner = this;
                        StackPanel col = new StackPanel();
                        col.Margin = new Thickness(20);
                        col.Children.Add(NewLanVnc.UiKit.Text(
                            "对方正在发送可执行/脚本文件：\r\n" + name + "（" + ChatFiles.FormatSize(size) + "）\r\n\r\n" +
                            "接收后将标记来源安全属性且不会自动运行，" + timeoutSec + " 秒内未操作将自动拒收。确定接收吗？",
                            NewLanVnc.Theme.FsBody, "text2", false, true));
                        Button btnNo = NewLanVnc.UiKit.Button("拒收", NewLanVnc.BtnKind.Normal);
                        Button btnYes = NewLanVnc.UiKit.Button("接收", NewLanVnc.BtnKind.Danger);
                        btnNo.Width = 92;
                        btnYes.Width = 92;
                        btnNo.IsCancel = true;
                        btnNo.IsDefault = true;
                        btnNo.Click += delegate { allowed = false; dlg.Close(); };
                        btnYes.Click += delegate { allowed = true; dlg.Close(); };
                        StackPanel row = NewLanVnc.UiKit.ButtonRow(btnNo, btnYes);
                        row.Margin = new Thickness(0, 16, 0, 0);
                        col.Children.Add(row);
                        dlg.Content = col;
                        System.Windows.Threading.DispatcherTimer timer = new System.Windows.Threading.DispatcherTimer();
                        timer.Interval = TimeSpan.FromSeconds(timeoutSec);
                        timer.Tick += delegate
                        {
                            timer.Stop();
                            try { dlg.Close(); } catch (Exception) { }
                        };
                        dlg.Closed += delegate
                        {
                            timer.Stop();
                            cancelActiveConfirm = null;
                            done.Set();
                        };
                        cancelActiveConfirm = delegate
                        {
                            try { dlg.Close(); } catch (Exception) { }
                        };
                        timer.Start();
                        dlg.Show();
                    });
                    if (!done.Wait(TimeSpan.FromSeconds(timeoutSec + 2)))
                    {
                        try
                        {
                            Dispatcher.BeginInvoke((Action)delegate
                            {
                                if (dlg != null) { try { dlg.Close(); } catch (Exception) { } }
                            });
                        }
                        catch (Exception) { }
                        return false;
                    }
                    return allowed;
                }
                catch (Exception) { return false; }
            }
        }

        static Button MakeSmallButton(string text)
        {
            Button b = new Button();
            b.Content = text;
            b.Padding = new Thickness(10, 2, 10, 2);
            b.Margin = new Thickness(0, 2, 8, 2);
            b.Background = NewLanVnc.Theme.Brush("surface2");
            b.Foreground = NewLanVnc.Theme.Brush("text");
            b.BorderBrush = NewLanVnc.Theme.Brush("borderStrong");
            b.Focusable = false;
            return b;
        }

        void ClientAccepted()
        {
            accepted = true;
            Dispatcher.BeginInvoke((Action)delegate
            {
                statusText.Text = "已连接，可以开始聊天。";
            });
        }

        void ClientText(string text)
        {
            Dispatcher.BeginInvoke((Action)delegate { AppendBubble("对方", text, false); });
        }

        void ClientPeerClosed(string message)
        {
            Dispatcher.BeginInvoke((Action)delegate { PeerClosed(message); });
        }

        void ClientDisconnected(string message)
        {
            Dispatcher.BeginInvoke((Action)delegate
            {
                peerClosed = true;
                input.IsEnabled = false;
                btnSend.IsEnabled = false;
                if (!accepted)
                {
                    // 服务模式下登录/锁屏界面没有用户会话助手，聊天无法落到任何窗口。
                    AppendSystem("受控端当前没有可用的用户会话（可能是登录/锁屏界面）。");
                    AppendSystem("聊天和文件需要在受控端用户登录 Windows 后使用；看屏/键鼠/Ctrl+Alt+Del 不受影响。");
                    statusText.Text = "受控端没有登录用户，聊天暂不可用";
                }
                else
                {
                    AppendSystem("聊天连接已断开。");
                    statusText.Text = message;
                }
            });
        }

        void ClientReceiveBegin(string name, long size)
        {
            Dispatcher.BeginInvoke((Action)delegate
            {
                AppendSystem("正在接收：" + name + "（" + ChatFiles.FormatSize(size) + "）");
                if (ChatFiles.NeedsConfirm(name, size))
                    AppendSystem("安全提示：正在接收可执行/大文件 " + name + "，会自动保存，但不会自动运行。");
                statusText.Text = "正在接收 " + name;
            });
        }

        void ClientReceiveProgress(string name, int percent)
        {
            Dispatcher.BeginInvoke((Action)delegate
            {
                statusText.Text = "正在接收 " + name + " " + percent + "%";
            });
        }

        void ClientFileReceived(string name, string path)
        {
            Dispatcher.BeginInvoke((Action)delegate
            {
                AddFileCard(name, path, true);
                string savedDir = Path.GetDirectoryName(path);
                // 状态栏只有一行：只显示文件名，完整目录放到 ToolTip，避免长路径被裁切。
                statusText.Text = "已接收：" + name;
                statusText.ToolTip = string.IsNullOrEmpty(savedDir) ? null : savedDir;
            });
        }

        void ClientReceiveFailed(string message)
        {
            Dispatcher.BeginInvoke((Action)delegate { AppendSystem("接收失败：" + message); });
        }

        void ClientSendProgress(int id, string name, int percent)
        {
            Dispatcher.BeginInvoke((Action)delegate
            {
                SendItem item = EnsureSendCard(id, name, null);
                if (item.Finished) return;
                if (!item.Started) { item.Started = true; item.Title.Text = "正在发送：" + name; }
                item.Bar.Value = percent;
                statusText.Text = "正在发送 " + name + " " + percent + "%";
            });
        }

        void ClientSendDone(int id, string name, string path)
        {
            Dispatcher.BeginInvoke((Action)delegate
            {
                SendItem item = EnsureSendCard(id, name, path);
                item.Finished = true;
                item.Bar.Value = 100;
                // 只代表"数据已发出"：对端此时可能还在写盘/改名，最终确认帧 V5.2 才有
                item.Title.Text = "已发出，未确认对方保存：" + name;
                item.Cancel.IsEnabled = false;
                item.Cancel.Content = "已发出";
                statusText.Text = "已发出（未确认对方保存）：" + name;
                CleanupTempPath(item.SourcePath);
            });
        }

        /// <summary>删除粘贴图片生成的临时 PNG（按文件名匹配，发送结束/失败/关窗时调用）。</summary>
        void CleanupTemp(string name)
        {
            try
            {
                string[] all = new string[tempFiles.Count];
                tempFiles.CopyTo(all);
                foreach (string p in all)
                {
                    if (!string.Equals(Path.GetFileName(p), name, StringComparison.OrdinalIgnoreCase)) continue;
                    tempFiles.Remove(p);
                    try { File.Delete(p); } catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        void CleanupAllTemp()
        {
            foreach (string p in tempFiles)
            {
                try { File.Delete(p); } catch (Exception) { }
            }
            tempFiles.Clear();
        }

        void ClientSendFailed(int id, string name, string message)
        {
            Dispatcher.BeginInvoke((Action)delegate
            {
                SendItem item = EnsureSendCard(id, name, null);
                item.Finished = true;
                item.Title.Text = "发送失败：" + name;
                item.Bar.Foreground = NewLanVnc.Theme.Brush("red");
                item.Cancel.IsEnabled = false;
                item.Cancel.Content = "失败";
                AppendSystem(name + " 发送失败：" + message);
                statusText.Text = "发送失败：" + name;
                CleanupTempPath(item.SourcePath);
            });
        }

        void ClientSendCancelled(int id, string name)
        {
            Dispatcher.BeginInvoke((Action)delegate
            {
                SendItem item = EnsureSendCard(id, name, null);
                MarkCancelled(item);
            });
        }

        /// <summary>文件已发完、对端随后回报保存失败（改名/校验/磁盘）时的收尾。</summary>
        void ClientSendRejected(int id, string name, string message)
        {
            Dispatcher.BeginInvoke((Action)delegate
            {
                SendItem item;
                if (sendItems.TryGetValue(id, out item))
                {
                    item.Finished = true;
                    item.Title.Text = "对方保存失败：" + name;
                    item.Bar.Foreground = NewLanVnc.Theme.Brush("red");
                    item.Cancel.IsEnabled = false;
                    item.Cancel.Content = "失败";
                }
                AppendSystem(name + " 对方保存失败：" + message);
                statusText.Text = "对方保存失败：" + name;
            });
        }

        /// <summary>取消/移除后的统一收尾：卡片置灰、按钮停用、清临时文件。</summary>
        void MarkCancelled(SendItem item)
        {
            if (item == null || item.Finished) return;
            item.Finished = true;
            item.Title.Text = "已取消：" + item.Name;
            item.Bar.Foreground = NewLanVnc.Theme.Brush("muted");
            item.Cancel.IsEnabled = false;
            item.Cancel.Content = "已取消";
            AppendSystem("已取消发送：" + item.Name);
            CleanupTempPath(item.SourcePath);
        }

        /// <summary>按完整路径清理临时 PNG：按文件名匹配在同名文件时会误删别人的临时文件。</summary>
        void CleanupTempPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (!tempFiles.Remove(path)) return;
            try { File.Delete(path); } catch (Exception) { }
        }

        void ApplyThemeNow()
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    Background = NewLanVnc.Theme.Brush("bg");
                    Foreground = NewLanVnc.Theme.Brush("text");
                    NewLanVnc.Theme.ApplyWindowChrome(this);
                    NewLanVnc.UiKit.Rethemize(this);
                }));
            }
            catch (Exception) { }
        }

        SendItem EnsureSendCard(int id, string name, string path)
        {
            SendItem item;
            if (sendItems.TryGetValue(id, out item)) return item;

            Border b = new Border();
            b.Background = NewLanVnc.Theme.Brush("surface");
            b.BorderBrush = NewLanVnc.Theme.Brush("border");
            b.BorderThickness = new Thickness(1);
            b.CornerRadius = new CornerRadius(6);
            b.Padding = new Thickness(10, 6, 10, 6);
            b.Margin = new Thickness(8, 3, 8, 3);
            b.HorizontalAlignment = HorizontalAlignment.Right;
            b.MaxWidth = 560;

            Grid grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel sp = new StackPanel();
            TextBlock title = new TextBlock();
            title.Text = "等待发送：" + name;
            title.Foreground = NewLanVnc.Theme.Brush("text");
            title.TextWrapping = TextWrapping.Wrap;
            sp.Children.Add(title);

            ProgressBar bar = new ProgressBar();
            bar.Height = 6;
            bar.Maximum = 100;
            bar.Margin = new Thickness(0, 6, 0, 0);
            sp.Children.Add(bar);
            grid.Children.Add(sp);

            Button cancel = new Button();
            cancel.Content = "取消";
            cancel.Padding = new Thickness(8, 2, 8, 2);
            cancel.Margin = new Thickness(10, 0, 0, 0);
            cancel.Background = NewLanVnc.Theme.Brush("surface2");
            cancel.Foreground = NewLanVnc.Theme.Brush("text");
            cancel.BorderBrush = NewLanVnc.Theme.Brush("borderStrong");
            cancel.VerticalAlignment = VerticalAlignment.Center;
            cancel.Focusable = false;
            Grid.SetColumn(cancel, 1);
            grid.Children.Add(cancel);

            b.Child = grid;
            messages.Children.Add(b);

            item = new SendItem
            {
                Id = id,
                Name = name,
                SourcePath = path,
                Card = b,
                Bar = bar,
                Title = title,
                Cancel = cancel
            };
            sendItems[id] = item;
            cancel.Click += delegate { CancelSendItem(item); };
            scroll.ScrollToEnd();
            return item;
        }

        void CancelSendItem(SendItem item)
        {
            if (item == null || item.Finished) return;
            item.Cancel.IsEnabled = false;
            item.Cancel.Content = "取消中…";
            int result;
            try { result = client.CancelSend(item.Id); }
            catch (Exception) { result = 0; }
            if (result == 1) MarkCancelled(item);          // 还在队列里，已移除，不会有事件
            else if (result == 0)                          // 已经发完或找不到
            {
                item.Cancel.IsEnabled = true;
                item.Cancel.Content = "取消";
            }
            // result == 2：正在发送，等 SendCancelled 事件收尾
        }

        void AddFileCard(string name, string path, bool incoming)
        {
            Border b = new Border();
            b.Background = NewLanVnc.Theme.Brush("surface");
            b.BorderBrush = NewLanVnc.Theme.Brush("border");
            b.BorderThickness = new Thickness(1);
            b.CornerRadius = new CornerRadius(6);
            b.Padding = new Thickness(10, 6, 10, 6);
            b.Margin = new Thickness(8, 3, 8, 3);
            b.HorizontalAlignment = HorizontalAlignment.Left;
            b.MaxWidth = 560;

            StackPanel sp = new StackPanel();
            long size = 0;
            try { size = new FileInfo(path).Length; } catch (Exception) { }
            TextBlock title = new TextBlock();
            title.Text = (incoming ? "收到文件：" : "发送文件：") + name + "（" + ChatFiles.FormatSize(size) + "）";
            title.Foreground = NewLanVnc.Theme.Brush("text");
            title.TextWrapping = TextWrapping.Wrap;
            sp.Children.Add(title);

            if (ChatFiles.IsImage(path))
            {
                try
                {
                    BitmapImage bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.DecodePixelWidth = 260;
                    bi.UriSource = new Uri(path);
                    bi.EndInit();
                    bi.Freeze();
                    Image img = new Image();
                    img.Source = bi;
                    img.MaxWidth = 300;
                    img.MaxHeight = 200;
                    img.Stretch = Stretch.Uniform;
                    img.HorizontalAlignment = HorizontalAlignment.Left;
                    img.Margin = new Thickness(0, 6, 0, 4);
                    sp.Children.Add(img);
                }
                catch (Exception) { }
            }

            StackPanel actions = new StackPanel();
            actions.Orientation = Orientation.Horizontal;
            actions.Margin = new Thickness(0, 6, 0, 0);

            Button btnOpen = MakeSmallButton("打开");
            string openPath = path;
            btnOpen.Click += delegate
            {
                // UI-12: 可执行/脚本/快捷方式必须经显式二次确认（默认选否）才允许打开执行。
                if (ChatFiles.NeedsConfirm(Path.GetFileName(openPath), 0) &&
                    MessageBox.Show(this,
                        "「" + Path.GetFileName(openPath) + "」属于可执行或脚本文件，直接打开会执行其中代码。\r\n确定要打开吗？",
                        "安全确认", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                        MessageBoxResult.No) != MessageBoxResult.Yes)
                    return;
                ShellLauncher.OpenFile(openPath);
            };
            actions.Children.Add(btnOpen);

            Button btnFolder = MakeSmallButton("打开文件夹");
            btnFolder.Click += delegate
            {
                ShellLauncher.SelectInExplorer(openPath);
            };
            actions.Children.Add(btnFolder);

            if (incoming)
            {
                Button btnSave = MakeSmallButton("另存为…");
                btnSave.Click += delegate
                {
                    Microsoft.Win32.SaveFileDialog dlg = new Microsoft.Win32.SaveFileDialog();
                    dlg.FileName = name;
                    dlg.Filter = "所有文件|*.*";
                    if (dlg.ShowDialog(this) == true)
                    {
                        try { File.Copy(openPath, dlg.FileName, true); }
                        catch (Exception e) { MessageBox.Show(this, "另存为失败：" + e.Message, "聊天"); }
                    }
                };
                actions.Children.Add(btnSave);
            }

            sp.Children.Add(actions);
            b.Child = sp;
            messages.Children.Add(b);
            scroll.ScrollToEnd();
        }

        void AppendBubble(string who, string text, bool own)
        {
            Border b = new Border();
            b.Background = NewLanVnc.Theme.Brush(own ? "ownBubble" : "surface");
            b.BorderBrush = NewLanVnc.Theme.Brush("border");
            b.BorderThickness = new Thickness(1);
            b.CornerRadius = new CornerRadius(6);
            b.Padding = new Thickness(10, 6, 10, 6);
            b.Margin = new Thickness(8, 3, 8, 3);
            b.HorizontalAlignment = own ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            b.MaxWidth = 560;

            StackPanel sp = new StackPanel();
            TextBlock head = new TextBlock();
            head.Text = who + "  " + DateTime.Now.ToString("HH:mm");
            head.FontSize = 11;
            head.Foreground = NewLanVnc.Theme.Brush("muted");
            sp.Children.Add(head);

            TextBlock body = new TextBlock();
            body.Text = text;
            body.Foreground = NewLanVnc.Theme.Brush("text");
            body.TextWrapping = TextWrapping.Wrap;
            body.Margin = new Thickness(0, 3, 0, 0);
            sp.Children.Add(body);

            b.Child = sp;
            messages.Children.Add(b);
            scroll.ScrollToEnd();
        }

        void AppendSystem(string text)
        {
            TextBlock t = new TextBlock();
            t.Text = "· " + text;
            t.Foreground = NewLanVnc.Theme.Brush("muted");
            t.Margin = new Thickness(12, 4, 12, 4);
            t.TextWrapping = TextWrapping.Wrap;
            messages.Children.Add(t);
            scroll.ScrollToEnd();
        }

        void SendInput()
        {
            if (peerClosed) return;
            string text = input.Text;
            if (text == null || text.Trim().Length == 0) return;
            if (Encoding.UTF8.GetByteCount(text) > 32 * 1024)
            {
                AppendSystem("消息过长（上限 32KB），未发送");
                return;
            }
            if (!client.SendText(text))
            {
                // 通道已断但界面还没收到事件：不能清空草稿、更不能生成"我"的气泡（F4）。
                statusText.Text = "发送失败：聊天连接已断开，草稿已保留";
                AppendSystem("消息未发出：聊天连接已断开（草稿保留，可稍后重试）。");
                return;
            }
            AppendBubble("我", text, true);
            input.Clear();
            input.Focus();
        }

        void SendPaths(string[] files)
        {
            if (files == null || files.Length == 0) return;
            if (peerClosed) return;
            List<string> valid = new List<string>();
            List<string> dirs = new List<string>();
            int skipped = 0;
            foreach (string f in files)
            {
                if (string.IsNullOrEmpty(f)) continue;
                if (Directory.Exists(f)) { dirs.Add(f); continue; }
                if (File.Exists(f)) valid.Add(f);
                else skipped++;
            }
            if (skipped > 0) statusText.Text = "已跳过 " + skipped + " 个无效路径";
            // 文件夹自动打 zip：协议只认单文件，这样"拖文件夹"也能发
            if (dirs.Count > 0) { PackAndSend(dirs, valid); return; }
            SendFilesNow(valid);
        }

        void SendFilesNow(List<string> files)
        {
            if (files == null || files.Count == 0) return;
            int[] ids = client.SendFiles(files.ToArray());
            for (int i = 0; i < ids.Length && i < files.Count; i++)
            {
                string name = Path.GetFileName(files[i]);
                EnsureSendCard(ids[i], name, files[i]);
                AppendSystem("已加入发送队列：" + name);
            }
        }

        /// <summary>
        /// 把拖入的文件夹打成临时 zip 再发。zip 的扩展名是 .zip，会绕过 NeedsConfirm，
        /// 所以打包前先扫目录里的可执行文件，命中就明确确认一次。
        /// </summary>
        void PackAndSend(List<string> dirs, List<string> files)
        {
            bool hasExe = false;
            long total = 0;
            foreach (string d in dirs) total += DirSize(d, ref hasExe);

            if (total > 4L * 1024 * 1024 * 1024)
            {
                statusText.Text = "文件夹超过 4GB，请先手动压缩后再发送";
                return;
            }
            if (hasExe && MessageBox.Show(this,
                "文件夹里包含可执行文件（exe/脚本/dll），打成 zip 后对方无法直接看出内容。\r\n仍要打包发送吗？",
                "确认发送文件夹", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            statusText.Text = "正在打包 " + dirs.Count + " 个文件夹…";
            int count = dirs.Count;
            Task.Run(delegate
            {
                List<string> zips = new List<string>();
                string firstError = null;
                foreach (string d in dirs)
                {
                    if (windowClosed || peerClosed) break;
                    string zip = null;
                    try
                    {
                        string name = Path.GetFileName(d.TrimEnd('\\', '/'));
                        if (string.IsNullOrEmpty(name)) name = "folder";
                        zip = Path.Combine(Path.GetTempPath(),
                            "nlv5_pack_" + name + "_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".zip");
                        CreateZipSkippingLinks(d, zip);
                        zips.Add(zip);
                    }
                    catch (Exception e)
                    {
                        // 单个目录失败（文件被占用/权限/超长路径）不拖累其它目录和已选文件
                        try { if (!string.IsNullOrEmpty(zip) && File.Exists(zip)) File.Delete(zip); } catch (Exception) { }
                        if (firstError == null) firstError = Path.GetFileName(d) + "：" + e.Message;
                    }
                }
                if (windowClosed || peerClosed)
                {
                    DeleteTempZips(zips);
                    return;
                }
                try
                {
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        // UI-12: 窗口已关或对端已断时立即清理所有已打包临时 zip，杜绝 %TEMP%\nlv5_pack_*.zip 泄漏。
                        if (windowClosed || peerClosed)
                        {
                            DeleteTempZips(zips);
                            return;
                        }
                        foreach (string z in zips) tempFiles.Add(z);
                        List<string> all = new List<string>(files);
                        all.AddRange(zips);
                        if (all.Count > 0) SendFilesNow(all);
                        if (firstError != null)
                            statusText.Text = "已跳过 " + (dirs.Count - zips.Count) + " 个文件夹（" + firstError + "）";
                        else
                            statusText.Text = "已打包 " + zips.Count + " 个 zip 并加入发送队列";
                    });
                }
                catch (Exception)
                {
                    DeleteTempZips(zips);
                }
            });
        }

        static void DeleteTempZips(List<string> zips)
        {
            if (zips == null) return;
            foreach (string z in zips)
            {
                try { if (!string.IsNullOrEmpty(z) && File.Exists(z)) File.Delete(z); }
                catch (Exception) { }
            }
        }

        sealed class DirWalkNode
        {
            public string Dir;
            public string Prefix;
            public int Depth;
        }

        /// <summary>
        /// 迭代打包，显式跳过根与子节点 junction/符号链接并限制深度/文件数：
        /// ZipFile.CreateFromDirectory 会跟进去，既可能循环，也可能让 zip 内容与用户看到的目录不一致。
        /// </summary>
        static void CreateZipSkippingLinks(string dir, string zip)
        {
            string root = Path.GetFullPath(dir).TrimEnd('\\', '/');
            DirectoryInfo rootDi = new DirectoryInfo(root);
            if ((rootDi.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("不允许打包符号链接或目录联接");
            using (FileStream fs = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (System.IO.Compression.ZipArchive za = new System.IO.Compression.ZipArchive(
                fs, System.IO.Compression.ZipArchiveMode.Create))
            {
                AddDirToZip(za, root, Path.GetFileName(root));
            }
        }

        static void AddDirToZip(System.IO.Compression.ZipArchive za, string dir, string prefix)
        {
            const int MaxDepth = 32;
            const int MaxFiles = 5000;
            Queue<DirWalkNode> q = new Queue<DirWalkNode>();
            q.Enqueue(new DirWalkNode { Dir = dir, Prefix = prefix, Depth = 0 });
            int count = 0;
            while (q.Count > 0 && count < MaxFiles)
            {
                DirWalkNode cur = q.Dequeue();
                foreach (string f in Directory.EnumerateFiles(cur.Dir))
                {
                    if (count >= MaxFiles) break;
                    FileInfo fi = new FileInfo(f);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    System.IO.Compression.ZipArchiveEntry e =
                        za.CreateEntry(cur.Prefix + "/" + fi.Name,
                            System.IO.Compression.CompressionLevel.Optimal);
                    using (Stream es = e.Open())
                    using (FileStream src = File.OpenRead(f))
                        src.CopyTo(es);
                    count++;
                }
                if (cur.Depth >= MaxDepth) continue;
                foreach (string d in Directory.EnumerateDirectories(cur.Dir))
                {
                    DirectoryInfo di = new DirectoryInfo(d);
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    q.Enqueue(new DirWalkNode { Dir = d, Prefix = cur.Prefix + "/" + di.Name, Depth = cur.Depth + 1 });
                }
            }
        }

        static long DirSize(string dir, ref bool hasExe)
        {
            const int MaxDepth = 32;
            const int MaxFiles = 5000;
            long total = 0;
            int count = 0;
            try
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return 0;
                Queue<DirWalkNode> q = new Queue<DirWalkNode>();
                q.Enqueue(new DirWalkNode { Dir = dir, Depth = 0 });
                while (q.Count > 0 && count < MaxFiles)
                {
                    DirWalkNode cur = q.Dequeue();
                    try
                    {
                        foreach (string f in Directory.EnumerateFiles(cur.Dir))
                        {
                            if (count >= MaxFiles) break;
                            try
                            {
                                FileInfo fi = new FileInfo(f);
                                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                                count++;
                                if (ChatFiles.NeedsConfirm(fi.Name, 0)) hasExe = true;
                                total += fi.Length;
                                if (total > 4L * 1024 * 1024 * 1024) return total;
                            }
                            catch (Exception) { }
                        }
                        if (cur.Depth >= MaxDepth) continue;
                        foreach (string d in Directory.EnumerateDirectories(cur.Dir))
                        {
                            try
                            {
                                DirectoryInfo di = new DirectoryInfo(d);
                                if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                                q.Enqueue(new DirWalkNode { Dir = d, Depth = cur.Depth + 1 });
                            }
                            catch (Exception) { }
                        }
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
            return total;
        }

        void PickFiles()
        {
            Microsoft.Win32.OpenFileDialog dlg = new Microsoft.Win32.OpenFileDialog();
            dlg.Multiselect = true;
            dlg.Title = "选择要发送的文件";
            if (dlg.ShowDialog(this) == true) SendPaths(dlg.FileNames);
        }

        void OpenReceiveFolder()
        {
            try
            {
                string dir = client.ReceiveDir;
                Directory.CreateDirectory(dir);
                ShellLauncher.OpenFolder(dir);
            }
            catch (Exception) { }
        }

        void OnDragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                Background = NewLanVnc.Theme.Brush("accentSoft");
            }
            else
            {
                e.Effects = DragDropEffects.None;
            }
            e.Handled = true;
        }

        void OnDragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        void OnDragLeave(object sender, DragEventArgs e)
        {
            Background = NewLanVnc.Theme.Brush("bg");
        }

        void OnDrop(object sender, DragEventArgs e)
        {
            Background = NewLanVnc.Theme.Brush("bg");
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            SendPaths(files);
            e.Handled = true;
        }

        void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                SendInput();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
            {
                try
                {
                    if (Clipboard.ContainsImage())
                    {
                        BitmapSource img = Clipboard.GetImage();
                        if (img != null)
                        {
                            string path = Path.Combine(Path.GetTempPath(),
                                "nlv5_paste_" + DateTime.Now.ToString("yyyyMMdd_HHmmssfff") + ".png");
                            PngBitmapEncoder enc = new PngBitmapEncoder();
                            enc.Frames.Add(BitmapFrame.Create(img));
                            using (FileStream fs = File.Create(path)) enc.Save(fs);
                            tempFiles.Add(path);   // 发送完成/失败/关窗时删除
                            SendPaths(new string[] { path });
                            e.Handled = true;
                        }
                        return;
                    }
                    if (Clipboard.ContainsFileDropList())
                    {
                        System.Collections.Specialized.StringCollection list = Clipboard.GetFileDropList();
                        string[] files = new string[list.Count];
                        list.CopyTo(files, 0);
                        SendPaths(files);
                        e.Handled = true;
                    }
                }
                catch (Exception) { }
            }
        }

        void PeerClosed(string message)
        {
            if (peerClosed) return;
            peerClosed = true;
            input.IsEnabled = false;
            btnSend.IsEnabled = false;
            if (!accepted)
            {
                AppendSystem("受控端当前没有可用的用户会话（可能是登录/锁屏界面）。");
                AppendSystem("聊天和文件需要在受控端用户登录 Windows 后使用；看屏/键鼠/Ctrl+Alt+Del 不受影响。");
                statusText.Text = "受控端没有登录用户，聊天暂不可用";
                return;
            }
            AppendSystem(message);
            statusText.Text = "对方已关闭聊天，可关闭本窗口后重新点击「聊天」打开。";
        }
    }
}
