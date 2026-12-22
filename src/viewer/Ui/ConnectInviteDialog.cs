using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NewLanVncViewer
{
    /// <summary>
    /// 解析受控端“一键复制”附带的连接信息：
    /// spanscreen://connect?addr=IP%3A端口&amp;pw=...&amp;exp=...
    /// 同时兼容旧版的 newlanvnc:// 链接。
    /// </summary>
    internal static class InviteParser
    {
        public const string Prefix = "spanscreen://connect?";
        const string LegacyPrefix = "newlanvnc://connect?";

        public static bool TryParse(string text, out string address, out string password, out string expiry)
        {
            string fp;
            bool ok = TryParse(text, out address, out password, out expiry, out fp);
            if (ok && !string.IsNullOrEmpty(fp))
            {
                string host;
                int port;
                if (SplitHostPort(address, out host, out port))
                    CertPinStore.RememberExpectedFingerprint(host, port, fp);
            }
            return ok;
        }

        public static bool TryParse(string text, out string address, out string password, out string expiry, out string fingerprint)
        {
            address = null;
            password = null;
            expiry = null;
            fingerprint = null;
            if (string.IsNullOrEmpty(text)) return false;

            int idx = text.IndexOf(Prefix, StringComparison.OrdinalIgnoreCase);
            string usedPrefix = Prefix;
            if (idx < 0)
            {
                idx = text.IndexOf(LegacyPrefix, StringComparison.OrdinalIgnoreCase);
                usedPrefix = LegacyPrefix;
            }
            if (idx >= 0)
            {
                if (TryParseUri(text, idx, usedPrefix, out address, out password, out expiry, out fingerprint))
                {
                    // N03-2: 若邀请 URI 未带 fp= 参数（如旧版链接或被部分编辑），仍尝试从同文本人读行补读证书指纹，
                    // 确保首次连接离线核验不失效。
                    if (string.IsNullOrEmpty(fingerprint))
                        fingerprint = TryExtractHumanFingerprint(text);
                    return true;
                }
                // UI-08: URI 被聊天软件截断或解析失败时，回退尝试解析同文本中的人读四行格式。
                address = null;
                password = null;
                expiry = null;
                fingerprint = null;
            }
            // 兼容"人读格式"（受控端一键复制的四行、或用户手抄）：
            //   地址：10.1.2.3:16000
            //   密码：12345678
            //   有效期：剩余 6 天 23 小时
            //   证书指纹：XXXX XXXX ...
            return TryParseHuman(text, out address, out password, out expiry, out fingerprint);
        }

        static string TryExtractHumanFingerprint(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            string fpRaw = null;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim().Trim('\r');
                if (line.Length == 0) continue;
                foreach (string label in new string[] { "证书指纹", "指纹" })
                    TryTake(line, label, ref fpRaw);
                if (fpRaw != null) break;
            }
            return CleanFingerprint(fpRaw);
        }

        static string CleanFingerprint(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            System.Text.StringBuilder sb = new System.Text.StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if ((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))
                    sb.Append(char.ToUpperInvariant(c));
                else if (c == ' ' || c == ':' || c == '-')
                    continue;
                else
                    break;
            }
            return sb.Length >= 16 ? sb.ToString() : null;
        }

        static bool TryParseUri(string text, int idx, string usedPrefix,
            out string address, out string password, out string expiry, out string fingerprint)
        {
            address = null;
            password = null;
            expiry = null;
            fingerprint = null;
            int end = idx + usedPrefix.Length;
            while (end < text.Length)
            {
                char c = text[end];
                if (c == '\r' || c == '\n' || c == '\0') break;
                end++;
            }
            string query = text.Substring(idx + usedPrefix.Length, end - idx - usedPrefix.Length);
            if (query.Length == 0) return false;
            try
            {
                foreach (string part in query.Split('&'))
                {
                    int eq = part.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = part.Substring(0, eq);
                    string val = Uri.UnescapeDataString(part.Substring(eq + 1));
                    if (string.Equals(key, "addr", StringComparison.OrdinalIgnoreCase)) address = val;
                    else if (string.Equals(key, "pw", StringComparison.OrdinalIgnoreCase)) password = val;
                    else if (string.Equals(key, "exp", StringComparison.OrdinalIgnoreCase)) expiry = val;
                    else if (string.Equals(key, "fp", StringComparison.OrdinalIgnoreCase)) fingerprint = CleanFingerprint(val);
                }
            }
            catch (Exception) { return false; }
            if (!LooksLikeAddress(address)) return false;
            if (!LooksLikePassword(password)) password = null;
            // 没有合法密码就不当作连接信息：避免"聊天里提到地址："被误弹。
            return password != null;
        }

        /// <summary>解析「地址：/密码：/有效期：/证书指纹：」这种中文标签格式（也接受半角冒号和等号）。</summary>
        static bool TryParseHuman(string text, out string address, out string password, out string expiry, out string fingerprint)
        {
            address = null;
            password = null;
            expiry = null;
            fingerprint = null;
            string fpRaw = null;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim().Trim('\r');
                if (line.Length == 0) continue;
                foreach (string label in new string[] { "地址", "连接地址" })
                    TryTake(line, label, ref address);
                foreach (string label in new string[] { "密码", "连接密码" })
                    TryTake(line, label, ref password);
                foreach (string label in new string[] { "有效期" })
                    TryTake(line, label, ref expiry);
                foreach (string label in new string[] { "证书指纹", "指纹" })
                    TryTake(line, label, ref fpRaw);
            }
            fingerprint = CleanFingerprint(fpRaw);
            if (!LooksLikeAddress(address)) { address = null; return false; }
            if (!LooksLikePassword(password)) password = null;
            return password != null;
        }

        /// <summary>
        /// 地址必须像 host[:port]、[IPv6][:port] 或合法裸 IPv6，端口 1–65535（UI-07）。
        /// 否则聊天里一句"地址：..."就会被误判成连接信息（实测踩过）。
        /// </summary>
        internal static bool LooksLikeAddress(string address)
        {
            if (string.IsNullOrEmpty(address)) return false;
            string a = address.Trim();
            if (a.Length < 2 || a.Length > 300) return false;
            string host;
            int port;
            if (!SplitHostPort(a, out host, out port)) return false;
            if (string.IsNullOrEmpty(host) || port < 1 || port > 65535) return false;
            System.Net.IPAddress ip;
            if (host.IndexOf(':') >= 0)
                return System.Net.IPAddress.TryParse(host, out ip)
                    && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            if (a.Length < 3) return false;
            int letters = 0;
            foreach (char c in host)
            {
                if (char.IsLetterOrDigit(c)) { letters++; continue; }
                if (c == '.' || c == '-' || c == '_') continue;
                return false;
            }
            return letters > 0;
        }

        /// <summary>
        /// 密码只接受 1–8 位可见 ASCII（VNC 限制），排除空白与重复占位符（如 "..." / "---" / "***"）。
        /// UI-08: 支持含 2 个及以上不同符号的合法纯符号密码（如 !@#$%^&amp;*）。
        /// </summary>
        internal static bool LooksLikePassword(string password)
        {
            if (string.IsNullOrEmpty(password)) return false;
            string p = password.Trim();
            if (p.Length < 1 || p.Length > 8) return false;
            bool hasAlnum = false;
            bool hasDistinct = false;
            char first = p[0];
            foreach (char c in p)
            {
                if (c < 0x21 || c > 0x7E) return false;
                if (char.IsLetterOrDigit(c)) hasAlnum = true;
                if (c != first) hasDistinct = true;
            }
            if (hasAlnum) return true;
            // 纯符号密码：至少 4 位且不全是同一个重复占位字符（拦截 "..." / "---" / "***"）。
            return p.Length >= 4 && hasDistinct;
        }

        /// <summary>
        /// 判断解析出来的邀请信息是否指向本机自身的受控端：
        /// 本机点击「复制邀请信息」后（即使被剪贴板工具改写序列号、或重开软件），
        /// 绝不应该弹窗询问是否远程控制自己。
        /// </summary>
        internal static bool IsSelfInvite(string address, string password,
            System.Collections.Generic.IEnumerable<string> localIps,
            System.Collections.Generic.IEnumerable<int> localPorts,
            string localPassword)
        {
            if (string.IsNullOrEmpty(address)) return false;
            string host;
            int port;
            if (!SplitHostPort(address, out host, out port)) return false;

            bool isLocalHost = false;
            if (string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            {
                isLocalHost = true;
            }
            else if (localIps != null)
            {
                foreach (string ip in localIps)
                {
                    if (!string.IsNullOrEmpty(ip) &&
                        string.Equals(host, ip.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        isLocalHost = true;
                        break;
                    }
                }
            }
            if (!isLocalHost) return false;

            if (localPorts != null)
            {
                foreach (int lp in localPorts)
                {
                    if (lp > 0 && lp == port) return true;
                }
            }
            if (!string.IsNullOrEmpty(localPassword) &&
                string.Equals(password, localPassword, StringComparison.Ordinal))
            {
                return true;
            }
            return false;
        }

        internal static bool IsSelfInvite(string address, string password, int extraPort, string extraPassword)
        {
            var ips = new System.Collections.Generic.List<string>();
            try
            {
                var list = NewLanVnc.NetInfo.ListIpv4();
                if (list != null)
                {
                    foreach (var item in list)
                        if (item != null && !string.IsNullOrEmpty(item.Ip)) ips.Add(item.Ip);
                }
            }
            catch (Exception) { }

            var ports = new System.Collections.Generic.List<int>();
            if (extraPort > 0) ports.Add(extraPort);
            try { int p = NewLanVnc.RegStore.ReadPort(); if (p > 0) ports.Add(p); } catch (Exception) { }
            try { int sp = NewLanVnc.RegStore.ReadServicePort(); if (sp > 0) ports.Add(sp); } catch (Exception) { }

            string ownPw = extraPassword;
            if (string.IsNullOrEmpty(ownPw))
            {
                try { ownPw = NewLanVnc.RegStore.ReadPassword(); } catch (Exception) { }
            }
            return IsSelfInvite(address, password, ips, ports, ownPw);
        }

        static bool SplitHostPort(string address, out string host, out int port)
        {
            host = null;
            port = 16000;
            string a = (address ?? "").Trim();
            if (a.Length == 0) return false;
            if (a.StartsWith("[", StringComparison.Ordinal))
            {
                int close = a.IndexOf(']');
                if (close <= 1) return false;
                host = a.Substring(1, close - 1);
                if (close + 1 < a.Length)
                {
                    if (a[close + 1] != ':') return false;
                    if (!int.TryParse(a.Substring(close + 2), out port) || port < 1 || port > 65535)
                        return false;
                }
                return host.Length > 0;
            }
            int firstColon = a.IndexOf(':');
            int lastColon = a.LastIndexOf(':');
            if (firstColon >= 0 && firstColon != lastColon)
            {
                // UI-07: 多个冒号视为裸 IPv6（无端口，使用默认 16000）。
                System.Net.IPAddress ip;
                if (!System.Net.IPAddress.TryParse(a, out ip) ||
                    ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                    return false;
                host = a;
                return true;
            }
            if (lastColon > 0)
            {
                host = a.Substring(0, lastColon);
                return host.Length > 0 && int.TryParse(a.Substring(lastColon + 1), out port)
                    && port >= 1 && port <= 65535;
            }
            if (lastColon == 0) return false;
            host = a;
            return true;
        }

        static void TryTake(string line, string label, ref string value)
        {
            if (value != null) return;
            if (!line.StartsWith(label, StringComparison.Ordinal)) return;
            int i = label.Length;
            while (i < line.Length && (line[i] == ' ' || line[i] == '\t')) i++;
            // UI-08: 只消费至多一个键值分隔符（：/:/=），绝不吞掉密码自身以 : 或 = 开头的有效字符。
            if (i >= line.Length || (line[i] != '：' && line[i] != ':' && line[i] != '=')) return;
            i++;
            while (i < line.Length && (line[i] == ' ' || line[i] == '\t')) i++;
            if (i >= line.Length) return;
            string v = line.Substring(i).Trim();
            if (v.Length > 0) value = v;
        }
    }

    /// <summary>控制端收到剪贴板连接信息后的确认窗：展示地址/密码，用户点连接才继续。</summary>
    internal sealed class ConnectInviteDialog : Window
    {
        public ConnectInviteDialog(string address, string password, string expiry)
        {
            Title = "收到连接信息";
            Width = 500;
            Height = 330;
            MinWidth = 460;
            MinHeight = 300;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            Background = new SolidColorBrush(Color.FromRgb(245, 246, 248));
            FontFamily = new FontFamily("Microsoft YaHei UI");
            FontSize = 13;

            Grid root = new Grid();
            root.Margin = new Thickness(20);
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Content = root;

            TextBlock title = new TextBlock();
            title.Text = "检测到一条连接信息";
            title.FontSize = 18;
            title.FontWeight = FontWeights.SemiBold;
            Grid.SetRow(title, 0);
            root.Children.Add(title);

            TextBlock warn = new TextBlock();
            warn.Text = "来源：剪贴板。请确认这是对方本人发送的连接信息；确认后才会尝试连接。";
            warn.FontSize = 12;
            warn.Foreground = new SolidColorBrush(Color.FromRgb(190, 110, 0));
            warn.TextWrapping = TextWrapping.Wrap;
            warn.Margin = new Thickness(0, 8, 0, 14);
            Grid.SetRow(warn, 1);
            root.Children.Add(warn);

            StackPanel fields = new StackPanel();
            fields.Margin = new Thickness(0, 0, 0, 12);
            fields.Children.Add(FieldLabel("连接地址"));
            fields.Children.Add(ReadOnlyBox(address ?? "", 30));
            fields.Children.Add(FieldLabel("连接密码"));
            fields.Children.Add(ReadOnlyBox(string.IsNullOrEmpty(password) ? "（空，连接时会要求输入）" : password, 30));
            if (!string.IsNullOrEmpty(expiry))
            {
                fields.Children.Add(FieldLabel("有效期"));
                fields.Children.Add(ReadOnlyBox(expiry, 26));
            }
            Grid.SetRow(fields, 2);
            root.Children.Add(fields);

            StackPanel buttons = new StackPanel();
            buttons.Orientation = Orientation.Horizontal;
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
            buttons.VerticalAlignment = VerticalAlignment.Bottom;
            Button connect = new Button();
            connect.Content = "连接";
            connect.Width = 88;
            connect.Height = 32;
            connect.IsDefault = true;
            connect.Click += delegate { DialogResult = true; };
            buttons.Children.Add(connect);
            Button cancel = new Button();
            cancel.Content = "取消";
            cancel.Width = 88;
            cancel.Height = 32;
            cancel.Margin = new Thickness(8, 0, 0, 0);
            cancel.IsCancel = true;
            cancel.Click += delegate { DialogResult = false; };
            buttons.Children.Add(cancel);
            Grid.SetRow(buttons, 3);
            root.Children.Add(buttons);
        }

        static TextBlock FieldLabel(string text)
        {
            TextBlock t = new TextBlock();
            t.Text = text;
            t.FontSize = 11;
            t.Foreground = Brushes.Gray;
            t.Margin = new Thickness(0, 8, 0, 4);
            return t;
        }

        static TextBox ReadOnlyBox(string text, double height)
        {
            TextBox b = new TextBox();
            b.Text = text;
            b.IsReadOnly = true;
            b.Height = height;
            b.Padding = new Thickness(8, 0, 8, 0);
            b.VerticalContentAlignment = VerticalAlignment.Center;
            b.FontFamily = new FontFamily("Consolas");
            b.FontSize = 13;
            b.BorderBrush = new SolidColorBrush(Color.FromRgb(210, 214, 220));
            b.BorderThickness = new Thickness(1);
            return b;
        }
    }
}
