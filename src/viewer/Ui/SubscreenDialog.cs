using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace NewLanVncViewer
{
    internal sealed class SubscreenRegion
    {
        public int X;
        public int Y;
        public int W;
        public int H;
    }

    /// <summary>
    /// 副屏只读区域：在缩略桌面上直接框选/拖动矩形，数字框与预设实时同步。
    /// 只请求主机整块桌面上的一个矩形，不发送键鼠。
    /// </summary>
    internal static class SubscreenDialog
    {
        const double CanvasW = 520;
        const double CanvasH = 180;
        const int MinSize = 20;

        /// <summary>自检/截图用：最近一次打开的对话框（无 Application 也能取到）。</summary>
        internal static Window DebugLastWindow;

        public static SubscreenRegion Ask(Window owner, int desktopW, int desktopH)
        {
            if (desktopW <= 0 || desktopH <= 0) return null;

            Window w = NewLanVnc.UiKit.DialogShell("副屏只读区域", 580, 560);
            w.Height = double.NaN;
            w.SizeToContent = SizeToContent.Height;
            w.MinHeight = 560;
            w.Owner = owner;
            w.Foreground = NewLanVnc.Theme.Brush("text");

            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(20);
            sp.Background = NewLanVnc.Theme.Brush("bg");
            w.Content = sp;

            TextBlock intro = NewLanVnc.UiKit.Text(
                "只查看主机桌面的一块区域（通常是把虚拟显示器当第二块屏）。\n" +
                "在下方缩略图上拖动选框，或直接填坐标。此模式不发送键盘和鼠标，也不接收拖入的文件。",
                NewLanVnc.Theme.FsSub, "muted", false, true);
            intro.Margin = new Thickness(0, 0, 0, 10);
            sp.Children.Add(intro);

            sp.Children.Add(Label("布局预设"));
            ComboBox preset = new ComboBox();
            preset.Items.Add("右半屏（虚拟屏在右侧，常见）");
            preset.Items.Add("左半屏");
            preset.Items.Add("上半屏");
            preset.Items.Add("下半屏");
            preset.Items.Add("整屏（只读查看）");
            preset.Items.Add("自定义（在缩略图上拖动）");
            preset.SelectedIndex = 0;
            sp.Children.Add(preset);

            // 缩略桌面：固定画布，按比例把 desktopW×desktopH 缩进 520×180。
            double scale = Math.Min((CanvasW - 24) / desktopW, (CanvasH - 20) / desktopH);
            if (scale <= 0) scale = 0.0001;
            double dw = desktopW * scale;
            double dh = desktopH * scale;
            double ox = (CanvasW - dw) / 2;
            double oy = (CanvasH - dh) / 2;

            Border preview = new Border();
            preview.Height = CanvasH;
            preview.Margin = new Thickness(0, 8, 0, 10);
            preview.Background = NewLanVnc.Theme.Brush("surface3");
            preview.BorderBrush = NewLanVnc.Theme.Brush("border");
            preview.BorderThickness = new Thickness(1);
            preview.CornerRadius = new CornerRadius(8);
            preview.ClipToBounds = true;
            sp.Children.Add(preview);

            Canvas canvas = new Canvas();
            canvas.Width = CanvasW;
            canvas.Height = CanvasH;
            canvas.Background = Brushes.Transparent;
            preview.Child = canvas;

            Border desktop = new Border();
            desktop.Width = Math.Max(1, dw);
            desktop.Height = Math.Max(1, dh);
            desktop.Background = NewLanVnc.Theme.Brush("surface2");
            desktop.BorderBrush = NewLanVnc.Theme.Brush("borderStrong");
            desktop.BorderThickness = new Thickness(1);
            desktop.CornerRadius = new CornerRadius(3);
            desktop.IsHitTestVisible = false;
            Canvas.SetLeft(desktop, ox);
            Canvas.SetTop(desktop, oy);
            canvas.Children.Add(desktop);

            TextBlock deskLabel = NewLanVnc.UiKit.Text(
                string.Format("{0} × {1}", desktopW, desktopH),
                NewLanVnc.Theme.FsHint, "muted");
            deskLabel.IsHitTestVisible = false;
            deskLabel.HorizontalAlignment = HorizontalAlignment.Center;
            deskLabel.VerticalAlignment = VerticalAlignment.Center;
            desktop.Child = deskLabel;

            Color accent = NewLanVnc.Theme.ColorOf("accent");
            Border sel = new Border();
            sel.Background = new SolidColorBrush(Color.FromArgb(50, accent.R, accent.G, accent.B));
            sel.BorderBrush = new SolidColorBrush(accent);
            sel.BorderThickness = new Thickness(2);
            sel.CornerRadius = new CornerRadius(3);
            sel.Cursor = Cursors.SizeAll;
            sel.MinWidth = 2;
            sel.MinHeight = 2;
            canvas.Children.Add(sel);

            Border handle = new Border();
            handle.Width = 12;
            handle.Height = 12;
            handle.Background = new SolidColorBrush(accent);
            handle.CornerRadius = new CornerRadius(2);
            handle.HorizontalAlignment = HorizontalAlignment.Right;
            handle.VerticalAlignment = VerticalAlignment.Bottom;
            handle.Margin = new Thickness(0, 0, -2, -2);
            handle.Cursor = Cursors.SizeNWSE;
            handle.ToolTip = "拖动调整大小";
            sel.Child = handle;

            TextBox tx = NumberBox();
            TextBox ty = NumberBox();
            TextBox tw = NumberBox();
            TextBox th = NumberBox();

            int rx = 0, ry = 0, rw = 1, rh = 1;
            bool filling = false;

            Action<bool> applyRegion = null;
            applyRegion = delegate(bool syncBoxes)
            {
                double left = ox + rx * scale;
                double top = oy + ry * scale;
                double ww = Math.Max(1, rw * scale);
                double hh = Math.Max(1, rh * scale);
                Canvas.SetLeft(sel, left);
                Canvas.SetTop(sel, top);
                sel.Width = ww;
                sel.Height = hh;
                if (syncBoxes && !filling)
                {
                    filling = true;
                    tx.Text = rx.ToString();
                    ty.Text = ry.ToString();
                    tw.Text = rw.ToString();
                    th.Text = rh.ToString();
                    filling = false;
                }
            };

            Action<int, int, int, int> setRegion = delegate(int x, int y, int ww, int hh)
            {
                rx = Math.Max(0, Math.Min(desktopW - 1, x));
                ry = Math.Max(0, Math.Min(desktopH - 1, y));
                rw = Math.Max(1, Math.Min(desktopW - rx, ww));
                rh = Math.Max(1, Math.Min(desktopH - ry, hh));
                applyRegion(true);
            };

            Grid fields = new Grid();
            fields.Margin = new Thickness(0, 0, 0, 0);
            for (int i = 0; i < 4; i++)
                fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            AddField(fields, 0, "左上角 X", tx);
            AddField(fields, 1, "左上角 Y", ty);
            AddField(fields, 2, "宽度", tw);
            AddField(fields, 3, "高度", th);
            sp.Children.Add(fields);

            TextBlock hint = NewLanVnc.UiKit.Text(
                string.Format("主机整块桌面：{0} × {1}。坐标按像素填写，区域不能超出桌面。",
                    desktopW, desktopH),
                NewLanVnc.Theme.FsHint, "muted", false, true);
            hint.Margin = new Thickness(0, 8, 0, 0);
            sp.Children.Add(hint);

            TextBlock error = NewLanVnc.UiKit.Text("", NewLanVnc.Theme.FsHint, "redInk", false, true);
            error.Margin = new Thickness(0, 8, 0, 0);
            error.Visibility = Visibility.Collapsed;
            sp.Children.Add(error);

            Action applyPreset = delegate
            {
                if (filling) return;
                switch (preset.SelectedIndex)
                {
                    case 0: setRegion(desktopW / 2, 0, desktopW - desktopW / 2, desktopH); break;
                    case 1: setRegion(0, 0, desktopW / 2, desktopH); break;
                    case 2: setRegion(0, 0, desktopW, desktopH / 2); break;
                    case 3: setRegion(0, desktopH / 2, desktopW, desktopH - desktopH / 2); break;
                    case 4: setRegion(0, 0, desktopW, desktopH); break;
                    case 5: break;   // 自定义：保留当前区域，交给拖动/数字框
                }
            };
            preset.SelectionChanged += delegate { applyPreset(); };

            // UI-11: 实时解析并校验文本框输入；越界/非法输入立即显示错误，确认时也直接按当前框值校验，绝不静默沿用旧坐标。
            Func<int[], string> tryReadBoxes = delegate(int[] outRect)
            {
                int x, y, ww, hh;
                if (!int.TryParse((tx.Text ?? "").Trim(), out x) ||
                    !int.TryParse((ty.Text ?? "").Trim(), out y) ||
                    !int.TryParse((tw.Text ?? "").Trim(), out ww) ||
                    !int.TryParse((th.Text ?? "").Trim(), out hh))
                    return "请输入有效的整数坐标与宽高。";
                if (x < 0 || y < 0 || ww <= 0 || hh <= 0)
                    return "坐标不能为负，宽度和高度必须大于 0。";
                if ((long)x + ww > desktopW || (long)y + hh > desktopH)
                    return "区域超出主机桌面范围，请调小宽度/高度或改坐标。";
                outRect[0] = x; outRect[1] = y; outRect[2] = ww; outRect[3] = hh;
                return null;
            };

            TextChangedEventHandler boxChanged = delegate
            {
                if (filling) return;
                int[] parsed = new int[4];
                string err = tryReadBoxes(parsed);
                if (err != null)
                {
                    error.Text = err;
                    error.Visibility = Visibility.Visible;
                    return;
                }
                rx = parsed[0]; ry = parsed[1]; rw = parsed[2]; rh = parsed[3];
                filling = true;
                preset.SelectedIndex = 5;
                filling = false;
                applyRegion(false);
                error.Visibility = Visibility.Collapsed;
            };
            tx.TextChanged += boxChanged;
            ty.TextChanged += boxChanged;
            tw.TextChanged += boxChanged;
            th.TextChanged += boxChanged;

            // 拖动选区移动；右下角把手调整大小。
            bool dragging = false;
            Point dragStart = new Point();
            int startX = 0, startY = 0;
            sel.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.OriginalSource == handle) return;
                dragging = true;
                dragStart = e.GetPosition(canvas);
                startX = rx; startY = ry;
                sel.CaptureMouse();
                e.Handled = true;
            };
            sel.MouseMove += delegate(object s, MouseEventArgs e)
            {
                if (!dragging) return;
                Point p = e.GetPosition(canvas);
                int nx = startX + (int)Math.Round((p.X - dragStart.X) / scale);
                int ny = startY + (int)Math.Round((p.Y - dragStart.Y) / scale);
                nx = Math.Max(0, Math.Min(desktopW - rw, nx));
                ny = Math.Max(0, Math.Min(desktopH - rh, ny));
                rx = nx; ry = ny;
                filling = true;
                preset.SelectedIndex = 5;
                filling = false;
                applyRegion(true);
            };
            sel.MouseLeftButtonUp += delegate
            {
                dragging = false;
                try { sel.ReleaseMouseCapture(); } catch (Exception) { }
            };

            bool resizing = false;
            Point resizeStart = new Point();
            int resizeW = 0, resizeH = 0;
            handle.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                resizing = true;
                resizeStart = e.GetPosition(canvas);
                resizeW = rw; resizeH = rh;
                handle.CaptureMouse();
                e.Handled = true;
            };
            handle.MouseMove += delegate(object s, MouseEventArgs e)
            {
                if (!resizing) return;
                Point p = e.GetPosition(canvas);
                int nw = resizeW + (int)Math.Round((p.X - resizeStart.X) / scale);
                int nh = resizeH + (int)Math.Round((p.Y - resizeStart.Y) / scale);
                nw = Math.Max(MinSize, Math.Min(desktopW - rx, nw));
                nh = Math.Max(MinSize, Math.Min(desktopH - ry, nh));
                rw = nw; rh = nh;
                filling = true;
                preset.SelectedIndex = 5;
                filling = false;
                applyRegion(true);
            };
            handle.MouseLeftButtonUp += delegate
            {
                resizing = false;
                try { handle.ReleaseMouseCapture(); } catch (Exception) { }
            };

            // 点空白处重新框选。
            bool selecting = false;
            Point selectStart = new Point();
            int selX = 0, selY = 0;
            canvas.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.OriginalSource == sel || e.OriginalSource == handle) return;
                Point p = e.GetPosition(canvas);
                if (p.X < ox || p.Y < oy || p.X > ox + dw || p.Y > oy + dh) return;
                selecting = true;
                selectStart = p;
                selX = (int)Math.Round((p.X - ox) / scale);
                selY = (int)Math.Round((p.Y - oy) / scale);
                rx = selX; ry = selY; rw = 1; rh = 1;
                filling = true;
                preset.SelectedIndex = 5;
                filling = false;
                applyRegion(true);
                canvas.CaptureMouse();
                e.Handled = true;
            };
            canvas.MouseMove += delegate(object s, MouseEventArgs e)
            {
                if (!selecting) return;
                Point p = e.GetPosition(canvas);
                int px = (int)Math.Round((p.X - ox) / scale);
                int py = (int)Math.Round((p.Y - oy) / scale);
                px = Math.Max(0, Math.Min(desktopW, px));
                py = Math.Max(0, Math.Min(desktopH, py));
                rx = Math.Min(selX, px);
                ry = Math.Min(selY, py);
                rw = Math.Max(1, Math.Abs(px - selX));
                rh = Math.Max(1, Math.Abs(py - selY));
                applyRegion(true);
            };
            canvas.MouseLeftButtonUp += delegate
            {
                if (selecting)
                {
                    selecting = false;
                    try { canvas.ReleaseMouseCapture(); } catch (Exception) { }
                    if (rw < MinSize || rh < MinSize)
                    {
                        // 单击空白：给一个 20×20 的小选区，方便继续拖把手。
                        rw = Math.Min(desktopW - rx, MinSize);
                        rh = Math.Min(desktopH - ry, MinSize);
                        applyRegion(true);
                    }
                }
            };

            preset.SelectedIndex = 0;
            applyPreset();

            Button cancel = NewLanVnc.UiKit.Button("取消", NewLanVnc.BtnKind.Normal);
            cancel.Width = 120;
            cancel.IsCancel = true;
            cancel.Click += delegate { w.DialogResult = false; };
            Button ok = NewLanVnc.UiKit.Button("进入只读副屏", NewLanVnc.BtnKind.Primary);
            ok.Width = 120;
            ok.IsDefault = true;
            ok.Click += delegate
            {
                int[] parsed = new int[4];
                string err = tryReadBoxes(parsed);
                if (err != null)
                {
                    error.Text = err;
                    error.Visibility = Visibility.Visible;
                    return;
                }
                rx = parsed[0]; ry = parsed[1]; rw = parsed[2]; rh = parsed[3];
                SubscreenRegion r = new SubscreenRegion();
                r.X = rx;
                r.Y = ry;
                r.W = rw;
                r.H = rh;
                w.Tag = r;
                w.DialogResult = true;
            };
            StackPanel buttons = NewLanVnc.UiKit.ButtonRow(cancel, ok);
            buttons.Margin = new Thickness(0, 12, 0, 0);
            sp.Children.Add(buttons);

            w.Loaded += delegate { DebugLastWindow = w; applyRegion(true); };
            return w.ShowDialog() == true ? (SubscreenRegion)w.Tag : null;
        }

        static void AddField(Grid grid, int col, string label, TextBox box)
        {
            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(col == 0 ? 0 : 6, 0, 0, 0);
            sp.Children.Add(Label(label));
            sp.Children.Add(box);
            Grid.SetColumn(sp, col);
            grid.Children.Add(sp);
        }

        static TextBox NumberBox()
        {
            TextBox t = NewLanVnc.UiKit.Input(true, 28);
            t.FontSize = 12;
            return t;
        }

        static TextBlock Label(string text)
        {
            TextBlock t = NewLanVnc.UiKit.Text(text, NewLanVnc.Theme.FsHint, "muted");
            t.Margin = new Thickness(0, 0, 0, 4);
            return t;
        }
    }
}
