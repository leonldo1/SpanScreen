using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace NewLanVnc
{
    /// <summary>WPF 密码对话框：内联校验、显示/隐藏、随机生成。留空表示清除仅查看密码。</summary>
    internal sealed class PasswordDialogWpf : Window
    {
        readonly PasswordBox box;
        readonly TextBox visible;
        readonly CheckBox show;
        readonly TextBlock error;
        readonly bool allowEmpty;
        bool syncing;

        public string Password { get; private set; }

        public PasswordDialogWpf(string current)
            : this(current, "修改密码", "新密码（8 位字母与数字组合，不能纯数字）：", false)
        {
        }

        public PasswordDialogWpf(string current, string title, string label, bool allowEmpty)
        {
            this.allowEmpty = allowEmpty;
            Title = string.IsNullOrEmpty(title) ? "修改密码" : title;
            Width = 420;
            Height = 300;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            Background = Theme.Background;
            FontFamily = Theme.Font;
            FontSize = 13;

            StackPanel root = new StackPanel();
            root.Margin = new Thickness(20);
            Content = root;

            TextBlock lab = Theme.Label(string.IsNullOrEmpty(label) ? "新密码：" : label);
            lab.FontSize = 12.5;
            lab.Margin = new Thickness(0, 0, 0, 6);
            root.Children.Add(lab);

            box = new PasswordBox();
            box.Height = 32;
            box.Padding = new Thickness(6, 4, 6, 4);
            box.MaxLength = 8;
            box.FontSize = 13;
            box.Password = current ?? "";
            root.Children.Add(box);

            visible = new TextBox();
            visible.Height = 32;
            visible.Padding = new Thickness(6, 4, 6, 4);
            visible.MaxLength = 8;
            visible.FontSize = 13;
            visible.Visibility = Visibility.Collapsed;
            root.Children.Add(visible);

            show = new CheckBox();
            show.Content = "显示密码";
            show.Margin = new Thickness(0, 8, 0, 0);
            show.Checked += delegate { SetShown(true); };
            show.Unchecked += delegate { SetShown(false); };
            root.Children.Add(show);

            error = new TextBlock();
            error.Foreground = Theme.Red;
            error.FontSize = 12;
            error.TextWrapping = TextWrapping.Wrap;
            error.Margin = new Thickness(0, 6, 0, 0);
            error.Visibility = Visibility.Collapsed;
            root.Children.Add(error);

            StackPanel buttons = new StackPanel();
            buttons.Orientation = Orientation.Horizontal;
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
            buttons.Margin = new Thickness(0, 16, 0, 0);
            Button random = Theme.Button("随机生成", false);
            random.Margin = new Thickness(0, 0, 8, 0);
            random.Click += delegate { SetPassword(PasswordPolicy.NewPassword()); };
            buttons.Children.Add(random);
            Button ok = Theme.Button("确定", true);
            ok.Width = 84;
            ok.IsDefault = true;
            ok.Click += delegate { TryOk(); };
            buttons.Children.Add(ok);
            Button cancel = Theme.Button("取消", false);
            cancel.Width = 84;
            cancel.Margin = new Thickness(8, 0, 0, 0);
            cancel.IsCancel = true;
            cancel.Click += delegate { DialogResult = false; };
            buttons.Children.Add(cancel);
            root.Children.Add(buttons);

            box.PasswordChanged += delegate
            {
                if (syncing) return;
                syncing = true;
                visible.Text = box.Password;
                syncing = false;
                error.Visibility = Visibility.Collapsed;
            };
            visible.TextChanged += delegate
            {
                if (syncing) return;
                syncing = true;
                box.Password = visible.Text;
                syncing = false;
                error.Visibility = Visibility.Collapsed;
            };

            Loaded += delegate { box.Focus(); box.SelectAll(); };
        }

        void SetShown(bool on)
        {
            if (on)
            {
                visible.Text = box.Password;
                visible.Visibility = Visibility.Visible;
                box.Visibility = Visibility.Collapsed;
                visible.Focus();
                visible.SelectAll();
            }
            else
            {
                box.Password = visible.Text;
                box.Visibility = Visibility.Visible;
                visible.Visibility = Visibility.Collapsed;
                box.Focus();
            }
        }

        void SetPassword(string pw)
        {
            syncing = true;
            box.Password = pw;
            visible.Text = pw;
            syncing = false;
            error.Visibility = Visibility.Collapsed;
        }

        string Current()
        {
            return show.IsChecked == true ? visible.Text : box.Password;
        }

        void TryOk()
        {
            string pw = Current() ?? "";
            if (allowEmpty && pw.Length == 0)
            {
                Password = "";
                DialogResult = true;
                return;
            }
            bool valid = pw.Length == PasswordPolicy.Length;
            if (valid)
            {
                foreach (char ch in pw)
                {
                    if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z')))
                    {
                        valid = false;
                        break;
                    }
                }
            }
            if (!valid || PasswordPolicy.IsWeak(pw))
            {
                error.Text = "请输入 8 位字母与数字组合（不能纯数字或全同字符）。";
                error.Visibility = Visibility.Visible;
                return;
            }
            Password = pw;
            DialogResult = true;
        }
    }
}
