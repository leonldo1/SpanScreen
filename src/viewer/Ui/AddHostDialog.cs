using System;
using System.Net;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NewLanVncViewer
{
    /// <summary>
    /// 「添加主机」：只保存 IP:端口 / 密码 / 名称，不连接。
    /// 「测试连通性」只做 TCP + TLS 握手，不提交密码、不建立会话。
    /// </summary>
    internal sealed class AddHostDialog : Window
    {
        TextBox addressBox;
        PasswordBox passwordBox;
        TextBox nameBox;
        TextBlock probeResult;
        Button probeButton;
        Button saveButton;

        /// <summary>点「保存」后的条目；取消为 null。</summary>
        public HostEntry Result { get; private set; }

        public AddHostDialog()
        {
            Title = "添加主机";
            Width = 420;
            Height = double.NaN;
            SizeToContent = SizeToContent.Height;
            MinHeight = 300;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            FontFamily = new FontFamily("Microsoft YaHei UI");
            FontSize = 13;
            Background = NewLanVnc.Theme.Brush("bg");
            Foreground = NewLanVnc.Theme.Brush("text");
            NewLanVnc.Theme.ApplyWindowChrome(this);

            Grid root = new Grid();
            root.Margin = new Thickness(18);
            Content = root;
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            AddRow(root, 0, "地址", out addressBox);
            addressBox.Text = "192.168.1.10:16000";
            AddPasswordRow(root, 1, "密码", out passwordBox);
            AddRow(root, 2, "名称", out nameBox);
            nameBox.ToolTip = "留空则卡片显示 IP";

            StackPanel probePanel = new StackPanel();
            probePanel.Orientation = Orientation.Horizontal;
            probePanel.Margin = new Thickness(0, 14, 0, 0);
            Grid.SetRow(probePanel, 3);
            Grid.SetColumnSpan(probePanel, 2);
            probeButton = NewLanVnc.UiKit.Button("测试连通性", NewLanVnc.BtnKind.Normal, NewLanVnc.BtnSize.Sm);
            probeButton.Click += delegate { RunProbe(); };
            probePanel.Children.Add(probeButton);
            probeResult = new TextBlock();
            probeResult.Margin = new Thickness(12, 0, 0, 0);
            probeResult.VerticalAlignment = VerticalAlignment.Center;
            probeResult.FontSize = NewLanVnc.Theme.FsHint;
            probeResult.TextWrapping = TextWrapping.Wrap;
            probeResult.Foreground = NewLanVnc.Theme.Brush("muted");
            probePanel.Children.Add(probeResult);
            root.Children.Add(probePanel);

            StackPanel buttons = new StackPanel();
            buttons.Orientation = Orientation.Horizontal;
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
            buttons.Margin = new Thickness(0, 14, 0, 0);
            Grid.SetRow(buttons, 4);
            Grid.SetColumnSpan(buttons, 2);
            Button cancel = NewLanVnc.UiKit.Button("取消", NewLanVnc.BtnKind.Normal);
            cancel.Width = 92;
            cancel.IsCancel = true;
            cancel.Click += delegate { Close(); };
            buttons.Children.Add(cancel);
            saveButton = NewLanVnc.UiKit.Button("保存", NewLanVnc.BtnKind.Primary);
            saveButton.Width = 92;
            saveButton.Margin = new Thickness(8, 0, 0, 0);
            saveButton.IsDefault = true;
            saveButton.Click += delegate { TrySave(); };
            buttons.Children.Add(saveButton);
            root.Children.Add(buttons);

            Loaded += delegate { addressBox.Focus(); addressBox.SelectAll(); };
        }

        static void AddRow(Grid root, int row, string label, out TextBox box)
        {
            TextBlock l = NewLanVnc.UiKit.Text(label, NewLanVnc.Theme.FsHint, "muted");
            l.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(l, row);
            Grid.SetColumn(l, 0);
            root.Children.Add(l);

            box = NewLanVnc.UiKit.Input();
            box.Margin = new Thickness(0, 6, 0, 0);
            Grid.SetRow(box, row);
            Grid.SetColumn(box, 1);
            root.Children.Add(box);
        }

        static void AddPasswordRow(Grid root, int row, string label, out PasswordBox box)
        {
            TextBlock l = NewLanVnc.UiKit.Text(label, NewLanVnc.Theme.FsHint, "muted");
            l.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(l, row);
            Grid.SetColumn(l, 0);
            root.Children.Add(l);

            box = NewLanVnc.UiKit.Password();
            box.Margin = new Thickness(0, 6, 0, 0);
            Grid.SetRow(box, row);
            Grid.SetColumn(box, 1);
            root.Children.Add(box);
        }

        bool ParseAddress(out string host, out int port)
        {
            host = null;
            port = 16000;
            string a = (addressBox.Text ?? "").Trim();
            if (a.Length == 0) return false;
            if (a.IndexOf('|') >= 0 || a.IndexOf('\r') >= 0 || a.IndexOf('\n') >= 0 || a.IndexOf(' ') >= 0)
                return false;
            // UI-07: 支持 [IPv6]:port、[IPv6]、裸 IPv6 与 host[:port]。
            if (a.StartsWith("[", StringComparison.Ordinal))
            {
                int close = a.IndexOf(']');
                if (close <= 1) return false;
                host = a.Substring(1, close - 1);
                if (close + 1 < a.Length)
                {
                    if (a[close + 1] != ':') return false;
                    if (!int.TryParse(a.Substring(close + 2), out port)) return false;
                }
                IPAddress ip6;
                if (host.IndexOf(':') >= 0 && (!IPAddress.TryParse(host, out ip6) ||
                    ip6.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6))
                    return false;
                return host.Length > 0 && port > 0 && port <= 65535;
            }
            int firstColon = a.IndexOf(':');
            int lastColon = a.LastIndexOf(':');
            if (firstColon >= 0 && firstColon != lastColon)
            {
                IPAddress ip6;
                if (!IPAddress.TryParse(a, out ip6) ||
                    ip6.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                    return false;
                host = a;
                return true;
            }
            if (lastColon > 0)
            {
                if (!int.TryParse(a.Substring(lastColon + 1), out port)) return false;
                host = a.Substring(0, lastColon);
            }
            else if (lastColon == 0) return false;
            else host = a;
            if (port <= 0 || port > 65535) return false;
            return host.Length > 0;
        }

        static string FormatHostPort(string host, int port)
        {
            if (host != null && host.IndexOf(':') >= 0 && !host.StartsWith("[", StringComparison.Ordinal))
                return "[" + host + "]:" + port;
            return host + ":" + port;
        }

        static string SanitizeField(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("|", "").Replace("\r", "").Replace("\n", "").Trim();
        }

        void RunProbe()
        {
            string host;
            int port;
            if (!ParseAddress(out host, out port))
            {
                probeResult.Text = "地址格式不对，例如 10.1.2.3:16000";
                probeResult.Foreground = NewLanVnc.Theme.Brush("redInk");
                return;
            }
            probeButton.IsEnabled = false;
            probeResult.Foreground = NewLanVnc.Theme.Brush("muted");
            probeResult.Text = "正在测试…";
            Task.Run((Action)delegate
            {
                string text;
                Brush color;
                Probe(host, port, out text, out color);
                Dispatcher.BeginInvoke((Action)delegate
                {
                    probeButton.IsEnabled = true;
                    probeResult.Text = text;
                    probeResult.Foreground = color;
                });
            });
        }

        /// <summary>
        /// 只握手不登录：TCP 失败=未在线；TCP 通但 TLS 失败=在线未开协助；TLS 通=连接正确。
        /// 不提交密码，被控端不会记录一次登录。
        /// </summary>
        static void Probe(string host, int port, out string text, out Brush color)
        {
            TlsConnection c = null;
            try
            {
                c = TlsConnection.Connect(host, port);
                text = "连接正确";
                color = NewLanVnc.Theme.Brush("greenInk");
            }
            catch (System.Net.Sockets.SocketException)
            {
                text = "对方电脑未在线";
                color = NewLanVnc.Theme.Brush("redInk");
            }
            catch (Exception e)
            {
                string m = e.Message ?? "";
                if (m.IndexOf("积极拒绝", StringComparison.Ordinal) >= 0 ||
                    m.IndexOf("refused", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    m.IndexOf("超时", StringComparison.Ordinal) >= 0 ||
                    m.IndexOf("无法连接", StringComparison.Ordinal) >= 0 ||
                    m.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    text = "对方电脑未在线";
                }
                else
                {
                    text = "对方电脑在线，但未开启远程协助";
                }
                color = NewLanVnc.Theme.Brush("redInk");
            }
            finally
            {
                if (c != null) { try { c.Dispose(); } catch (Exception) { } }
            }
        }

        void TrySave()
        {
            string host;
            int port;
            if (!ParseAddress(out host, out port))
            {
                probeResult.Text = "地址格式不对，例如 10.1.2.3:16000";
                probeResult.Foreground = NewLanVnc.Theme.Brush("redInk");
                addressBox.Focus();
                return;
            }
            HostEntry e = new HostEntry();
            e.Address = FormatHostPort(host, port);
            e.Password = passwordBox.Password ?? "";
            e.Name = SanitizeField(nameBox.Text);
            Result = e;
            DialogResult = true;
        }
    }
}
