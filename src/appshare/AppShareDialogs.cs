using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NewLanVnc.AppShare
{
    /// <summary>
    /// 宿主（A 端）应用共享配置对话框：
    /// 勾选要临时出借给同事的单个或多个应用进程（如 WorkBuddy），并提供一键打开 MCP 接入指引。
    /// </summary>
    internal static class AppShareHostDialog
    {
        public static bool Show(Window owner)
        {
            bool saved = false;
            Window dlg = UiKit.DialogShell("应用共享设置（出借单个应用 / AI）", 520, 500);
            dlg.Owner = owner;

            Grid root = new Grid();
            root.Margin = new Thickness(18, 14, 18, 14);
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            StackPanel top = new StackPanel();
            top.Children.Add(UiKit.Text("仅共享勾选的应用窗口，绝不暴露本机桌面与其他程序。", Theme.FsSub, "muted", false, true));
            CheckBox chkAllow = new CheckBox();
            chkAllow.Content = "允许已连接的同事借用下面勾选的应用（每次连入仍会弹窗由你确认）";
            chkAllow.IsChecked = AppShareConsent.Allow;
            chkAllow.Foreground = Theme.Brush("text");
            chkAllow.FontSize = Theme.FsBody;
            chkAllow.Margin = new Thickness(0, 10, 0, 8);
            top.Children.Add(chkAllow);
            Grid.SetRow(top, 0);
            root.Children.Add(top);

            Grid listHead = new Grid();
            listHead.Margin = new Thickness(0, 2, 0, 6);
            listHead.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            listHead.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBlock lh = UiKit.Text("选择要共享的运行中应用（建议勾选 WorkBuddy 等 AI 软件）", Theme.FsHint, "muted");
            lh.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(lh, 0);
            listHead.Children.Add(lh);
            Button btnRefresh = UiKit.Button("刷新列表", BtnKind.Ghost, BtnSize.Sm);
            Grid.SetColumn(btnRefresh, 1);
            listHead.Children.Add(btnRefresh);
            Grid.SetRow(listHead, 1);
            root.Children.Add(listHead);

            Border listBox = new Border();
            listBox.Background = Theme.Brush("surface2");
            listBox.BorderBrush = Theme.Brush("border");
            listBox.BorderThickness = new Thickness(1);
            listBox.CornerRadius = new CornerRadius(Theme.RBtn);
            listBox.Padding = new Thickness(10, 8, 10, 8);
            ScrollViewer sv = new ScrollViewer();
            sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            StackPanel appListPanel = new StackPanel();
            sv.Content = appListPanel;
            listBox.Child = sv;
            Grid.SetRow(listBox, 2);
            root.Children.Add(listBox);

            List<CheckBox> boxes = new List<CheckBox>();
            Action populate = delegate
            {
                appListPanel.Children.Clear();
                boxes.Clear();
                List<AppShareTargetEntry> savedTargets = AppShareConsent.ReadTargetEntries();
                List<string> savedProcs = AppShareConsent.ReadAllowedProcesses();
                List<ShareableAppInfo> apps = AppShareConsent.EnumShareableApps();
                if (apps.Count == 0)
                {
                    appListPanel.Children.Add(UiKit.Text("未检测到可共享的可见窗口，请先打开目标软件再点刷新。",
                        Theme.FsSub, "muted", false, true));
                    return;
                }
                for (int i = 0; i < apps.Count; i++)
                {
                    ShareableAppInfo app = apps[i];
                    bool preChecked = false;
                    if (savedTargets.Count > 0)
                    {
                        for (int j = 0; j < savedTargets.Count; j++)
                        {
                            if (savedTargets[j].Hwnd == app.Hwnd && savedTargets[j].Pid == app.Pid &&
                                string.Equals(savedTargets[j].ProcessName, app.ProcessName, StringComparison.OrdinalIgnoreCase))
                            { preChecked = true; break; }
                        }
                    }
                    else
                    {
                        for (int j = 0; j < savedProcs.Count; j++)
                        {
                            if (string.Equals(app.ProcessName, savedProcs[j], StringComparison.OrdinalIgnoreCase))
                            { preChecked = true; break; }
                        }
                    }
                    CheckBox cb = new CheckBox();
                    cb.Tag = app;
                    cb.IsChecked = preChecked;
                    cb.Foreground = Theme.Brush("text");
                    cb.FontSize = Theme.FsSub;
                    cb.Margin = new Thickness(0, 4, 0, 4);
                    cb.Content = string.Format("{0}  [{1}]",
                        app.Title.Length > 42 ? app.Title.Substring(0, 42) + "…" : app.Title,
                        app.ProcessName);
                    appListPanel.Children.Add(cb);
                    boxes.Add(cb);
                }
            };
            btnRefresh.Click += delegate { populate(); };
            populate();

            // 零侵入内置 CLI + 可选高级 MCP 说明卡片
            Border mcpBar = new Border();
            mcpBar.Background = Theme.Brush("surface2");
            mcpBar.BorderBrush = Theme.Brush("border");
            mcpBar.BorderThickness = new Thickness(1);
            mcpBar.CornerRadius = new CornerRadius(Theme.RBtn);
            mcpBar.Padding = new Thickness(10, 8, 10, 8);
            mcpBar.Margin = new Thickness(0, 10, 0, 10);
            Grid mg = new Grid();
            mg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            mg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            StackPanel mt = new StackPanel();
            mt.Children.Add(UiKit.Text("工具内置于本程序 CLI，任意 AI 免配置直接调用（零侵入）", Theme.FsSub, "text", true));
            mt.Children.Add(UiKit.Text("不改写 WorkBuddy/Cursor 等外部配置文件；借用方点「复制协同提示词」贴给任意 AI 即可。", Theme.FsHint, "muted", false, true));
            Grid.SetColumn(mt, 0);
            mg.Children.Add(mt);
            Button btnMcp = UiKit.Button("CLI / MCP 说明…", BtnKind.Normal, BtnSize.Sm);
            btnMcp.Margin = new Thickness(8, 0, 0, 0);
            btnMcp.VerticalAlignment = VerticalAlignment.Center;
            btnMcp.Click += delegate { AppShareMcpConfigDialog.Show(dlg); };
            Grid.SetColumn(btnMcp, 1);
            mg.Children.Add(btnMcp);
            mcpBar.Child = mg;
            Grid.SetRow(mcpBar, 3);
            root.Children.Add(mcpBar);

            Button cancel = UiKit.Button("取消", BtnKind.Normal, BtnSize.Md);
            Button ok = UiKit.Button("保存设置", BtnKind.Primary, BtnSize.Md);
            cancel.Width = 96; ok.Width = 96;
            cancel.IsCancel = true;
            cancel.Click += delegate { dlg.DialogResult = false; };
            ok.Click += delegate
            {
                List<string> procs = new List<string>();
                List<ulong> hwnds = new List<ulong>();
                List<AppShareTargetEntry> targets = new List<AppShareTargetEntry>();
                for (int i = 0; i < boxes.Count; i++)
                {
                    if (boxes[i].IsChecked == true && boxes[i].Tag is ShareableAppInfo)
                    {
                        ShareableAppInfo info = (ShareableAppInfo)boxes[i].Tag;
                        if (!string.IsNullOrEmpty(info.ProcessName) && !procs.Contains(info.ProcessName))
                            procs.Add(info.ProcessName);
                        if (info.Hwnd != 0 && !hwnds.Contains(info.Hwnd))
                            hwnds.Add(info.Hwnd);
                        if (info.Hwnd != 0 && info.Pid != 0 && !string.IsNullOrEmpty(info.ProcessName))
                        {
                            AppShareTargetEntry te = new AppShareTargetEntry();
                            te.Hwnd = info.Hwnd;
                            te.Pid = info.Pid;
                            te.ProcessName = info.ProcessName;
                            targets.Add(te);
                        }
                    }
                }
                bool allow = chkAllow.IsChecked == true;
                if (allow && targets.Count == 0)
                {
                    MessageBox.Show(dlg, "请至少勾选一个要共享的应用窗口。", "应用共享");
                    return;
                }
                AppShareConsent.SaveConfig(allow, procs, hwnds, targets);
                saved = true;
                dlg.DialogResult = true;
            };
            StackPanel btns = UiKit.ButtonRow(cancel, ok);
            btns.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetRow(btns, 4);
            root.Children.Add(btns);

            dlg.Content = root;
            dlg.ShowDialog();
            return saved;
        }
    }

    /// <summary>
    /// 标准 MCP 接入指引 + 动态提示词一键复制窗口（不侵入特定 AI 软件目录，升级自动生效）。
    /// </summary>
    internal static class AppShareMcpConfigDialog
    {
        public static void Show(Window owner)
        {
            Window dlg = UiKit.DialogShell("AI 协同说明（内置零配置 CLI + 高级 MCP）", 600, 580);
            dlg.Owner = owner;

            string exePath = "";
            try { exePath = Process.GetCurrentProcess().MainModule.FileName; } catch (Exception) { }
            string httpUrl = AppSharePromptBuilder.BuildHttpUrl(AppShareProtocol.DefaultMcpPort);
            string curTok = AppShareMcpTokenStore.TryLoad(AppShareProtocol.DefaultMcpPort);
            string httpJson = AppSharePromptBuilder.BuildHttpMcpJson(AppShareProtocol.DefaultMcpPort, curTok);
            string stdioJson = AppSharePromptBuilder.BuildStdioMcpJson(exePath);
            string samplePrompt = AppSharePromptBuilder.BuildSessionPrompt(
                "借用方电脑",
                new AppSharePermissions { WorkDir = AppSharePermissions.DefaultWorkDir() },
                exePath);

            Grid root = new Grid();
            root.Margin = new Thickness(18, 14, 18, 14);
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            ScrollViewer sv = new ScrollViewer();
            sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            StackPanel col = new StackPanel();

            col.Children.Add(UiKit.Text(
                "【推荐 · 零侵入免配置】全部协作工具与帮助文档均内置于 SpanScreen.exe --peer 子命令中，\r\n" +
                "无需给 WorkBuddy / CodeBuddy / TRAE / Cursor / Claude 等任何 AI 软件写入 mcp.json 或 SKILL.md，升级即全员同步生效。\r\n" +
                "借用方连接后点击顶部「复制协同提示词」粘贴进任意 AI 对话，AI 即可直接通过命令行调用并回传文件。",
                Theme.FsSub, "muted", false, true));

            col.Children.Add(Section("方式一（默认推荐）：最新实时协同提示词（借用方悬浮条可一键复制实时版）",
                samplePrompt, "复制提示词", delegate { Copy(samplePrompt, dlg); }, null, null));

            col.Children.Add(Section("高级可选（仅无命令行能力的纯聊天 AI 需要）：标准 Stdio MCP 配置",
                stdioJson, "复制 Stdio JSON", delegate { Copy(stdioJson, dlg); }, null, null));

            col.Children.Add(Section("高级可选：本机 HTTP MCP（已启用随机 Bearer 鉴权，重启协助后会刷新令牌）",
                httpJson, "复制 JSON", delegate { Copy(httpJson, dlg); },
                "复制地址", delegate { Copy(httpUrl, dlg); }));

            sv.Content = col;
            Grid.SetRow(sv, 0);
            root.Children.Add(sv);

            Button close = UiKit.Button("完成", BtnKind.Primary, BtnSize.Md);
            close.Width = 96;
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.Margin = new Thickness(0, 12, 0, 0);
            close.IsCancel = true;
            close.Click += delegate { dlg.DialogResult = true; };
            Grid.SetRow(close, 1);
            root.Children.Add(close);

            dlg.Content = root;
            dlg.ShowDialog();
        }

        static UIElement Section(string title, string code, string btn1Text, Action btn1Act,
            string btn2Text, Action btn2Act)
        {
            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(0, 12, 0, 0);
            Grid head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBlock t = UiKit.Text(title, Theme.FsSub, "text", true);
            t.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(t, 0);
            head.Children.Add(t);

            StackPanel actions = new StackPanel();
            actions.Orientation = Orientation.Horizontal;
            Button b1 = UiKit.Button(btn1Text, BtnKind.Normal, BtnSize.Sm);
            b1.Click += delegate { if (btn1Act != null) btn1Act(); };
            actions.Children.Add(b1);
            if (!string.IsNullOrEmpty(btn2Text))
            {
                Button b2 = UiKit.Button(btn2Text, BtnKind.Ghost, BtnSize.Sm);
                b2.Margin = new Thickness(6, 0, 0, 0);
                b2.Click += delegate { if (btn2Act != null) btn2Act(); };
                actions.Children.Add(b2);
            }
            Grid.SetColumn(actions, 1);
            head.Children.Add(actions);
            sp.Children.Add(head);

            TextBox box = UiKit.Input(true, double.NaN);
            box.IsReadOnly = true;
            box.AcceptsReturn = true;
            box.TextWrapping = TextWrapping.Wrap;
            box.FontFamily = Theme.Mono;
            box.FontSize = 12;
            box.Padding = new Thickness(10, 8, 10, 8);
            box.Margin = new Thickness(0, 5, 0, 0);
            box.MaxHeight = 135;
            box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            box.Text = code;
            sp.Children.Add(box);
            return sp;
        }

        static void Copy(string text, Window owner)
        {
            try
            {
                Clipboard.SetText(text ?? "");
                MessageBox.Show(owner, "已复制到剪贴板。", "MCP 配置");
            }
            catch (Exception) { }
        }
    }

    /// <summary>
    /// 借用方（B 端）权限与工作目录设置弹窗（保守默认：严格限定单个目录、高危确认、禁命令）。
    /// </summary>
    internal static class AppShareBorrowerOptionsDialog
    {
        public static bool Show(Window owner, AppSharePermissions perms)
        {
            if (perms == null) return false;
            Window dlg = UiKit.DialogShell("应用共享权限设置（保护本机安全）", 500, 390);
            dlg.Owner = owner;

            StackPanel col = new StackPanel();
            col.Margin = new Thickness(18, 14, 18, 14);

            col.Children.Add(UiKit.Text("限定对端 AI 在本机可访问的单一工作目录（严格防目录穿越，且受本机终端加密/安全软件原样约束）：",
                Theme.FsSub, "muted", false, true));

            Grid dirRow = new Grid();
            dirRow.Margin = new Thickness(0, 8, 0, 12);
            dirRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            dirRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBox dirBox = UiKit.Input(true, Theme.HMd);
            dirBox.Text = string.IsNullOrEmpty(perms.WorkDir) ? AppSharePermissions.DefaultWorkDir() : perms.WorkDir;
            Grid.SetColumn(dirBox, 0);
            dirRow.Children.Add(dirBox);
            Button browse = UiKit.Button("选择目录…", BtnKind.Normal, BtnSize.Md);
            browse.Margin = new Thickness(8, 0, 0, 0);
            browse.Click += delegate
            {
                using (System.Windows.Forms.FolderBrowserDialog fbd = new System.Windows.Forms.FolderBrowserDialog())
                {
                    fbd.Description = "选择允许对端 AI 读写的唯一协作工作目录";
                    if (Directory.Exists(dirBox.Text)) fbd.SelectedPath = dirBox.Text;
                    if (fbd.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrEmpty(fbd.SelectedPath))
                        dirBox.Text = fbd.SelectedPath;
                }
            };
            Grid.SetColumn(browse, 1);
            dirRow.Children.Add(browse);
            col.Children.Add(dirRow);

            CheckBox chkFs = MakeChk("允许 AI 读写上述工作目录内的文件", perms.AllowFs);
            CheckBox chkGui = MakeChk("允许 AI 查看本机屏幕并操作本机软件（截图 / UI 控件树 / 键鼠）", perms.AllowGui);
            CheckBox chkExec = MakeChk("允许 AI 打开目录内文档或本地程序（高危，默认关闭，禁用 PowerShell/CMD）", perms.AllowExec);
            CheckBox chkConfirm = MakeChk("高危动作（删文件 / 覆盖已有文件 / 启动程序）需本机弹窗确认", perms.ConfirmHighRisk);

            col.Children.Add(chkFs);
            col.Children.Add(chkGui);
            col.Children.Add(chkExec);
            col.Children.Add(chkConfirm);

            Button cancel = UiKit.Button("取消", BtnKind.Normal, BtnSize.Md);
            Button ok = UiKit.Button("确定", BtnKind.Primary, BtnSize.Md);
            cancel.Width = 92; ok.Width = 92;
            cancel.IsCancel = true;
            cancel.Click += delegate { dlg.DialogResult = false; };
            ok.Click += delegate
            {
                string d = (dirBox.Text ?? "").Trim();
                if (chkFs.IsChecked == true && string.IsNullOrEmpty(d))
                {
                    MessageBox.Show(dlg, "请先指定一个本机协作工作目录。", "权限设置");
                    return;
                }
                perms.WorkDir = d;
                perms.AllowFs = chkFs.IsChecked == true;
                perms.AllowGui = chkGui.IsChecked == true;
                perms.AllowExec = chkExec.IsChecked == true;
                perms.ConfirmHighRisk = chkConfirm.IsChecked == true;
                dlg.DialogResult = true;
            };
            StackPanel row = UiKit.ButtonRow(cancel, ok);
            row.HorizontalAlignment = HorizontalAlignment.Right;
            row.Margin = new Thickness(0, 16, 0, 0);
            col.Children.Add(row);

            dlg.Content = col;
            return dlg.ShowDialog() == true;
        }

        static CheckBox MakeChk(string text, bool isChecked)
        {
            CheckBox c = new CheckBox();
            c.Content = text;
            c.IsChecked = isChecked;
            c.Foreground = Theme.Brush("text");
            c.FontSize = Theme.FsSub;
            c.Margin = new Thickness(0, 5, 0, 5);
            return c;
        }
    }
}
