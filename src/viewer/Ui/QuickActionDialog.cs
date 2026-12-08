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

            Window w = NewLanVnc.UiKit.DialogShell("快捷按钮设置", 460, 330);
            w.Owner = owner;
            w.Foreground = NewLanVnc.Theme.Brush("text");

            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(20);
            w.Content = sp;

            sp.Children.Add(Label("种类"));
            ComboBox cb = new ComboBox();
            cb.Items.Add("浏览器");
            cb.Items.Add("资源管理器");
            cb.SelectedIndex = kind == 0 ? 0 : 1;
            sp.Children.Add(cb);

            sp.Children.Add(Label("名称"));
            TextBox tbName = NewLanVnc.UiKit.Input();
            tbName.Text = name;
            sp.Children.Add(tbName);

            sp.Children.Add(Label("地址（浏览器填网址，资源管理器填 \\\\服务器\\共享 或盘符路径）"));
            TextBox tbTarget = NewLanVnc.UiKit.Input();
            tbTarget.Text = target;
            sp.Children.Add(tbTarget);

            TextBlock error = NewLanVnc.UiKit.Text("", NewLanVnc.Theme.FsHint, "redInk", false, true);
            error.Margin = new Thickness(0, 6, 0, 0);
            error.Visibility = Visibility.Collapsed;
            sp.Children.Add(error);

            Button cancel = NewLanVnc.UiKit.Button("取消", NewLanVnc.BtnKind.Normal);
            cancel.Width = 92;
            cancel.IsCancel = true;
            cancel.Click += delegate { w.DialogResult = false; };
            Button ok = NewLanVnc.UiKit.Button("保存", NewLanVnc.BtnKind.Primary);
            ok.Width = 92;
            ok.IsDefault = true;
            ok.Click += delegate
            {
                string n = (tbName.Text ?? "").Trim();
                string t = (tbTarget.Text ?? "").Trim();
                if (t.Length == 0)
                {
                    error.Text = "请填写地址。";
                    error.Visibility = Visibility.Visible;
                    tbTarget.Focus();
                    return;
                }
                bool browser = cb.SelectedIndex == 0;
                if (browser)
                {
                    if (!t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                        !t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        t = "http://" + t;
                }
                else
                {
                    // 不允许引号/换行，避免当成 explorer 参数注入
                    if (t.IndexOf('"') >= 0 || t.IndexOf('\n') >= 0)
                    {
                        error.Text = "路径里不能包含引号或换行。";
                        error.Visibility = Visibility.Visible;
                        return;
                    }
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

        static TextBlock Label(string text)
        {
            TextBlock t = NewLanVnc.UiKit.Text(text, NewLanVnc.Theme.FsHint, "muted", false, true);
            t.Margin = new Thickness(0, 8, 0, 4);
            return t;
        }
    }
}
