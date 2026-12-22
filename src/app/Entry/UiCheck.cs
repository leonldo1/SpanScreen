using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace NewLanVnc.Entry
{
    /// <summary>
    /// 组件工厂运行时自检：把 UiKit 的每个控件在真实 WPF 树里建出来并强制布局一遍。
    /// 代码搭的 ControlTemplate 若有绑定/模板错误，只会在这里或运行时暴露，
    /// 所以放在命令行自检里，改样式后先跑它。
    /// </summary>
    internal static class UiCheck
    {
        internal static int Run()
        {
            try
            {
                Theme.Install();

                Grid root = new Grid();
                root.Background = Theme.Brush("bg");
                root.Width = 900;
                root.Height = 600;

                StackPanel col = new StackPanel();
                col.Margin = new Thickness(16);

                col.Children.Add(UiKit.Text("标题 18", Theme.FsTitle, "text", true));
                col.Children.Add(UiKit.Text("次要文字 12", Theme.FsSub, "muted"));
                col.Children.Add(UiKit.Separator());

                StackPanel btns = new StackPanel();
                btns.Orientation = Orientation.Horizontal;
                btns.Children.Add(UiKit.Button("主按钮", BtnKind.Primary));
                Button normal = UiKit.Button("次按钮");
                normal.Margin = new Thickness(8, 0, 0, 0);
                btns.Children.Add(normal);
                Button danger = UiKit.Button("危险", BtnKind.Danger);
                danger.Margin = new Thickness(8, 0, 0, 0);
                btns.Children.Add(danger);
                Button ghost = UiKit.Button("幽灵", BtnKind.Ghost);
                ghost.Margin = new Thickness(8, 0, 0, 0);
                btns.Children.Add(ghost);
                Button icb = UiKit.IconButton("settings", "设置");
                icb.Margin = new Thickness(8, 0, 0, 0);
                btns.Children.Add(icb);
                col.Children.Add(btns);

                StackPanel toggles = new StackPanel();
                toggles.Orientation = Orientation.Horizontal;
                toggles.Margin = new Thickness(0, 10, 0, 0);
                toggles.Children.Add(UiKit.Toggle("keyboard", "键盘", "提示", true));
                Button off = UiKit.Toggle("clipboard", "剪贴板", "提示", false);
                off.Margin = new Thickness(8, 0, 0, 0);
                toggles.Children.Add(off);
                Border sw = UiKit.Switch(true, delegate { });
                sw.Margin = new Thickness(16, 0, 0, 0);
                toggles.Children.Add(sw);
                col.Children.Add(toggles);

                StackPanel chips = new StackPanel();
                chips.Orientation = Orientation.Horizontal;
                chips.Margin = new Thickness(0, 10, 0, 0);
                chips.Children.Add(UiKit.Chip("服务模式", "green"));
                Border c2 = UiKit.Chip("临时模式", "amber");
                c2.Margin = new Thickness(6, 0, 0, 0);
                chips.Children.Add(c2);
                Border c3 = UiKit.Chip("TLS 加密", "accent");
                c3.Margin = new Thickness(6, 0, 0, 0);
                chips.Children.Add(c3);
                Border c4 = UiKit.Chip("失败", "red");
                c4.Margin = new Thickness(6, 0, 0, 0);
                chips.Children.Add(c4);
                col.Children.Add(chips);

                StackPanel inputs = new StackPanel();
                inputs.Orientation = Orientation.Horizontal;
                inputs.Margin = new Thickness(0, 10, 0, 0);
                TextBox tb = UiKit.Input(true);
                tb.Width = 180;
                tb.Text = "192.168.1.23:16000";
                inputs.Children.Add(tb);
                PasswordBox pb = UiKit.Password();
                pb.Width = 140;
                pb.Margin = new Thickness(8, 0, 0, 0);
                pb.Password = "12345678";
                inputs.Children.Add(pb);
                TextBox zbox;
                Button zminus, zplus;
                StackPanel step = UiKit.ZoomStepper(out zbox, out zminus, out zplus);
                step.Margin = new Thickness(8, 0, 0, 0);
                zbox.Text = "100%";
                inputs.Children.Add(step);
                col.Children.Add(inputs);

                Border seg = UiKit.Segmented(new string[] { "适应", "填充", "1:1" }, 0, delegate { });
                seg.HorizontalAlignment = HorizontalAlignment.Left;
                seg.Margin = new Thickness(0, 10, 0, 0);
                col.Children.Add(seg);

                Border banner = UiKit.Banner("notice", "这是一条提示：端口 16000 被占用。", "warning", "启动失败");
                banner.Margin = new Thickness(0, 10, 0, 0);
                col.Children.Add(banner);

                Border card = UiKit.Card(UiKit.Text("卡片内容", Theme.FsBody, "text"), new Thickness(14));
                card.Margin = new Thickness(0, 10, 0, 0);
                col.Children.Add(card);

                StackPanel row = UiKit.ButtonRow(UiKit.Button("取消"), UiKit.Button("确定", BtnKind.Primary));
                row.HorizontalAlignment = HorizontalAlignment.Left;
                row.Margin = new Thickness(0, 10, 0, 0);
                col.Children.Add(row);

                root.Children.Add(col);

                Canvas overlay = new Canvas();
                root.Children.Add(overlay);
                UiKit.Toast toast = new UiKit.Toast(overlay);
                toast.Show("已复制");

                UiKit.Menu menu = new UiKit.Menu(overlay);
                menu.AddTitle("菜单");
                menu.AddItem("fullscreen", "全屏", delegate { });
                menu.AddItem("refresh", "刷新画面", delegate { }, false, false, "纠正残留");
                menu.AddSeparator();
                menu.AddItem("trash", "删除", delegate { }, true);
                menu.AddSegmented(new string[] { "高清", "流畅" }, 0, delegate { });

                // 强制布局：模板/绑定错误会在这里抛出。
                root.Measure(new Size(900, 600));
                root.Arrange(new Rect(0, 0, 900, 600));
                root.UpdateLayout();

                // 浅色 + 深色都过一遍（深色要重建画刷）。
                // UI-15: 仅在内存切换，绝不写入 HKCU 注册表污染用户主题偏好。
                Theme.SetInMemory(ThemeKind.Dark);
                root.Measure(new Size(900, 600));
                root.Arrange(new Rect(0, 0, 900, 600));
                root.UpdateLayout();
                Theme.SetInMemory(ThemeKind.Light);
                root.Measure(new Size(900, 600));
                root.Arrange(new Rect(0, 0, 900, 600));
                root.UpdateLayout();
                // UI-09: 验证 Theme.TokenForArgb 支持浅→深、深→浅双向反查（UiKit.Rethemize 不再单向锁死）。
                Theme.SetInMemory(ThemeKind.Dark);
                Color darkBg = Theme.ColorOf("bg");
                uint darkBgArgb = (uint)((darkBg.A << 24) | (darkBg.R << 16) | (darkBg.G << 8) | darkBg.B);
                Theme.SetInMemory(ThemeKind.Light);
                string backToken = Theme.TokenForArgb(darkBgArgb);
                if (backToken != "bg")
                {
                    Write("UI_CHECK_FAIL dark-to-light rethemize lookup returned " + (backToken ?? "<null>"));
                    return 1;
                }
                Theme.RestoreFromPreference();

                Write("UI_CHECK_OK icons=" + CountIcons());
                return 0;
            }
            catch (Exception e)
            {
                Write("UI_CHECK_FAIL " + e);
                return 1;
            }
            finally
            {
                try { Theme.RestoreFromPreference(); } catch (Exception) { }
            }
        }

        /// <summary>工作台离屏构造 + 强制布局（不显示窗口）：抓构造期异常与主题重建问题。</summary>
        internal static int RunWorkbench()
        {
            try
            {
                Theme.Install();
                WorkbenchWindow w = new WorkbenchWindow();
                w.Measure(new Size(1040, 660));
                w.Arrange(new Rect(0, 0, 1040, 660));
                w.UpdateLayout();

                // 端口错误必须内联显示在地址框下方，而不是只写状态栏。
                if (!w.DebugPortErrorInline())
                {
                    Write("WB_CHECK_FAIL port error not inline");
                    return 1;
                }

                // 720 / 660 / 600 三档：头部、设备区、状栏都必须在，设备区可滚动到达。
                foreach (double h in new double[] { 720, 660, 600 })
                {
                    if (!w.DebugLayoutAt(1040, h))
                    {
                        Write("WB_CHECK_FAIL layout at h=" + h);
                        return 1;
                    }
                }

                // 设备卡状态语义：连接/切换到窗口/重试，蓝=会话、绿=在线、灰=离线。
                bool oldNoThumb = NewLanVncViewer.HostCard.DebugNoThumb;
                NewLanVncViewer.HostCard.DebugNoThumb = true;
                try
                {
                    NewLanVncViewer.HostEntry he = new NewLanVncViewer.HostEntry();
                    he.Address = "10.1.2.3:16000";
                    NewLanVncViewer.HostCard hc = new NewLanVncViewer.HostCard(he);
                    if (hc.DebugActionText != "连接" || hc.IsOnline)
                    {
                        Write("WB_CHECK_FAIL card idle action=" + hc.DebugActionText);
                        return 1;
                    }
                    hc.SetState(NewLanVncViewer.HostCardState.Connected);
                    if (hc.DebugActionText != "切换到窗口" || !hc.IsOnline)
                    {
                        Write("WB_CHECK_FAIL card connected action=" + hc.DebugActionText);
                        return 1;
                    }
                    hc.SetState(NewLanVncViewer.HostCardState.Failed);
                    if (hc.DebugActionText != "重试") { Write("WB_CHECK_FAIL card retry"); return 1; }
                    hc.SetState(NewLanVncViewer.HostCardState.Idle);
                    hc.SetReachable(true, false);
                    if (!hc.IsOnline) { Write("WB_CHECK_FAIL card online"); return 1; }
                    hc.SetReachable(false, false);
                    if (hc.IsOnline) { Write("WB_CHECK_FAIL card offline"); return 1; }
                }
                finally { NewLanVncViewer.HostCard.DebugNoThumb = oldNoThumb; }

                // 设备筛选：3 台里 1 台会话、1 台在线、1 台离线。
                List<NewLanVncViewer.HostEntry> hs = new List<NewLanVncViewer.HostEntry>();
                for (int i = 1; i <= 3; i++)
                {
                    NewLanVncViewer.HostEntry e = new NewLanVncViewer.HostEntry();
                    e.Address = "10.1.2." + i + ":16000";
                    hs.Add(e);
                }
                w.DebugUseHosts(hs);
                w.DebugSetCardState(0, NewLanVncViewer.HostCardState.Connected);
                w.DebugSetCardReachable(1, true);
                w.DebugSetCardReachable(2, false);
                w.DebugSetFilter(0);
                if (w.DebugVisibleHosts != 3) { Write("WB_CHECK_FAIL filter all=" + w.DebugVisibleHosts); return 1; }
                w.DebugSetFilter(1);
                if (w.DebugVisibleHosts != 2) { Write("WB_CHECK_FAIL filter online=" + w.DebugVisibleHosts); return 1; }
                w.DebugSetFilter(2);
                if (w.DebugVisibleHosts != 1) { Write("WB_CHECK_FAIL filter offline=" + w.DebugVisibleHosts); return 1; }
                w.DebugSetFilter(0);

                // 单选：选中新卡片时上一张必须取消。
                w.DebugSelectCard(0);
                w.DebugSelectCard(1);
                if (!w.DebugCardSelected(1) || w.DebugCardSelected(0))
                {
                    Write("WB_CHECK_FAIL card selection not exclusive");
                    return 1;
                }

                // 空状态：设备列表为空时必须给引导，而不是一片空白。
                w.DebugUseHosts(new List<NewLanVncViewer.HostEntry>());
                w.UpdateLayout();
                if (w.DebugHostCardCount != 0 || !w.DebugEmptyVisible)
                {
                    Write("WB_CHECK_FAIL empty state cards=" + w.DebugHostCardCount
                        + " visible=" + w.DebugEmptyVisible);
                    return 1;
                }
                if (!w.DebugCopyInvalidPasswordBlocked())
                {
                    Write("WB_CHECK_FAIL invalid password copy was not blocked");
                    return 1;
                }

                // UI-15: 仅在内存切换，绝不写入 HKCU 注册表污染用户主题偏好。
                Theme.SetInMemory(ThemeKind.Dark);
                w.Measure(new Size(1040, 660));
                w.Arrange(new Rect(0, 0, 1040, 660));
                w.UpdateLayout();
                Theme.SetInMemory(ThemeKind.Light);
                w.Measure(new Size(900, 600));
                w.Arrange(new Rect(0, 0, 900, 600));
                w.UpdateLayout();
                Theme.RestoreFromPreference();
                Write("WB_CHECK_OK");
                return 0;
            }
            catch (Exception e)
            {
                Write("WB_CHECK_FAIL " + e);
                return 1;
            }
            finally
            {
                try { Theme.RestoreFromPreference(); } catch (Exception) { }
            }
        }

        /// <summary>
        /// 远程控制窗运行时验证：起本机回环引擎 → 真连一次 → 开远程控制窗 → 跑 1.5 秒消息循环 → 关闭。
        /// 覆盖新工具栏/悬浮胶囊/顶部消息区的构造与刷新（这些只在真实会话里才会跑）。
        /// </summary>
        internal static int RunViewer()
        {
            return RunViewerCore(null, true);
        }

        /// <summary>
        /// 副屏区域对话框：真实打开一次、截一张图再关闭。
        /// 主要用于核对可视化选区在浅/深色下的布局（拖动逻辑走同一套坐标换算）。
        /// </summary>
        internal static int RunSubscreenShot(string outDir)
        {
            try
            {
                Theme.Install();
                Theme.SetInMemory(Environment.GetEnvironmentVariable("NLV_DOC_DARK") == "1"
                    ? ThemeKind.Dark : ThemeKind.Light);
                if (string.IsNullOrEmpty(outDir))
                    outDir = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "NewLanVNC", "subscreen");
                System.IO.Directory.CreateDirectory(outDir);

                DispatcherTimer t = new DispatcherTimer();
                t.Interval = TimeSpan.FromMilliseconds(500);
                t.Tick += delegate
                {
                    t.Stop();
                    Window w = NewLanVncViewer.SubscreenDialog.DebugLastWindow;
                    if (w == null)
                    {
                        Write("SUB_CHECK_FAIL no dialog");
                        return;
                    }
                    try
                    {
                        w.UpdateLayout();
                        FrameworkElement root = w.Content as FrameworkElement;
                        SaveShot(root, System.IO.Path.Combine(outDir, "subscreen.png"));
                        Write("SUB_CHECK_OK win=" + w.ActualWidth + "x" + w.ActualHeight
                            + " root=" + (root == null ? "-" : root.ActualWidth + "x" + root.ActualHeight)
                            + " desired=" + (root == null ? "-" : root.DesiredSize.ToString()));
                    }
                    catch (Exception e)
                    {
                        Write("SUB_CHECK_FAIL " + e);
                    }
                    finally
                    {
                        try { w.Close(); } catch (Exception) { }
                    }
                };
                t.Start();
                NewLanVncViewer.SubscreenDialog.Ask(null, 1920, 1080);
                return 0;
            }
            catch (Exception e)
            {
                Write("SUB_CHECK_FAIL " + e);
                return 1;
            }
            finally
            {
                try { Theme.RestoreFromPreference(); } catch (Exception) { }
            }
        }

        static void SaveShot(FrameworkElement root, string path)
        {
            if (root == null) return;
            double scale = 1.5;
            int w = (int)Math.Ceiling(root.ActualWidth * scale);
            int h = (int)Math.Ceiling(root.ActualHeight * scale);
            if (w <= 0 || h <= 0) return;
            RenderTargetBitmap rtb = new RenderTargetBitmap(w, h, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            rtb.Render(root);
            PngBitmapEncoder enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (System.IO.FileStream fs = System.IO.File.Create(path)) enc.Save(fs);
        }

        /// <summary>
        /// 文档截图：浅色主题下保存工具栏 / 更多菜单 / 模式菜单 + 控件坐标。
        /// 远端画面会被换成纯色底，最终文档只裁工具栏和菜单，不暴露真实桌面。
        /// </summary>
        internal static int CaptureViewerDocs(string outDir)
        {
            return RunViewerCore(outDir, false);
        }

        static int RunViewerCore(string outDir, bool selfTest)
        {
            NewLanVncViewer.HostEngine engine = new NewLanVncViewer.HostEngine();
            NewLanVncViewer.RfbClient client = null;
            NewLanVncViewer.ViewerWindow window = null;
            try
            {
                Theme.Install();
                string err;
                if (!engine.Start(out err))
                {
                    Write("VIEWER_CHECK_FAIL engine: " + err);
                    return 1;
                }
                client = NewLanVncViewer.RfbConnector.Connect(
                    "127.0.0.1", engine.Port, engine.Password, null, true);
                window = new NewLanVncViewer.ViewerWindow(client, "127.0.0.1:" + engine.Port);
                window.Show();
                // 让顶部模式横幅（副屏只读 / 扩展屏）真正建一次布局。
                window.DebugShowModeBanners();
                window.UpdateLayout();

                if (selfTest)
                {
                    // 回归：工具栏菜单必须能打开（TransformToVisual 路径），且画面中心必须能被 image 命中
                    //（chrome/menuLayer 用 Transparent 做背景会把鼠标全吃掉，这是远程"点不动"的根因）。
                    bool hitOk = window.DebugHitTestPassesToImage();
                    bool menuOk = true;
                    string menuErr = null;
                    try { window.DebugExerciseMenus(); }
                    catch (Exception me) { menuOk = false; menuErr = me.ToString(); }
                    if (!hitOk)
                    {
                        Write("VIEWER_CHECK_FAIL overlay blocks hit test");
                        return 1;
                    }
                    if (!menuOk)
                    {
                        Write("VIEWER_CHECK_FAIL menu open threw: " + menuErr);
                        return 1;
                    }
                    // 回归：窄窗收起文字、拉宽恢复文字（工具栏可滚动且不裁按钮）。
                    window.DebugApplyCompactWidth(1000);
                    window.UpdateLayout();
                    if (!window.DebugToolbarCompact())
                    {
                        Write("VIEWER_CHECK_FAIL toolbar did not compact at 1000");
                        return 1;
                    }
                    window.DebugApplyCompactWidth(1280);
                    window.UpdateLayout();
                    if (!window.DebugToolbarExpanded())
                    {
                        Write("VIEWER_CHECK_FAIL toolbar did not expand at 1280");
                        return 1;
                    }
                    // 断开确认：点「取消」必须只关对话框，不能关掉远程窗口。
                    if (!window.DebugDisconnectCancelKeepsWindow())
                    {
                        Write("VIEWER_CHECK_FAIL disconnect cancel closed window");
                        return 1;
                    }
                    // 左下三层必须纵向排列：连接信息 → 本机被查看 → 状态胶囊。
                    if (!window.DebugBottomLayersDoNotOverlap())
                    {
                        Write("VIEWER_CHECK_FAIL bottom layers overlap");
                        return 1;
                    }
                    // 工具栏展开时，左右两侧空白处不能被 topBar / toolbarScroll 拦截点击。
                    if (!window.DebugTopBarSideHitTestPassesThrough())
                    {
                        Write("VIEWER_CHECK_FAIL topBar side area blocked mouse hit-test");
                        return 1;
                    }
                    // 拖动底部左右状态胶囊松手不得误触发单击（含同步 LostMouseCapture 场景）。
                    string dragRes = window.DebugTestOverlayDragDoesNotClick();
                    if (dragRes != "OK")
                    {
                        Write("VIEWER_CHECK_FAIL overlay drag: " + dragRes);
                        return 1;
                    }
                    // 批量拖放按文件 ID 追踪：首项回执不提前解锁，末项未确认/失败不误报整批成功。
                    string batchRes = window.DebugTestBatchDropStateMachine();
                    if (batchRes != "OK")
                    {
                        Write("VIEWER_CHECK_FAIL batch drop: " + batchRes);
                        return 1;
                    }
                    // 回归 F12：新格式 b0 不剥目录，旧格式（无标记）按含根目录处理。
                    string zipNew = NewLanVncViewer.ViewerWindow.DebugPullZipName(
                        "nlv5_pull_Project_b0_1a2b3c4d.zip");
                    string zipOld = NewLanVncViewer.ViewerWindow.DebugPullZipName(
                        "nlv5_pull_Project_1a2b3c4d.zip");
                    if (zipNew != "Project|0" || zipOld != "Project|1")
                    {
                        Write("VIEWER_CHECK_FAIL pull zip parse new=" + zipNew + " old=" + zipOld);
                        return 1;
                    }
                    // 回归 F1：同批同名文件必须各自保留。
                    string uniq = NewLanVncViewer.ViewerWindow.DebugUniqueRelName(
                        "报告.xlsx", "报告.xlsx");
                    if (uniq != "报告.xlsx|报告 (1).xlsx")
                    {
                        Write("VIEWER_CHECK_FAIL unique rel=" + uniq);
                        return 1;
                    }
                }
                else
                {
                    // 出图：换成纯色底、隐藏提示/胶囊、恢复被明文禁用的按钮。
                    window.DebugPrepareDocShot();
                    window.UpdateLayout();
                    if (string.IsNullOrEmpty(outDir)) outDir = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "NewLanVNC");
                    System.IO.Directory.CreateDirectory(outDir);

                    window.DebugShowToolbarOnly();
                    window.UpdateLayout();
                    SaveWindowShot(window, outDir, "viewer-toolbar.png");
                    WriteRects(System.IO.Path.Combine(outDir, "viewer-toolbar-rects.json"),
                        window.DebugRects());

                    window.DebugShowToolbarAndMore();
                    window.UpdateLayout();
                    SaveWindowShot(window, outDir, "viewer-more.png");
                    WriteRects(System.IO.Path.Combine(outDir, "viewer-more-rects.json"),
                        window.DebugRects());

                    window.DebugShowToolbarAndMode();
                    window.UpdateLayout();
                    SaveWindowShot(window, outDir, "viewer-mode.png");
                    WriteRects(System.IO.Path.Combine(outDir, "viewer-mode-rects.json"),
                        window.DebugRects());

                    try { window.Close(); } catch (Exception) { }
                    Write("VIEWER_DOCSHOT_OK port=" + engine.Port);
                    return 0;
                }

                // 自检：跑一段消息循环，让渲染/状态刷新/亮色深色重建都真正执行。
                System.Windows.Threading.DispatcherTimer t =
                    new System.Windows.Threading.DispatcherTimer();
                t.Interval = TimeSpan.FromMilliseconds(700);
                int step = 0;
                t.Tick += delegate(object s, EventArgs e)
                {
                    step++;
                    if (step == 1) Theme.SetInMemory(ThemeKind.Dark);
                    else if (step == 2) Theme.RestoreFromPreference();
                    else
                    {
                        t.Stop();
                        // 截图前把工具栏和「更多」菜单展开，便于人工核对按钮顺序/画质入口。
                        try { window.DebugShowToolbarAndMore(); window.UpdateLayout(); }
                        catch (Exception) { }
                        // 在窗口关闭前截图：关闭后可视树虽仍可渲染，但属于脆弱路径。
                        SaveWindowShot(window);
                        // Dispatcher.Run 不会因为窗口关闭而退出，必须显式 Shutdown。
                        try { window.Close(); } catch (Exception) { }
                        System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                    }
                };
                t.Start();
                System.Windows.Threading.Dispatcher.Run();

                Write("VIEWER_CHECK_OK port=" + engine.Port);
                return 0;
            }
            catch (Exception e)
            {
                Write("VIEWER_CHECK_FAIL " + e);
                return 1;
            }
            finally
            {
                try { Theme.RestoreFromPreference(); } catch (Exception) { }
                try { if (window != null) window.Close(); } catch (Exception) { }
                try { if (client != null) client.Dispose(); } catch (Exception) { }
                try { engine.Stop(); } catch (Exception) { }
            }
        }

        /// <summary>连接信息解析自检：中文四行格式、spanscreen:// 与旧 newlanvnc:// 链接都要能解析。</summary>
        internal static int RunInviteParse()
        {
            try
            {
                string nl = Environment.NewLine;
                string human = "SpanScreen 远程协助" + nl
                    + "地址：10.0.0.7:16000" + nl
                    + "密码：ZrLRq9VK" + nl
                    + "有效期：剩余 6 天 23 小时";
                string uri = "spanscreen://connect?addr=10.0.0.7%3A16000&pw=ZrLRq9VK&exp=x";
                string legacyUri = "newlanvnc://connect?addr=10.0.0.7%3A16000&pw=ZrLRq9VK&exp=x";
                string a1, p1, e1, a2, p2, e2, a3, p3, e3;
                bool ok1 = NewLanVncViewer.InviteParser.TryParse(human, out a1, out p1, out e1);
                bool ok2 = NewLanVncViewer.InviteParser.TryParse(uri, out a2, out p2, out e2);
                bool ok3 = NewLanVncViewer.InviteParser.TryParse(legacyUri, out a3, out p3, out e3);
                // 反例：聊天正文里出现"地址：..."不能被当成连接信息（实测误弹过一次）。
                string chat = "地址：... 密码：... 有效期：链接行漏掉了**";
                string na, np, ne;
                bool noFalsePositive = !NewLanVncViewer.InviteParser.TryParse(chat, out na, out np, out ne);

                bool selfByPort = NewLanVncViewer.InviteParser.IsSelfInvite(
                    "10.0.0.30:16000", "Abcd1234",
                    new string[] { "10.0.0.30" }, new int[] { 16000 }, "OtherPw9");
                bool selfByPw = NewLanVncViewer.InviteParser.IsSelfInvite(
                    "10.0.0.30:16001", "ZrLRq9VK",
                    new string[] { "10.0.0.30" }, new int[] { 16000 }, "ZrLRq9VK");
                bool notSelfPeer = !NewLanVncViewer.InviteParser.IsSelfInvite(
                    "10.0.0.31:16000", "ZrLRq9VK",
                    new string[] { "10.0.0.30" }, new int[] { 16000 }, "ZrLRq9VK");
                bool notSelfSmoke = !NewLanVncViewer.InviteParser.IsSelfInvite(
                    "127.0.0.1:1", "Smoke123",
                    new string[] { "10.0.0.30" }, new int[] { 16000 }, "ZrLRq9VK");

                string uncNorm, qNorm, qErr;
                bool uncOk = NewLanVnc.ShellLauncher.TryNormalizeUncServerRoot("\\\\fileserver", out uncNorm)
                    && uncNorm == "\\\\fileserver"
                    && NewLanVnc.ShellLauncher.TryNormalizeUncServerRoot("\\\\fileserver\\", out uncNorm)
                    && uncNorm == "\\\\fileserver"
                    && !NewLanVnc.ShellLauncher.TryNormalizeUncServerRoot("\\\\fileserver /select,calc", out uncNorm)
                    && !NewLanVnc.ShellLauncher.TryNormalizeUncServerRoot("\\\\fileserver\\share", out uncNorm);
                bool quickFolderOk = NewLanVncViewer.QuickActionDialog.ValidateFolderTarget("\\\\fileserver", out qNorm, out qErr)
                    && qNorm == "\\\\fileserver"
                    && NewLanVncViewer.QuickActionDialog.ValidateFolderTarget("\\\\fileserver\\pub", out qNorm, out qErr)
                    && !NewLanVncViewer.QuickActionDialog.ValidateFolderTarget("/select,calc.exe", out qNorm, out qErr)
                    && !NewLanVncViewer.QuickActionDialog.ValidateFolderTarget("\\\\fileserver\"calc", out qNorm, out qErr);

                // 光标防全白自检：模拟 5x5 全白 XOR I-beam（maskOpaque=0）应转为深色主干 + 1px 白描边；
                // 正常黑白混合光标应保持原像素不变。
                byte[] xorBeam = new byte[5 * 5 * 4];
                for (int r = 1; r <= 3; r++)
                {
                    int off = (r * 5 + 2) * 4;
                    xorBeam[off] = 255; xorBeam[off + 1] = 255; xorBeam[off + 2] = 255; xorBeam[off + 3] = 0;
                }
                bool xorOk = NewLanVncViewer.RfbClient.NormalizeCursorBgra(xorBeam, 5, 5, 0)
                    && xorBeam[(2 * 5 + 2) * 4] == 20 && xorBeam[(2 * 5 + 2) * 4 + 3] == 255
                    && xorBeam[(2 * 5 + 1) * 4] == 255 && xorBeam[(2 * 5 + 1) * 4 + 3] > 0;
                byte[] normalCur = new byte[4 * 4 * 4];
                normalCur[0] = 0; normalCur[1] = 0; normalCur[2] = 0; normalCur[3] = 255;
                normalCur[4] = 255; normalCur[5] = 255; normalCur[6] = 255; normalCur[7] = 255;
                bool normalOk = NewLanVncViewer.RfbClient.NormalizeCursorBgra(normalCur, 4, 4, 2)
                    && normalCur[0] == 0 && normalCur[4] == 255 && normalCur[8 + 3] == 0;
                bool cursorOk = xorOk && normalOk;

                // UI-07 & UI-08: IPv6 邀请、前导 :/= 密码、纯符号密码、截断 URI 回退人读格式
                string ipv6Human = "地址：[2001:db8::1]:16000" + nl + "密码：:abc1234";
                string ia, ip, ie;
                bool ipv6Ok = NewLanVncViewer.InviteParser.TryParse(ipv6Human, out ia, out ip, out ie)
                    && ia == "[2001:db8::1]:16000" && ip == ":abc1234";

                string symHuman = "地址：10.0.0.8:16000" + nl + "密码：!@#$%^&*";
                string sa, sp, se;
                bool symOk = NewLanVncViewer.InviteParser.TryParse(symHuman, out sa, out sp, out se)
                    && sa == "10.0.0.8:16000" && sp == "!@#$%^&*";

                string eqHuman = "地址：2001:db8::2" + nl + "密码：=1234567";
                string ea, ep, ee;
                bool eqOk = NewLanVncViewer.InviteParser.TryParse(eqHuman, out ea, out ep, out ee)
                    && ea == "2001:db8::2" && ep == "=1234567";

                string brokenUriWithHuman = "地址：10.0.0.9:16000" + nl + "密码：Abcd1234" + nl
                    + "spanscreen://connect?addr=broken";
                string ba, bp, be;
                bool fallbackOk = NewLanVncViewer.InviteParser.TryParse(brokenUriWithHuman, out ba, out bp, out be)
                    && ba == "10.0.0.9:16000" && bp == "Abcd1234";

                string starsChat = "地址：10.0.0.9:16000" + nl + "密码：********";
                bool starsBlocked = !NewLanVncViewer.InviteParser.TryParse(starsChat, out na, out np, out ne);

                bool ok = ok1 && ok2 && ok3 && noFalsePositive
                    && ipv6Ok && symOk && eqOk && fallbackOk && starsBlocked
                    && selfByPort && selfByPw && notSelfPeer && notSelfSmoke
                    && uncOk && quickFolderOk && cursorOk
                    && a1 == "10.0.0.7:16000" && p1 == "ZrLRq9VK"
                    && a2 == "10.0.0.7:16000" && p2 == "ZrLRq9VK"
                    && a3 == "10.0.0.7:16000" && p3 == "ZrLRq9VK";
                Write(ok ? "INVITE_PARSE_OK" : ("INVITE_PARSE_FAIL human=" + ok1 + " " + a1 + "/" + p1
                    + " new=" + ok2 + " " + a2 + "/" + p2
                    + " legacy=" + ok3 + " " + a3 + "/" + p3
                    + " ipv6=" + ipv6Ok + " sym=" + symOk + " eq=" + eqOk + " fallback=" + fallbackOk + " starsBlocked=" + starsBlocked
                    + " noFalsePositive=" + noFalsePositive
                    + " self=" + selfByPort + "/" + selfByPw + "/" + notSelfPeer + "/" + notSelfSmoke
                    + " unc=" + uncOk + " quickFolder=" + quickFolderOk + " cursor=" + cursorOk));
                return ok ? 0 : 1;
            }
            catch (Exception e)
            {
                Write("INVITE_PARSE_FAIL " + e);
                return 1;
            }
        }

        /// <summary>把窗口内容离屏渲染成 PNG（验证悬浮胶囊/工具栏的最终外观）。</summary>
        static void SaveWindowShot(Window w)
        {
            SaveWindowShot(w, null, "viewer-shot.png");
        }

        static void SaveWindowShot(Window w, string dir, string fileName)
        {
            try
            {
                FrameworkElement rootEl = w.Content as FrameworkElement;
                if (rootEl == null) return;
                int width = (int)Math.Ceiling(rootEl.ActualWidth);
                int height = (int)Math.Ceiling(rootEl.ActualHeight);
                if (width <= 0 || height <= 0) return;
                System.Windows.Media.Imaging.RenderTargetBitmap rtb =
                    new System.Windows.Media.Imaging.RenderTargetBitmap(
                        width, height, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(rootEl);
                System.Windows.Media.Imaging.PngBitmapEncoder enc =
                    new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                if (string.IsNullOrEmpty(dir))
                    dir = System.IO.Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                System.IO.Directory.CreateDirectory(dir);
                using (System.IO.FileStream fs = System.IO.File.Create(
                    System.IO.Path.Combine(dir, fileName)))
                    enc.Save(fs);
            }
            catch (Exception) { }
        }

        /// <summary>文档截图：把控件坐标写成 JSON（DIP，原点为窗口内容左上角）。</summary>
        static void WriteRects(string path, Dictionary<string, double[]> rects)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.Append("{\n");
                bool first = true;
                foreach (KeyValuePair<string, double[]> kv in rects)
                {
                    if (!first) sb.Append(",\n");
                    first = false;
                    sb.Append("  \"").Append(kv.Key).Append("\": [");
                    for (int i = 0; i < 4; i++)
                    {
                        if (i > 0) sb.Append(", ");
                        sb.Append(kv.Value[i].ToString("0.##", CultureInfo.InvariantCulture));
                    }
                    sb.Append("]");
                }
                sb.Append("\n}\n");
                System.IO.File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception) { }
        }

        static int CountIcons()
        {
            int n = 0;
            string bad = Icons.VerifyAll(out n);
            return bad == null ? n : -1;
        }

        static void Write(string line)
        {
            try
            {
                string dir = System.IO.Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "uicheck.txt"), line);
            }
            catch (Exception) { }
        }
    }
}
