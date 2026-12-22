using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NewLanVncViewer
{
    /// <summary>
    /// 快捷按钮设置：种类（浏览器/资源管理器）+ 名称 + 地址。
    /// 返回值格式 "kind|name|target"，取消返回 null。
    /// </summary>
    internal static class QuickActionDialog
    {
        public static string Ask(Window owner, string existing)
        {
            byte kind = 0;
            string name = "";
            string target = "";
            if (!string.IsNullOrEmpty(existing))
            {
                string[] p = existing.Split('|');
                if (p.Length >= 3)
                {
                    byte.TryParse(p[0], out kind);
                    name = p[1];
                    target = p[2];
                }
            }

            Window w = NewLanVnc.UiKit.DialogShell("快捷按钮设置", 460, 355);
            w.Owner = owner;
            w.Foreground = NewLanVnc.Theme.Brush("text");

            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(20);
            w.Content = sp;

            sp.Children.Add(Label("种类"));
            bool isExplorer = kind != 0;
            Grid kindRow = new Grid();
            kindRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            kindRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            kindRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Button btnBrowser = NewLanVnc.UiKit.Button(null, NewLanVnc.BtnKind.Normal, NewLanVnc.BtnSize.Md);
            btnBrowser.Content = NewLanVnc.UiKit.IconText("open", "浏览器");
            btnBrowser.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumn(btnBrowser, 0);
            kindRow.Children.Add(btnBrowser);

            Button btnExplorer = NewLanVnc.UiKit.Button(null, NewLanVnc.BtnKind.Normal, NewLanVnc.BtnSize.Md);
            btnExplorer.Content = NewLanVnc.UiKit.IconText("folder", "资源管理器");
            btnExplorer.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumn(btnExplorer, 2);
            kindRow.Children.Add(btnExplorer);
            sp.Children.Add(kindRow);

            sp.Children.Add(Label("名称"));
            TextBox tbName = NewLanVnc.UiKit.Input();
            tbName.Text = name;
            sp.Children.Add(tbName);

            TextBlock targetLabel = Label("");
            sp.Children.Add(targetLabel);
            TextBox tbTarget = NewLanVnc.UiKit.Input();
            tbTarget.Text = target;
            sp.Children.Add(tbTarget);

            TextBlock error = NewLanVnc.UiKit.Text("", NewLanVnc.Theme.FsHint, "redInk", false, true);
            error.Margin = new Thickness(0, 6, 0, 0);
            error.Visibility = Visibility.Collapsed;
            sp.Children.Add(error);

            Action applyKindUi = delegate
            {
                btnBrowser.Background = NewLanVnc.Theme.Brush(!isExplorer ? "accentSoft" : "surface");
                btnBrowser.BorderBrush = NewLanVnc.Theme.Brush(!isExplorer ? "accentBorder" : "borderStrong");
                btnBrowser.Foreground = NewLanVnc.Theme.Brush(!isExplorer ? "accent" : "text");
                btnExplorer.Background = NewLanVnc.Theme.Brush(isExplorer ? "accentSoft" : "surface");
                btnExplorer.BorderBrush = NewLanVnc.Theme.Brush(isExplorer ? "accentBorder" : "borderStrong");
                btnExplorer.Foreground = NewLanVnc.Theme.Brush(isExplorer ? "accent" : "text");
                targetLabel.Text = isExplorer
                    ? "路径（支持 \\\\服务器、\\\\服务器\\共享 或本地盘符目录如 C:\\Users）"
                    : "网址（支持 http:// 或 https://，输入 \\\\ 路径将自动切到资源管理器）";
                error.Visibility = Visibility.Collapsed;
            };
            applyKindUi();

            btnBrowser.Click += delegate { isExplorer = false; applyKindUi(); };
            btnExplorer.Click += delegate { isExplorer = true; applyKindUi(); };

            tbTarget.TextChanged += delegate
            {
                if (error.Visibility == Visibility.Visible) error.Visibility = Visibility.Collapsed;
                string cur = (tbTarget.Text ?? "").Trim();
                if (LooksLikeFolderPath(cur) && !isExplorer)
                {
                    isExplorer = true;
                    applyKindUi();
                }
                else if ((cur.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                          cur.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) && isExplorer)
                {
                    isExplorer = false;
                    applyKindUi();
                }
            };

            Button cancel = NewLanVnc.UiKit.Button("取消", NewLanVnc.BtnKind.Normal);
            cancel.Width = 92;
            cancel.IsCancel = true;
            cancel.Click += delegate { w.DialogResult = false; };
            Button ok = NewLanVnc.UiKit.Button("保存", NewLanVnc.BtnKind.Primary);
            ok.Width = 92;
            ok.IsDefault = true;
            ok.Click += delegate
            {
                string n = (tbName.Text ?? "").Trim().Replace("|", " ");
                string t = (tbTarget.Text ?? "").Trim();
                if (t.Length == 0)
                {
                    error.Text = "请填写地址。";
                    error.Visibility = Visibility.Visible;
                    tbTarget.Focus();
                    return;
                }
                if (t.IndexOf('|') >= 0 || HasControlChars(t))
                {
                    error.Text = "地址里不能包含竖线（|）或换行等控制字符。";
                    error.Visibility = Visibility.Visible;
                    tbTarget.Focus();
                    return;
                }
                if (LooksLikeFolderPath(t))
                {
                    isExplorer = true;
                    applyKindUi();
                }
                bool browser = !isExplorer;
                if (browser)
                {
                    if (t.IndexOf('"') >= 0)
                    {
                        error.Text = "网址里不能包含引号。";
                        error.Visibility = Visibility.Visible;
                        tbTarget.Focus();
                        return;
                    }
                    int schemeIdx = t.IndexOf("://", StringComparison.Ordinal);
                    if (schemeIdx >= 0)
                    {
                        if (!t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                            !t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            error.Text = "浏览器快捷按钮只支持 http:// 或 https:// 网址。";
                            error.Visibility = Visibility.Visible;
                            tbTarget.Focus();
                            return;
                        }
                    }
                    else
                    {
                        // 拦截 javascript: / file: / ms-msdt: 等非 http(s) 协议
                        int colonIdx = t.IndexOf(':');
                        if (colonIdx > 0 && IsSchemePrefix(t.Substring(0, colonIdx)) &&
                            !IsHostPort(t, colonIdx))
                        {
                            error.Text = "浏览器快捷按钮只支持 http:// 或 https:// 网址。";
                            error.Visibility = Visibility.Visible;
                            tbTarget.Focus();
                            return;
                        }
                        t = "http://" + t;
                    }
                    Uri uri;
                    if (!Uri.TryCreate(t, UriKind.Absolute, out uri) ||
                        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                        string.IsNullOrEmpty(uri.Host))
                    {
                        error.Text = "网址格式无效，请检查后重试。";
                        error.Visibility = Visibility.Visible;
                        tbTarget.Focus();
                        return;
                    }
                }
                else
                {
                    string pathErr;
                    string normalized;
                    if (!ValidateFolderTarget(t, out normalized, out pathErr))
                    {
                        error.Text = pathErr;
                        error.Visibility = Visibility.Visible;
                        tbTarget.Focus();
                        return;
                    }
                    t = normalized;
                }
                if (n.Length == 0) n = browser ? "浏览器" : "资源管理器";
                w.Tag = (browser ? "0" : "1") + "|" + n + "|" + t;
                w.DialogResult = true;
            };
            StackPanel buttons = NewLanVnc.UiKit.ButtonRow(cancel, ok);
            buttons.Margin = new Thickness(0, 14, 0, 0);
            sp.Children.Add(buttons);

            w.Loaded += delegate { tbName.Focus(); };
            return w.ShowDialog() == true ? (string)w.Tag : null;
        }

        internal static bool LooksLikeFolderPath(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            if (s.StartsWith("\\\\", StringComparison.Ordinal)) return true;
            if (s.Length >= 3 &&
                ((s[0] >= 'A' && s[0] <= 'Z') || (s[0] >= 'a' && s[0] <= 'z')) &&
                s[1] == ':' && (s[2] == '\\' || s[2] == '/'))
                return true;
            return false;
        }

        internal static bool ValidateFolderTarget(string raw, out string normalized, out string err)
        {
            normalized = null;
            err = null;
            string t = (raw ?? "").Trim();
            if (t.Length == 0) { err = "请填写路径。"; return false; }
            if (t.IndexOf('"') >= 0 || HasControlChars(t))
            {
                err = "路径里不能包含引号或换行等控制字符。";
                return false;
            }
            if (t.StartsWith("/", StringComparison.Ordinal) || t.StartsWith("-", StringComparison.Ordinal))
            {
                err = "路径不能以 / 或 - 开头。";
                return false;
            }
            string uncRoot;
            if (NewLanVnc.ShellLauncher.TryNormalizeUncServerRoot(t, out uncRoot))
            {
                normalized = uncRoot;
                return true;
            }
            if (t.StartsWith("\\\\", StringComparison.Ordinal))
            {
                try
                {
                    string full = System.IO.Path.GetFullPath(t);
                    Uri unc;
                    if (!Uri.TryCreate(full, UriKind.Absolute, out unc) || !unc.IsUnc ||
                        string.IsNullOrEmpty(unc.Host) || unc.Segments.Length < 2)
                    {
                        err = "网络共享路径格式无效（示例：\\\\fileserver 或 \\\\fileserver\\share）。";
                        return false;
                    }
                    normalized = full;
                    return true;
                }
                catch (Exception)
                {
                    err = "网络共享路径格式无效（示例：\\\\fileserver 或 \\\\fileserver\\share）。";
                    return false;
                }
            }
            if (LooksLikeFolderPath(t))
            {
                try
                {
                    normalized = System.IO.Path.GetFullPath(t);
                    return true;
                }
                catch (Exception)
                {
                    err = "本地路径格式无效（示例：C:\\Users）。";
                    return false;
                }
            }
            err = "资源管理器请填写 \\\\服务器、\\\\服务器\\共享 或本地盘符路径（如 C:\\Users）。";
            return false;
        }

        static bool HasControlChars(string s)
        {
            for (int i = 0; i < s.Length; i++)
                if (s[i] < 0x20 || s[i] == '\0') return true;
            return false;
        }

        static bool IsSchemePrefix(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            if (!char.IsLetter(s[0])) return false;
            for (int i = 1; i < s.Length; i++)
            {
                char c = s[i];
                if (!char.IsLetterOrDigit(c) && c != '+' && c != '-' && c != '.') return false;
            }
            return true;
        }

        static bool IsHostPort(string t, int colonIdx)
        {
            int i = colonIdx + 1;
            if (i >= t.Length || !char.IsDigit(t[i])) return false;
            while (i < t.Length && char.IsDigit(t[i])) i++;
            return i == t.Length || t[i] == '/' || t[i] == '?' || t[i] == '#';
        }

        static TextBlock Label(string text)
        {
            TextBlock t = NewLanVnc.UiKit.Text(text, NewLanVnc.Theme.FsHint, "muted", false, true);
            t.Margin = new Thickness(0, 8, 0, 4);
            return t;
        }
    }
}
