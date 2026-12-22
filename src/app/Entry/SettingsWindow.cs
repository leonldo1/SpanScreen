using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NewLanVnc;

namespace NewLanVnc.Entry
{
    /// <summary>
    /// 独立设置窗口（两列）：左列"我这边"，右列"连接 + 通用"。
    /// 刻意不做成主窗弹层——内容多，弹层会出滚动条。
    /// </summary>
    internal sealed class SettingsWindow : Window
    {
        readonly Window owner;
        ComboBox lifeCombo, qualityCombo, themeCombo;
        bool lifetimeUi;   // 程序化改动下拉项时抑制事件（避免弹两次自定义框）

        internal SettingsWindow(Window ownerWindow)
        {
            owner = ownerWindow;
            Title = "设置";
            Width = 760;
            Height = 560;
            MinWidth = 700;
            MinHeight = 480;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            FontFamily = Theme.Font;
            FontSize = Theme.FsBody;
            Background = Theme.Brush("bg");
            Theme.ApplyWindowChrome(this);
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            Content = Build();
            Theme.Changed += OnThemeChanged;
            Closed += delegate { Theme.Changed -= OnThemeChanged; };
        }

        void OnThemeChanged()
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    Background = Theme.Brush("bg");
                    Content = Build();
                }));
            }
            catch (Exception) { }
        }

        static string LifetimeKey { get { return "lifetime"; } }

        /// <summary>协助有效期（小时）；0 表示不限期。默认 7 天。</summary>
        internal static int ReadLifetimeHours()
        {
            string v = NewLanVncViewer.ViewerSettings.ReadValue(LifetimeKey);
            int h;
            if (int.TryParse(v, out h) && h >= 0 && h <= 8760) return h;
            return 168;
        }

        UIElement Build()
        {
            Grid root = new Grid();
            root.Background = Theme.Brush("bg");
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            Border head = new Border();
            head.Background = Theme.Brush("surface");
            head.BorderBrush = Theme.Brush("border");
            head.BorderThickness = new Thickness(0, 0, 0, 1);
            head.Padding = new Thickness(20, 14, 20, 14);
            head.Child = UiKit.Text("设置", 15, "text", true);
            Grid.SetRow(head, 0);
            root.Children.Add(head);

            ScrollViewer scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.Padding = new Thickness(20, 16, 20, 16);
            Grid.SetRow(scroll, 1);

            Grid cols = new Grid();
            cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            StackPanel left = new StackPanel();
            left.Children.Add(GroupTitle("我这边（让别人连我）"));
            left.Children.Add(RowChip("运行方式",
                NewLanVnc.ServiceInstaller.IsInstalled ? "服务模式 · 重启后仍有效" : "临时模式 · 重启后失效",
                NewLanVnc.ServiceInstaller.IsInstalled ? "green" : "amber"));
            left.Children.Add(RowLifetime());
            // UI-13: 若检测到旧版本残留的「仅查看密码」(PasswordViewOnly)，提供显式清除入口。
            if (!string.IsNullOrEmpty(RegStore.ReadEffectiveViewOnlyPassword()) ||
                !string.IsNullOrEmpty(RegStore.ReadViewOnlyPassword()))
            {
                left.Children.Add(RowButton("旧版仅查看密码",
                    "检测到历史残留的仅查看密码，清除后将在本机及下次启动协助时彻底停用",
                    "清除", delegate
                {
                    if (!UiKit.Confirm(this, "清除旧版仅查看密码",
                            "清除后将移除本机历史残留的仅查看密码；若服务模式正在运行，下次启动协助或管理员刷新时同步移除。确定清除吗？",
                            "清除", true, "取消", false, 440))
                        return;
                    RegStore.WriteViewOnlyPassword(null);
                    if (Program.IsAdmin()) RegStore.SyncViewOnlyToService();
                    Content = Build();
                    MessageBox.Show(this,
                        Program.IsAdmin() ? "已清除旧版仅查看密码。"
                            : "已清除本机记录；下次启动协助时将同步移除服务端旧密码。",
                        "设置");
                }));
            }
            left.Children.Add(RowButton("接收文件夹", "下载\\LAN-VNC接收", "打开…", delegate
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Downloads", "LAN-VNC接收");
                try
                {
                    Directory.CreateDirectory(dir);
                    if (!NewLanVnc.ShellLauncher.OpenFolder(dir))
                        MessageBox.Show(this, "打开失败：路径无效。", "设置");
                }
                catch (Exception e) { MessageBox.Show(this, "打开失败：" + e.Message, "设置"); }
            }));
            left.Children.Add(RowAddresses());
            Grid.SetColumn(left, 0);
            cols.Children.Add(left);

            StackPanel right = new StackPanel();
            right.Children.Add(GroupTitle("连接（我连别人）"));
            right.Children.Add(RowSwitch("自动识别剪贴板里的连接信息",
                "复制到连接信息时提示是否连接", "invite", true));
            right.Children.Add(RowSwitch2("缓存缩略图",
                "关闭远程控制窗时留一张画面，存在本机用户目录",
                NewLanVncViewer.ThumbCache.Enabled,
                delegate(bool on) { NewLanVncViewer.ThumbCache.SetEnabled(on); }));
            right.Children.Add(RowQuality());

            right.Children.Add(GroupTitle("通用"));
            right.Children.Add(RowTheme());
            right.Children.Add(RowButton("AI 协同接入（MCP）",
                "本机 MCP 地址、Stdio 配置与最新动态提示词（不绑特定 AI）",
                "查看配置…", delegate { AppShare.AppShareMcpConfigDialog.Show(this); }));
            right.Children.Add(RowButton("日志与数据", "%LOCALAPPDATA%\\NewLanVNC 与 %APPDATA%\\NewLanVNC",
                "打开文件夹", delegate
            {
                try
                {
                    string dir = Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                    Directory.CreateDirectory(dir);
                    if (!NewLanVnc.ShellLauncher.OpenFolder(dir))
                        MessageBox.Show(this, "打开失败：路径无效。", "设置");
                }
                catch (Exception e) { MessageBox.Show(this, "打开失败：" + e.Message, "设置"); }
            }));
            right.Children.Add(RowVersion());
            right.Children.Add(RowUninstall());
            Grid.SetColumn(right, 2);
            cols.Children.Add(right);

            scroll.Content = cols;
            root.Children.Add(scroll);

            Border foot = new Border();
            foot.Background = Theme.Brush("surface");
            foot.BorderBrush = Theme.Brush("border");
            foot.BorderThickness = new Thickness(0, 1, 0, 0);
            foot.Padding = new Thickness(20, 12, 20, 12);
            Grid footRow = new Grid();
            footRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Button exit = UiKit.Button("退出程序", BtnKind.Normal);
            exit.HorizontalAlignment = HorizontalAlignment.Left;
            exit.Click += delegate
            {
                if (!UiKit.Confirm(this, "退出 SpanScreen",
                        "退出后托盘图标会消失；已开启的协助不会自动停止。\r\n确定退出吗？",
                        "退出", true, "取消", false, 420))
                    return;
                WorkbenchWindow wb = owner as WorkbenchWindow;
                Close();
                if (wb != null) wb.ExitApp();
                else { try { Application.Current.Shutdown(); } catch (Exception) { } }
            };
            Grid.SetColumn(exit, 0);
            footRow.Children.Add(exit);
            Button done = UiKit.Button("完成", BtnKind.Primary);
            done.HorizontalAlignment = HorizontalAlignment.Right;
            done.Click += delegate { Close(); };
            Grid.SetColumn(done, 1);
            footRow.Children.Add(done);
            foot.Child = footRow;
            Grid.SetRow(foot, 2);
            root.Children.Add(foot);

            return root;
        }

        TextBlock GroupTitle(string text)
        {
            TextBlock t = UiKit.Text(text, Theme.FsHint, "muted", true);
            t.Margin = new Thickness(0, 14, 0, 6);
            return t;
        }

        Border Row(string title, string desc, FrameworkElement right, bool first = false)
        {
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            StackPanel text = new StackPanel();
            text.Children.Add(UiKit.Text(title, Theme.FsBody, "text2"));
            if (!string.IsNullOrEmpty(desc))
            {
                TextBlock d = UiKit.Text(desc, Theme.FsHint, "muted", false, true);
                d.Margin = new Thickness(0, 3, 0, 0);
                text.Children.Add(d);
            }
            Grid.SetColumn(text, 0);
            g.Children.Add(text);
            if (right != null)
            {
                right.VerticalAlignment = VerticalAlignment.Center;
                right.Margin = new Thickness(12, 0, 0, 0);
                Grid.SetColumn(right, 1);
                g.Children.Add(right);
            }
            Border b = new Border();
            b.BorderBrush = Theme.Brush("divider");
            b.BorderThickness = new Thickness(0, first ? 0 : 1, 0, 0);
            b.Padding = new Thickness(0, 10, 0, 10);
            b.Child = g;
            return b;
        }

        Border RowChip(string title, string value, string tone)
        {
            return Row(title, null, UiKit.Chip(value, tone), true);
        }

        Border RowSwitch(string title, string desc, string key, bool fallback)
        {
            bool on = NewLanVncViewer.ViewerSettings.ReadFlag(key, fallback);
            Border sw = UiKit.Switch(on, delegate(bool v)
            {
                NewLanVncViewer.ViewerSettings.WriteValue(key, v ? "1" : "0");
            });
            return Row(title, desc, sw);
        }

        Border RowSwitch2(string title, string desc, bool on, Action<bool> onChange)
        {
            return Row(title, desc, UiKit.Switch(on, onChange));
        }

        /// <summary>按小时数选中下拉项（0=不限期，非预设值落到"自定义…"）。</summary>
        void SelectLifetime(ComboBox box, int hours)
        {
            int idx = hours == 24 ? 0 : hours == 72 ? 1 : hours == 168 ? 2 : hours == 0 ? 3 : 4;
            lifetimeUi = true;
            try { if (box.SelectedIndex != idx) box.SelectedIndex = idx; }
            finally { lifetimeUi = false; }
        }

        Border RowLifetime()
        {
            lifeCombo = new ComboBox();
            lifeCombo.Width = 120;
            lifeCombo.Height = Theme.HMd;
            lifeCombo.Items.Add("1 天");
            lifeCombo.Items.Add("3 天");
            lifeCombo.Items.Add("7 天");
            lifeCombo.Items.Add("不限期");
            lifeCombo.Items.Add("自定义…");
            int hours = ReadLifetimeHours();
            lifetimeUi = true;
            lifeCombo.SelectedIndex = hours == 24 ? 0 : hours == 72 ? 1 : hours == 168 ? 2 : hours == 0 ? 3 : 4;
            lifetimeUi = false;
            lifeCombo.SelectionChanged += delegate
            {
                if (lifetimeUi) return;
                int idx = lifeCombo.SelectedIndex;
                if (idx == 4)
                {
                    // 「自定义…」：弹输入框（小时）。取消则退回原来的选项。
                    string cur = NewLanVncViewer.ViewerSettings.ReadValue(LifetimeKey);
                    int curHours;
                    if (!int.TryParse(cur, out curHours) || curHours < 0) curHours = 168;
                    string input = NewLanVncViewer.PromptDialog.Ask(this, "自定义协助有效期",
                        "小时（1–8760；留空或 0 表示不限期）", curHours.ToString());
                    int h;
                    if (input == null || !int.TryParse(input.Trim(), out h) || h < 0 || h > 8760)
                    {
                        SelectLifetime(lifeCombo, curHours);
                        return;
                    }
                    NewLanVncViewer.ViewerSettings.WriteValue(LifetimeKey, h.ToString());
                    SelectLifetime(lifeCombo, h);
                    return;
                }
                int newHours = idx == 0 ? 24 : idx == 1 ? 72 : idx == 2 ? 168 : 0;
                NewLanVncViewer.ViewerSettings.WriteValue(LifetimeKey, newHours.ToString());
            };
            return Row("协助有效期", "仅服务模式，下次启动协助时生效", lifeCombo);
        }

        Border RowQuality()
        {
            qualityCombo = new ComboBox();
            qualityCombo.Width = 120;
            qualityCombo.Height = Theme.HMd;
            qualityCombo.Items.Add("高清（无损）");
            qualityCombo.Items.Add("流畅");
            string v = NewLanVncViewer.ViewerSettings.ReadValue("quality");
            qualityCombo.SelectedIndex = string.Equals(v, "medium", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            qualityCombo.SelectionChanged += delegate
            {
                NewLanVncViewer.ViewerSettings.WriteValue("quality",
                    qualityCombo.SelectedIndex == 1 ? "medium" : "lossless");
            };
            return Row("默认画质", "连接后可在「更多」菜单里切换", qualityCombo);
        }

        Border RowTheme()
        {
            themeCombo = new ComboBox();
            themeCombo.Width = 120;
            themeCombo.Height = Theme.HMd;
            themeCombo.Items.Add("跟随系统");
            themeCombo.Items.Add("浅色");
            themeCombo.Items.Add("深色");
            ThemeKind pref = Theme.Preference;
            themeCombo.SelectedIndex = pref == ThemeKind.Light ? 1 : pref == ThemeKind.Dark ? 2 : 0;
            themeCombo.SelectionChanged += delegate
            {
                Theme.Set(themeCombo.SelectedIndex == 1 ? ThemeKind.Light
                    : themeCombo.SelectedIndex == 2 ? ThemeKind.Dark : ThemeKind.System);
            };
            return Row("主题", "全软件统一（工作台 / 远程控制窗 / 设置 / 聊天窗）", themeCombo);
        }

        Border RowButton(string title, string desc, string buttonText, Action onClick)
        {
            Button b = UiKit.Button(buttonText, BtnKind.Normal, BtnSize.Sm);
            if (onClick != null) b.Click += delegate { onClick(); };
            else b.IsEnabled = false;
            return Row(title, desc, b);
        }

        Border RowAddresses()
        {
            // 地址+网卡名放在说明下方整行显示，避免右列被长网卡名挤爆；也不再限制 4 条。
            StackPanel list = new StackPanel();
            try
            {
                List<IpInfo> ips = NetInfo.ListIpv4();
                foreach (IpInfo ip in ips)
                {
                    StackPanel row = new StackPanel();
                    row.Orientation = Orientation.Horizontal;
                    TextBlock a = UiKit.Text(ip.Ip, Theme.FsSub, "text2");
                    a.FontFamily = Theme.Mono;
                    row.Children.Add(a);
                    TextBlock nic = UiKit.Text("  " + ip.Name, Theme.FsHint, "muted");
                    row.Children.Add(nic);
                    list.Children.Add(row);
                }
            }
            catch (Exception) { }
            if (list.Children.Count == 0) list.Children.Add(UiKit.Text("未检测到局域网地址", Theme.FsSub, "muted"));
            StackPanel body = new StackPanel();
            TextBlock hint = UiKit.Text("主地址连不上时，让对方试这些", Theme.FsHint, "muted", false, true);
            hint.Margin = new Thickness(0, 0, 0, 4);
            body.Children.Add(hint);
            body.Children.Add(list);
            Border b = new Border();
            b.BorderBrush = Theme.Brush("divider");
            b.BorderThickness = new Thickness(0, 1, 0, 0);
            b.Padding = new Thickness(0, 10, 0, 10);
            b.Child = body;
            return b;
        }

        Border RowVersion()
        {
            string ver = "7.0.0";
            try { ver = typeof(SettingsWindow).Assembly.GetName().Version.ToString(3); } catch (Exception) { }
            return Row("SpanScreen 跨屏", "单文件，无需安装 · v" + ver, null);
        }

        Border RowUninstall()
        {
            Button b = UiKit.Button("卸载服务", BtnKind.Danger, BtnSize.Sm);
            b.Click += delegate
            {
                if (!UiKit.Confirm(this, "卸载服务",
                        "卸载会移除系统服务并停止协助，但保留证书和数据目录。确定吗？",
                        "卸载", true, "取消", false, 440))
                    return;
                string error;
                int exitCode;
                Elevation.Result r = Elevation.RunSelfAndWait(
                    Elevation.Role.UninstallService, 120000, out exitCode, out error);
                if (r == Elevation.Result.Cancelled)
                    MessageBox.Show(this, "已取消管理员授权，服务未卸载。", "卸载服务");
                else if (r == Elevation.Result.Failed)
                    MessageBox.Show(this, "无法启动卸载：" + error, "卸载服务");
                else if (exitCode == -1)
                    MessageBox.Show(this, "卸载超时，请稍后在服务管理器里确认。", "卸载服务");
                else if (exitCode != 0)
                    MessageBox.Show(this, "卸载未完成（退出码 " + exitCode + "），请查看服务日志。", "卸载服务");
                else
                    MessageBox.Show(this, "服务已卸载。", "卸载服务");
            };
            return Row("卸载服务", "移除系统服务；证书保留，重装后指纹不变", b);
        }
    }
}
