using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NewLanVncViewer
{
    /// <summary>简单文本输入框（重命名用）。取消返回 null。</summary>
    internal static class PromptDialog
    {
        public static string Ask(Window owner, string title, string subject, string initial)
        {
            Window w = NewLanVnc.UiKit.DialogShell(title, 420, 200);
            w.Height = double.NaN;
            w.SizeToContent = SizeToContent.Height;
            w.MinHeight = 160;
            w.Foreground = NewLanVnc.Theme.Brush("text");

            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(20);
            w.Content = sp;

            TextBlock sub = NewLanVnc.UiKit.Text(subject, NewLanVnc.Theme.FsSub, "muted");
            sub.Margin = new Thickness(0, 0, 0, 10);
            sp.Children.Add(sub);

            TextBox tb = NewLanVnc.UiKit.Input();
            tb.Text = initial ?? "";
            sp.Children.Add(tb);

            Button cancel = NewLanVnc.UiKit.Button("取消", NewLanVnc.BtnKind.Normal);
            cancel.Width = 92;
            cancel.IsCancel = true;
            cancel.Click += delegate { w.Close(); };
            Button ok = NewLanVnc.UiKit.Button("确定", NewLanVnc.BtnKind.Primary);
            ok.Width = 92;
            ok.IsDefault = true;
            bool accepted = false;
            ok.Click += delegate { accepted = true; w.Close(); };

            StackPanel buttons = NewLanVnc.UiKit.ButtonRow(cancel, ok);
            buttons.Margin = new Thickness(0, 16, 0, 0);
            sp.Children.Add(buttons);

            w.Loaded += delegate { tb.Focus(); tb.SelectAll(); };
            w.Owner = owner;
            w.ShowDialog();
            return accepted ? tb.Text : null;
        }
    }

    /// <summary>
    /// 双击主机后的密码对话框：只问密码 + 是否记住。
    /// 首连的证书核对是另一个窗口（TLS 握手后才知道指纹）。
    /// </summary>
    internal static class ConnectDialog
    {
        internal sealed class Result
        {
            public string Password = "";
            public bool Remember;
            /// <summary>标准明文 VNC（用于 RealVNC Server 配成 VNC Password 的场景）。</summary>
            public bool PlainVnc;
        }

        public static Result Ask(Window owner, string address, string savedPassword, bool savedPlain = false)
        {
            Window w = NewLanVnc.UiKit.DialogShell("连接到 " + address, 460, 330);
            w.Height = double.NaN;
            w.SizeToContent = SizeToContent.Height;
            w.MinHeight = 300;
            w.Foreground = NewLanVnc.Theme.Brush("text");

            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(22);
            w.Content = sp;

            TextBlock host = NewLanVnc.UiKit.Text(address, 16, "text", true);
            sp.Children.Add(host);

            TextBlock sub = NewLanVnc.UiKit.Text("请输入被控端的 VNC 密码（最多 8 位，ASCII 字符）",
                NewLanVnc.Theme.FsSub, "muted", false, true);
            sub.Margin = new Thickness(0, 4, 0, 16);
            sp.Children.Add(sub);

            PasswordBox pw = NewLanVnc.UiKit.Password();
            pw.MaxLength = 8;
            pw.Password = savedPassword ?? "";
            sp.Children.Add(pw);

            TextBlock error = NewLanVnc.UiKit.Text("", NewLanVnc.Theme.FsHint, "redInk", false, true);
            error.Margin = new Thickness(0, 6, 0, 0);
            error.Visibility = Visibility.Collapsed;
            sp.Children.Add(error);

            pw.PasswordChanged += delegate
            {
                error.Visibility = Visibility.Collapsed;
            };

            CheckBox remember = NewLanVnc.UiKit.Check("记住密码（下次双击直接连接）",
                !string.IsNullOrEmpty(savedPassword));
            remember.Margin = new Thickness(0, 14, 0, 0);
            sp.Children.Add(remember);

            // RealVNC Server 不支持我们的 TLS 包装，只能用标准明文 RFB + VncAuth。
            CheckBox plain = NewLanVnc.UiKit.Check("标准 VNC（明文，用于 RealVNC Server）", savedPlain);
            plain.Margin = new Thickness(0, 8, 0, 0);
            plain.ToolTip = "先在 RealVNC Server 的设置里把认证改为 VNC Password，并允许未加密连接。";
            sp.Children.Add(plain);

            Button cancel = NewLanVnc.UiKit.Button("取消", NewLanVnc.BtnKind.Normal);
            cancel.Width = 92;
            cancel.IsCancel = true;
            cancel.Click += delegate { w.DialogResult = false; };
            Button ok = NewLanVnc.UiKit.Button("连接", NewLanVnc.BtnKind.Primary);
            ok.Width = 92;
            ok.IsDefault = true;
            ok.Click += delegate
            {
                if (!Validate(error, pw)) return;
                // 首次切到明文连接时明确告知一次：不加密，仅限可信内网。
                if (plain.IsChecked == true && !savedPlain &&
                    !NewLanVnc.UiKit.Confirm(w, "明文连接确认",
                        "标准 VNC（明文）不会加密，密码和画面都可能被同网段抓包。\r\n"
                        + "仅建议在可信内网使用。继续连接吗？",
                        "继续连接", true, "取消", false, 440))
                    return;
                w.DialogResult = true;
            };

            StackPanel buttons = NewLanVnc.UiKit.ButtonRow(cancel, ok);
            buttons.Margin = new Thickness(0, 18, 0, 0);
            sp.Children.Add(buttons);

            w.Loaded += delegate
            {
                if (string.IsNullOrEmpty(pw.Password)) pw.Focus();
                else ok.Focus();
            };
            w.Owner = owner;

            if (w.ShowDialog() != true) return null;
            Result r = new Result();
            r.Password = pw.Password;
            r.Remember = remember.IsChecked == true;
            r.PlainVnc = plain.IsChecked == true;
            return r;
        }

        static bool Validate(TextBlock error, PasswordBox pw)
        {
            if (pw.Password.Length == 0)
            {
                error.Text = "请输入被控端的 VNC 密码。";
                error.Visibility = Visibility.Visible;
                pw.Focus();
                return false;
            }
            foreach (char ch in pw.Password)
            {
                if (ch < 0x20 || ch > 0x7E)
                {
                    error.Text = "密码只能包含 ASCII 可见字符（VNC 限制）。";
                    error.Visibility = Visibility.Visible;
                    pw.Focus();
                    return false;
                }
            }
            error.Visibility = Visibility.Collapsed;
            return true;
        }
    }
}
