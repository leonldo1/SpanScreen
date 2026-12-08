using System;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NewLanVncViewer
{
    internal static class CertTrustDialog
    {
        public static bool Ask(Window owner, CertMismatchException ex)
        {
            Window w = NewLanVnc.UiKit.DialogShell("证书指纹已变化", 640, 410);
            w.Owner = owner;
            w.Foreground = NewLanVnc.Theme.Brush("text");

            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(20);
            w.Content = sp;

            sp.Children.Add(NewLanVnc.UiKit.Text("被控端证书指纹已变化", 18, "text", true));

            TextBlock msg = NewLanVnc.UiKit.Text(
                "这可能是被控端重装/证书重建，也可能是中间人攻击。\r\n请与被控端确认后再选择。",
                NewLanVnc.Theme.FsSub, "amberInk", false, true);
            msg.Margin = new Thickness(0, 8, 0, 14);
            sp.Children.Add(msg);

            sp.Children.Add(Label("原指纹（已记录）"));
            sp.Children.Add(FingerprintBox(ex.OldFingerprint ?? "（无）", 28));
            sp.Children.Add(Label("新指纹（当前证书）"));
            sp.Children.Add(FingerprintBox(ex.NewFingerprint ?? "（无）", 28));

            TextBlock host = NewLanVnc.UiKit.Text("主机：" + ex.Host + ":" + ex.Port,
                NewLanVnc.Theme.FsSub, "muted");
            host.Margin = new Thickness(0, 10, 0, 0);
            sp.Children.Add(host);

            sp.Children.Add(Buttons(w, "信任新证书并连接"));
            w.Loaded += delegate { FocusCancel(w); };
            return w.ShowDialog() == true;
        }

        /// <summary>
        /// 首次连接：核对指纹后才信任。默认按钮是"取消"，回车不会等于"信任"。
        /// </summary>
        public static bool AskFirstUse(Window owner, string hostPort, string fingerprint)
        {
            Window w = NewLanVnc.UiKit.DialogShell("首次连接：核对证书指纹", 640, 390);
            w.Owner = owner;
            w.Foreground = NewLanVnc.Theme.Brush("text");

            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(20);
            w.Content = sp;

            sp.Children.Add(NewLanVnc.UiKit.Text("首次连接，请核对被控端指纹", 18, "text", true));

            TextBlock msg = NewLanVnc.UiKit.Text(
                "请通过可信渠道（电话/聊天）与对方核对下方指纹，确认一致后再连接。\r\n" +
                "如果无法核对，或指纹与对方看到的不一致，请点取消。",
                NewLanVnc.Theme.FsSub, "amberInk", false, true);
            msg.Margin = new Thickness(0, 8, 0, 14);
            sp.Children.Add(msg);

            sp.Children.Add(Label("证书指纹（SHA-256）"));
            TextBox fp = FingerprintBox(FormatFingerprint(fingerprint), 52);
            fp.TextWrapping = TextWrapping.Wrap;
            fp.AcceptsReturn = true;
            sp.Children.Add(fp);

            TextBlock host = NewLanVnc.UiKit.Text("主机：" + hostPort, NewLanVnc.Theme.FsSub, "muted");
            host.Margin = new Thickness(0, 10, 0, 0);
            sp.Children.Add(host);

            sp.Children.Add(Buttons(w, "信任并连接"));
            w.Loaded += delegate { FocusCancel(w); };
            return w.ShowDialog() == true;
        }

        static void FocusCancel(Window w)
        {
            // 初始焦点给"取消"：空格/回车不会直接信任证书。
            try
            {
                if (w.Content is DependencyObject)
                {
                    FrameworkElement root = w.Content as FrameworkElement;
                    if (root != null)
                    {
                        Button first = FindFirstButton(root);
                        if (first != null) first.Focus();
                    }
                }
            }
            catch (Exception) { }
        }

        static Button FindFirstButton(DependencyObject d)
        {
            Button b = d as Button;
            if (b != null) return b;
            int n = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < n; i++)
            {
                Button found = FindFirstButton(VisualTreeHelper.GetChild(d, i));
                if (found != null) return found;
            }
            return null;
        }

        /// <summary>统一「取消在左、信任在右、同宽」；取消默认焦点。</summary>
        static StackPanel Buttons(Window w, string trustText)
        {
            Button cancel = NewLanVnc.UiKit.Button("取消", NewLanVnc.BtnKind.Normal);
            cancel.Width = 136;
            cancel.IsCancel = true;
            cancel.IsDefault = true;
            cancel.Click += delegate { w.DialogResult = false; };
            Button trust = NewLanVnc.UiKit.Button(trustText, NewLanVnc.BtnKind.Danger);
            trust.Width = 136;
            trust.Click += delegate { w.DialogResult = true; };
            StackPanel row = NewLanVnc.UiKit.ButtonRow(cancel, trust);
            row.Margin = new Thickness(0, 16, 0, 0);
            return row;
        }

        static string FormatFingerprint(string fp)
        {
            if (string.IsNullOrEmpty(fp)) return "（无）";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < fp.Length; i += 2)
            {
                if (i > 0) sb.Append(i % 32 == 0 ? "\r\n" : " ");
                sb.Append(fp.Substring(i, Math.Min(2, fp.Length - i)));
            }
            return sb.ToString();
        }

        static TextBlock Label(string text)
        {
            TextBlock t = NewLanVnc.UiKit.Text(text, NewLanVnc.Theme.FsHint, "muted");
            t.Margin = new Thickness(0, 6, 0, 2);
            return t;
        }

        static TextBox FingerprintBox(string text, double height)
        {
            TextBox b = NewLanVnc.UiKit.Input(true, height);
            b.Text = text;
            b.IsReadOnly = true;
            b.FontSize = 12;
            b.VerticalContentAlignment = VerticalAlignment.Center;
            return b;
        }
    }
}
