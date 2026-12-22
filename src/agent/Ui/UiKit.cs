using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace NewLanVnc
{
    internal enum BtnKind { Primary, Normal, Danger, Ghost }
    internal enum BtnSize { Sm, Md, Lg, Xl }

    /// <summary>
    /// 组件工厂：按钮 / 胶囊 / 卡片 / 横幅 / 表单 / 弹窗壳 / 按钮行 / Toast / 菜单 / 分段控件 /
    /// 缩放步进器 / 开关。两端共用一套，颜色全部走 <see cref="Theme"/> 令牌。
    ///
    /// 全部代码搭建（无 XAML）：圆角靠 ControlTemplate + Border，悬停/禁用靠事件换画刷，
    /// 主题切换后由窗口重建内容。
    /// </summary>
    internal static class UiKit
    {
        // ------------------------------------------------------------------
        // 基础
        // ------------------------------------------------------------------
        static Binding Tp(string property)
        {
            return new Binding(property) { RelativeSource = RelativeSource.TemplatedParent };
        }

        public static TextBlock Text(string s, double size = Theme.FsBody, string token = "text",
            bool semi = false, bool wrap = false)
        {
            TextBlock t = new TextBlock();
            t.Text = s;
            t.FontSize = size;
            t.Foreground = Theme.Brush(token);
            if (semi) t.FontWeight = FontWeights.SemiBold;
            if (wrap) t.TextWrapping = TextWrapping.Wrap;
            t.VerticalAlignment = VerticalAlignment.Center;
            return t;
        }

        public static StackPanel IconText(string icon, string text, double iconSize = 16,
            double gap = 6, string token = "text2")
        {
            StackPanel sp = new StackPanel();
            sp.Orientation = Orientation.Horizontal;
            sp.VerticalAlignment = VerticalAlignment.Center;
            if (!string.IsNullOrEmpty(icon))
            {
                FrameworkElement ic = Icons.Create(icon, iconSize, token);
                ic.Margin = new Thickness(0, 0, gap, 0);
                sp.Children.Add(ic);
            }
            if (!string.IsNullOrEmpty(text)) sp.Children.Add(Text(text, Theme.FsBody, token));
            return sp;
        }

        public static Border Separator(string token = "divider")
        {
            Border b = new Border();
            b.Height = 1;
            b.Background = Theme.Brush(token);
            b.Margin = new Thickness(0, 8, 0, 8);
            return b;
        }

        // ------------------------------------------------------------------
        // 按钮
        // ------------------------------------------------------------------
        static ControlTemplate ButtonTemplate(double radius)
        {
            ControlTemplate t = new ControlTemplate(typeof(Button));
            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
            border.SetValue(Border.SnapsToDevicePixelsProperty, true);
            border.SetBinding(Border.BackgroundProperty, Tp("Background"));
            border.SetBinding(Border.BorderBrushProperty, Tp("BorderBrush"));
            border.SetBinding(Border.BorderThicknessProperty, Tp("BorderThickness"));
            border.SetBinding(Border.PaddingProperty, Tp("Padding"));

            FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.FocusableProperty, false);
            cp.SetBinding(ContentPresenter.ContentProperty, Tp("Content"));
            cp.SetBinding(ContentPresenter.HorizontalAlignmentProperty, Tp("HorizontalContentAlignment"));
            cp.SetBinding(ContentPresenter.VerticalAlignmentProperty, Tp("VerticalContentAlignment"));
            cp.SetBinding(TextElement.ForegroundProperty, Tp("Foreground"));

            border.AppendChild(cp);
            t.VisualTree = border;
            return t;
        }

        static void StyleButton(Button b, double height, Thickness padding, double fontSize,
            double radius, bool semi)
        {
            b.Template = ButtonTemplate(radius);
            b.Height = height;
            b.MinHeight = height;
            b.Padding = padding;
            b.FontSize = fontSize;
            b.FontFamily = Theme.Font;
            if (semi) b.FontWeight = FontWeights.SemiBold;
            b.Cursor = Cursors.Hand;
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.VerticalContentAlignment = VerticalAlignment.Center;
            b.BorderThickness = new Thickness(1);
            b.FocusVisualStyle = null;
            b.IsEnabledChanged += delegate(object s, DependencyPropertyChangedEventArgs e)
            {
                b.Opacity = b.IsEnabled ? 1.0 : 0.5;
                b.Cursor = b.IsEnabled ? Cursors.Hand : Cursors.Arrow;
            };
        }

        /// <summary>给按钮挂上悬停/焦点反馈（不依赖 XAML 样式）。</summary>
        static void Feedback(Button b, string bg, string bgHover, string fg, string fgHover,
            string border, string borderHover)
        {
            b.Background = Theme.Brush(bg);
            b.Foreground = Theme.Brush(fg);
            b.BorderBrush = Theme.Brush(border);
            b.MouseEnter += delegate(object s, MouseEventArgs e)
            {
                if (!b.IsEnabled) return;
                b.Background = Theme.Brush(bgHover);
                b.Foreground = Theme.Brush(fgHover);
                b.BorderBrush = Theme.Brush(borderHover);
            };
            b.MouseLeave += delegate(object s, MouseEventArgs e)
            {
                b.Background = Theme.Brush(bg);
                b.Foreground = Theme.Brush(fg);
                b.BorderBrush = Theme.Brush(border);
            };
            b.GotKeyboardFocus += delegate(object s, KeyboardFocusChangedEventArgs e)
            {
                b.BorderBrush = Theme.Brush("accent");
            };
            b.LostKeyboardFocus += delegate(object s, KeyboardFocusChangedEventArgs e)
            {
                b.BorderBrush = Theme.Brush(border);
            };
        }

        public static Button Button(string text, BtnKind kind = BtnKind.Normal, BtnSize size = BtnSize.Md)
        {
            Button b = new Button();
            b.Content = text;
            ApplySize(b, size);
            switch (kind)
            {
                case BtnKind.Primary:
                    Feedback(b, "accentBtn", "accentBtnHover", "onAccent", "onAccent",
                        "accentBtn", "accentBtnHover");
                    break;
                case BtnKind.Danger:
                    Feedback(b, "surface", "redSoft", "red", "redInk", "red", "red");
                    break;
                case BtnKind.Ghost:
                    Feedback(b, "surface", "surface3", "muted", "text", "surface", "surface3");
                    b.BorderThickness = new Thickness(0);
                    break;
                default:
                    Feedback(b, "surface", "accentSoft", "text2", "accent", "borderStrong", "accentBorder");
                    break;
            }
            return b;
        }

        public static Button IconButton(string icon, string tooltip,
            BtnKind kind = BtnKind.Ghost, BtnSize size = BtnSize.Md)
        {
            Button b = Button(null, kind, size);
            b.Content = Icons.Create(icon, size == BtnSize.Sm ? 14 : 16, "text2");
            b.Width = b.Height;
            b.Padding = new Thickness(0);
            if (!string.IsNullOrEmpty(tooltip)) b.ToolTip = tooltip;
            return b;
        }

        /// <summary>
        /// 运行中切主题：按"当前画刷颜色 → 浅色令牌"反查，把整棵树重新上色。
        /// 聊天窗这类一次性上色、没有数据绑定的界面靠它实现实时换肤（不丢聊天记录）。
        /// </summary>
        public static void Rethemize(DependencyObject root)
        {
            if (root == null) return;
            try
            {
                Recolor(root, "Background");
                Recolor(root, "BorderBrush");
                Recolor(root, "Foreground");
                Recolor(root, "CaretBrush");
                Recolor(root, "Fill");
                Recolor(root, "Stroke");
            }
            catch (Exception) { }

            int n = 0;
            try { n = VisualTreeHelper.GetChildrenCount(root); } catch (Exception) { n = 0; }
            for (int i = 0; i < n; i++)
                Rethemize(VisualTreeHelper.GetChild(root, i));
        }

        static void Recolor(DependencyObject d, string prop)
        {
            System.Reflection.PropertyInfo pi = d.GetType().GetProperty(prop);
            if (pi == null || !pi.CanWrite) return;
            SolidColorBrush sb = pi.GetValue(d, null) as SolidColorBrush;
            if (sb == null || !sb.IsFrozen) return;
            string token = Theme.TokenForArgb((uint)((sb.Color.A << 24) | (sb.Color.R << 16)
                | (sb.Color.G << 8) | sb.Color.B));
            if (token == null) return;
            pi.SetValue(d, Theme.Brush(token), null);
        }

        /// <summary>
        /// 药丸按钮：圆角 = 高度的一半（不是 999）。
        /// 999 会被 WPF 同时按宽高压缩，看起来像个椭圆而不是胶囊。
        /// </summary>
        public static void MakePill(Button b)
        {
            if (b == null) return;
            double h = b.Height > 0 ? b.Height : Theme.HS;
            b.Template = ButtonTemplate(h / 2);
            b.BorderThickness = new Thickness(1);
        }

        /// <summary>
        /// 不带任何悬停换色的按钮：由调用方自己管理配色。
        /// 用于状态型控件（如扩展屏药丸），避免 Ghost 的悬停把底色改成 surface。
        /// </summary>
        public static Button FlatButton(BtnSize size = BtnSize.Md)
        {
            Button b = new Button();
            ApplySize(b, size);
            b.Background = Theme.Brush("surface");
            b.Foreground = Theme.Brush("text2");
            b.BorderBrush = Theme.Brush("border");
            b.Cursor = Cursors.Hand;
            return b;
        }

        static void ApplySize(Button b, BtnSize size)
        {
            switch (size)
            {
                case BtnSize.Sm:
                    StyleButton(b, Theme.HS, new Thickness(9, 0, 9, 0), Theme.FsSub, Theme.RCtl, false);
                    break;
                case BtnSize.Lg:
                    StyleButton(b, Theme.HLg, new Thickness(16, 0, 16, 0), Theme.FsStrong, Theme.RBtn, false);
                    break;
                case BtnSize.Xl:
                    StyleButton(b, Theme.HXl, new Thickness(20, 0, 20, 0), 15, Theme.RBtn, true);
                    break;
                default:
                    StyleButton(b, Theme.HMd, new Thickness(12, 0, 12, 0), Theme.FsBody, Theme.RBtn, false);
                    break;
            }
        }

        /// <summary>工具栏/菜单里的开关按钮：带一个小圆点表示开/关。</summary>
        public static Button Toggle(string icon, string text, string tooltip, bool on)
        {
            Button b = Button(null, BtnKind.Ghost, BtnSize.Md);
            b.Height = Theme.HMd;
            b.Padding = new Thickness(10, 0, 10, 0);
            StackPanel sp = new StackPanel();
            sp.Orientation = Orientation.Horizontal;
            sp.VerticalAlignment = VerticalAlignment.Center;
            FrameworkElement ic = Icons.Create(icon, 16, "text2");
            ic.Margin = new Thickness(0, 0, 6, 0);
            sp.Children.Add(ic);
            if (!string.IsNullOrEmpty(text))
            {
                TextBlock t = Text(text);
                t.Margin = new Thickness(0, 0, 6, 0);
                sp.Children.Add(t);
            }
            Ellipse dot = new Ellipse();
            dot.Width = 6;
            dot.Height = 6;
            dot.VerticalAlignment = VerticalAlignment.Center;
            sp.Children.Add(dot);
            b.Content = sp;
            if (!string.IsNullOrEmpty(tooltip)) b.ToolTip = tooltip;
            SetToggle(b, on);
            return b;
        }

        public static void SetToggle(Button b, bool on)
        {
            StackPanel sp = b.Content as StackPanel;
            if (sp == null || sp.Children.Count == 0) return;
            Ellipse dot = sp.Children[sp.Children.Count - 1] as Ellipse;
            if (dot != null) dot.Fill = Theme.Brush(on ? "accent" : "track");
            b.Tag = on;
            // 开启态：强调色底 + 强调色字
            if (on)
            {
                b.Background = Theme.Brush("glassAccentSoft");
                b.Foreground = Theme.Brush("glassAccentText");
            }
            else
            {
                b.Background = Theme.Brush("surface");
                b.Foreground = Theme.Brush("text2");
            }
        }

        // ------------------------------------------------------------------
        // 胶囊 / 状态点 / 卡片 / 横幅
        // ------------------------------------------------------------------
        public static Border Chip(string text, string tone = "gray")
        {
            string bg, border, fg;
            ToneOf(tone, out bg, out border, out fg);
            Border b = new Border();
            b.Background = Theme.Brush(bg);
            b.BorderBrush = Theme.Brush(border);
            b.BorderThickness = new Thickness(1);
            b.CornerRadius = new CornerRadius(Theme.RPill);
            b.Padding = new Thickness(9, 4, 9, 4);
            b.VerticalAlignment = VerticalAlignment.Center;
            TextBlock t = Text(text, Theme.FsHint, fg);
            b.Child = t;
            return b;
        }

        static void ToneOf(string tone, out string bg, out string border, out string fg)
        {
            switch (tone)
            {
                case "accent": bg = "accentSoft"; border = "accentBorder"; fg = "accent"; break;
                case "green": bg = "greenSoft"; border = "greenBorder"; fg = "greenInk"; break;
                case "amber": bg = "amberSoft"; border = "amberBorder"; fg = "amberInk"; break;
                case "red": bg = "redSoft"; border = "redBorder"; fg = "redInk"; break;
                default: bg = "surface3"; border = "border"; fg = "muted"; break;
            }
        }

        public static Ellipse Dot(string tone = "faint", double size = 8)
        {
            Ellipse e = new Ellipse();
            e.Width = size;
            e.Height = size;
            e.VerticalAlignment = VerticalAlignment.Center;
            e.Fill = Theme.Brush(tone);
            return e;
        }

        public static Border Card(UIElement child, Thickness padding)
        {
            Border b = new Border();
            b.Background = Theme.Brush("surface");
            b.BorderBrush = Theme.Brush("border");
            b.BorderThickness = new Thickness(1);
            b.CornerRadius = new CornerRadius(Theme.RCard);
            b.Padding = padding;
            b.SnapsToDevicePixels = true;
            if (child != null) b.Child = child;
            return b;
        }

        public static Border Banner(string tone, string body, string icon = null, string title = null)
        {
            string bg, border, fg;
            switch (tone)
            {
                case "error": bg = "redSoft"; border = "redBorder"; fg = "redInk"; break;
                case "notice": bg = "amberSoft"; border = "amberBorder"; fg = "amberInk"; break;
                case "ok": bg = "greenSoft"; border = "greenBorder"; fg = "greenInk"; break;
                default: bg = "accentSoft"; border = "accentBorder"; fg = "accent"; break;
            }
            Border b = new Border();
            b.Background = Theme.Brush(bg);
            b.BorderBrush = Theme.Brush(border);
            b.BorderThickness = new Thickness(1);
            b.CornerRadius = new CornerRadius(Theme.RBtn);
            b.Padding = new Thickness(14, 10, 14, 10);
            b.Margin = new Thickness(0, 0, 0, 12);

            StackPanel row = new StackPanel();
            row.Orientation = Orientation.Horizontal;
            if (!string.IsNullOrEmpty(icon))
            {
                FrameworkElement ic = Icons.Create(icon, 16, fg);
                ic.Margin = new Thickness(0, 1, 10, 0);
                ic.VerticalAlignment = VerticalAlignment.Top;
                row.Children.Add(ic);
            }
            StackPanel col = new StackPanel();
            col.Width = double.NaN;
            if (!string.IsNullOrEmpty(title))
            {
                TextBlock t = Text(title, Theme.FsSub, fg, true, true);
                col.Children.Add(t);
            }
            TextBlock body2 = Text(body, Theme.FsSub, fg, false, true);
            col.Children.Add(body2);
            row.Children.Add(col);
            b.Child = row;
            return b;
        }

        // ------------------------------------------------------------------
        // 表单
        // ------------------------------------------------------------------
        static ControlTemplate InputTemplate(Type target, double radius)
        {
            ControlTemplate t = new ControlTemplate(target);
            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
            border.SetValue(Border.SnapsToDevicePixelsProperty, true);
            border.SetBinding(Border.BackgroundProperty, Tp("Background"));
            border.SetBinding(Border.BorderBrushProperty, Tp("BorderBrush"));
            border.SetBinding(Border.BorderThicknessProperty, Tp("BorderThickness"));
            border.SetBinding(Border.PaddingProperty, Tp("Padding"));

            FrameworkElementFactory sv = new FrameworkElementFactory(typeof(ScrollViewer));
            sv.Name = "PART_ContentHost";
            sv.SetValue(ScrollViewer.VerticalAlignmentProperty, VerticalAlignment.Center);
            sv.SetValue(ScrollViewer.FocusableProperty, false);
            sv.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
            sv.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
            border.AppendChild(sv);
            t.VisualTree = border;
            return t;
        }

        public static TextBox Input(bool mono = false, double height = Theme.HMd)
        {
            TextBox t = new TextBox();
            t.Template = InputTemplate(typeof(TextBox), Theme.RCtl);
            t.Height = height;
            t.Padding = new Thickness(10, 0, 10, 0);
            t.FontSize = Theme.FsBody;
            t.FontFamily = mono ? Theme.Mono : Theme.Font;
            t.Foreground = Theme.Brush("text");
            t.Background = Theme.Brush("surface");
            t.BorderBrush = Theme.Brush("borderStrong");
            t.BorderThickness = new Thickness(1);
            t.VerticalContentAlignment = VerticalAlignment.Center;
            t.GotKeyboardFocus += delegate(object s, KeyboardFocusChangedEventArgs e)
            {
                t.BorderBrush = Theme.Brush("accent");
            };
            t.LostKeyboardFocus += delegate(object s, KeyboardFocusChangedEventArgs e)
            {
                t.BorderBrush = Theme.Brush("borderStrong");
            };
            return t;
        }

        public static PasswordBox Password(bool mono = false, double height = Theme.HMd)
        {
            PasswordBox p = new PasswordBox();
            p.Template = InputTemplate(typeof(PasswordBox), Theme.RCtl);
            p.Height = height;
            p.Padding = new Thickness(10, 0, 10, 0);
            p.FontSize = Theme.FsBody;
            p.FontFamily = mono ? Theme.Mono : Theme.Font;
            p.Foreground = Theme.Brush("text");
            p.Background = Theme.Brush("surface");
            p.BorderBrush = Theme.Brush("borderStrong");
            p.BorderThickness = new Thickness(1);
            p.VerticalContentAlignment = VerticalAlignment.Center;
            p.GotKeyboardFocus += delegate(object s, KeyboardFocusChangedEventArgs e)
            {
                p.BorderBrush = Theme.Brush("accent");
            };
            p.LostKeyboardFocus += delegate(object s, KeyboardFocusChangedEventArgs e)
            {
                p.BorderBrush = Theme.Brush("borderStrong");
            };
            return p;
        }

        public static StackPanel Field(string label, UIElement input)
        {
            StackPanel sp = new StackPanel();
            if (!string.IsNullOrEmpty(label))
            {
                TextBlock t = Text(label, Theme.FsSub, "muted");
                t.Margin = new Thickness(0, 0, 0, 5);
                sp.Children.Add(t);
            }
            sp.Children.Add(input);
            return sp;
        }

        /// <summary>主题化勾选框（模板由 Theme.ApplyNativeStyles 装在窗口资源里）。</summary>
        public static CheckBox Check(string text, bool isChecked = false)
        {
            CheckBox c = new CheckBox();
            c.Content = text;
            c.IsChecked = isChecked;
            c.Foreground = Theme.Brush("text2");
            c.FontFamily = Theme.Font;
            c.FontSize = Theme.FsSub;
            c.Cursor = Cursors.Hand;
            c.VerticalContentAlignment = VerticalAlignment.Center;
            return c;
        }

        public static Border Switch(bool on, Action<bool> onChange)
        {
            Border track = new Border();
            track.Width = 32;
            track.Height = 18;
            track.CornerRadius = new CornerRadius(9);
            track.Background = Theme.Brush(on ? "accent" : "borderStrong");
            track.Cursor = Cursors.Hand;
            track.HorizontalAlignment = HorizontalAlignment.Left;
            track.VerticalAlignment = VerticalAlignment.Center;

            Ellipse knob = new Ellipse();
            knob.Width = 14;
            knob.Height = 14;
            knob.Fill = Brushes.White;
            knob.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            knob.Margin = new Thickness(2, 0, 2, 0);
            track.Child = knob;

            bool state = on;
            track.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                state = !state;
                track.Background = Theme.Brush(state ? "accent" : "borderStrong");
                knob.HorizontalAlignment = state ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                if (onChange != null) onChange(state);
                e.Handled = true;
            };
            return track;
        }

        // ------------------------------------------------------------------
        // 分段控件 / 缩放步进器
        // ------------------------------------------------------------------
        public static Border Segmented(string[] items, int selected, Action<int> onSelect)
        {
            Border host = new Border();
            host.Background = Theme.Brush("seg");
            host.CornerRadius = new CornerRadius(Theme.RBtn);
            host.Padding = new Thickness(2);
            host.VerticalAlignment = VerticalAlignment.Center;

            StackPanel sp = new StackPanel();
            sp.Orientation = Orientation.Horizontal;
            Button[] buttons = new Button[items.Length];
            Grid grid = new Grid();
            for (int i = 0; i < items.Length; i++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < items.Length; i++)
            {
                int idx = i;
                Button b = new Button();
                b.Content = items[i];
                b.Template = ButtonTemplate(Theme.RCtl);
                b.Height = Theme.HS + 2;
                b.MinHeight = Theme.HS + 2;
                b.Padding = new Thickness(10, 0, 10, 0);
                b.FontSize = Theme.FsSub;
                b.FontFamily = Theme.Font;
                b.Cursor = Cursors.Hand;
                b.BorderThickness = new Thickness(0);
                b.FocusVisualStyle = null;
                b.Margin = new Thickness(0);
                b.HorizontalAlignment = HorizontalAlignment.Stretch;
                buttons[i] = b;
                Grid.SetColumn(b, i);
                grid.Children.Add(b);
                b.Click += delegate(object s, RoutedEventArgs e)
                {
                    for (int k = 0; k < buttons.Length; k++) Paint(buttons[k], k == idx);
                    if (onSelect != null) onSelect(idx);
                };
            }
            for (int k = 0; k < buttons.Length; k++) Paint(buttons[k], k == selected);
            host.Child = grid;
            return host;
        }

        static void Paint(Button b, bool on)
        {
            b.Background = Theme.Brush(on ? "segOn" : "seg");
            b.Foreground = Theme.Brush(on ? "text" : "muted");
            b.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }

        public static StackPanel ZoomStepper(out TextBox box, out Button minus, out Button plus)
        {
            StackPanel sp = new StackPanel();
            sp.Orientation = Orientation.Horizontal;
            sp.VerticalAlignment = VerticalAlignment.Center;

            minus = IconButton("minus", "缩小", BtnKind.Ghost, BtnSize.Sm);
            plus = IconButton("plus", "放大", BtnKind.Ghost, BtnSize.Sm);
            box = Input(true, Theme.HS + 2);
            box.Width = 52;
            box.TextAlignment = TextAlignment.Center;
            box.Padding = new Thickness(2, 0, 2, 0);
            box.FontSize = Theme.FsSub;
            box.Margin = new Thickness(2, 0, 2, 0);

            sp.Children.Add(minus);
            sp.Children.Add(box);
            sp.Children.Add(plus);
            return sp;
        }

        // ------------------------------------------------------------------
        // 弹窗
        // ------------------------------------------------------------------
        public static Window DialogShell(string title, double width, double height, bool resizable = false)
        {
            Window win = new Window();
            win.Title = title;
            win.Width = width;
            win.Height = height;
            win.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            win.ShowInTaskbar = false;
            win.ResizeMode = resizable ? ResizeMode.CanResize : ResizeMode.NoResize;
            win.FontFamily = Theme.Font;
            win.FontSize = Theme.FsBody;
            win.Background = Theme.Brush("bg");
            win.UseLayoutRounding = true;
            win.SnapsToDevicePixels = true;
            Theme.ApplyWindowChrome(win);
            return win;
        }

        /// <summary>
        /// 统一确认框：取消在左、主按钮在右、同宽 92px；危险操作默认焦点落在取消。
        /// 返回 true 表示用户点了主按钮。
        /// </summary>
        public static bool Confirm(Window owner, string title, string message, string okText,
            bool danger = false, string cancelText = "取消", bool defaultOk = true, double width = 440)
        {
            Window w = DialogShell(title, width, 180);
            w.Height = double.NaN;
            w.SizeToContent = SizeToContent.Height;
            w.MinHeight = 150;

            StackPanel col = new StackPanel();
            col.Margin = new Thickness(20);
            TextBlock text = Text(message, Theme.FsBody, "text2", false, true);
            col.Children.Add(text);

            Button cancel = Button(cancelText, BtnKind.Normal);
            Button ok = Button(okText, danger ? BtnKind.Danger : BtnKind.Primary);
            cancel.Width = 92;
            ok.Width = 92;
            cancel.IsCancel = true;
            ok.IsDefault = defaultOk;
            if (!defaultOk) cancel.IsDefault = true;
            StackPanel row = ButtonRow(cancel, ok);
            row.Margin = new Thickness(0, 18, 0, 0);
            col.Children.Add(row);

            bool result = false;
            cancel.Click += delegate { w.Close(); };
            ok.Click += delegate { result = true; w.Close(); };
            w.Content = col;
            w.Owner = owner;
            w.ShowDialog();
            return result;
        }

        public static StackPanel ButtonRow(params Button[] buttons)
        {
            StackPanel sp = new StackPanel();
            sp.Orientation = Orientation.Horizontal;
            sp.HorizontalAlignment = HorizontalAlignment.Right;
            sp.Margin = new Thickness(0, 14, 0, 0);
            for (int i = 0; i < buttons.Length; i++)
            {
                if (i > 0) buttons[i].Margin = new Thickness(8, 0, 0, 0);
                sp.Children.Add(buttons[i]);
            }
            return sp;
        }

        // ------------------------------------------------------------------
        // Toast
        // ------------------------------------------------------------------
        public sealed class Toast
        {
            readonly Border root;
            readonly TextBlock text;
            readonly DispatcherTimer timer;

            public Toast(Canvas host)
            {
                root = new Border();
                root.Background = new SolidColorBrush(Color.FromArgb(0xF0, 0x18, 0x1B, 0x20));
                root.CornerRadius = new CornerRadius(Theme.RPill);
                root.Padding = new Thickness(14, 7, 14, 7);
                root.HorizontalAlignment = HorizontalAlignment.Center;
                root.VerticalAlignment = VerticalAlignment.Bottom;
                root.Margin = new Thickness(0, 0, 0, 56);
                root.Opacity = 0;
                root.IsHitTestVisible = false;
                text = Text("", Theme.FsSub, "onAccent");
                root.Child = text;
                host.Children.Add(root);

                timer = new DispatcherTimer();
                timer.Interval = TimeSpan.FromMilliseconds(1800);
                timer.Tick += delegate(object s, EventArgs e)
                {
                    timer.Stop();
                    root.Opacity = 0;
                };
            }

            public void Show(string message)
            {
                text.Text = message;
                root.Opacity = 1;
                timer.Stop();
                timer.Start();
            }
        }

        // ------------------------------------------------------------------
        // 菜单
        // ------------------------------------------------------------------
        public sealed class Menu
        {
            readonly Canvas host;
            readonly Border root;
            readonly StackPanel panel;
            bool open;
            FrameworkElement shownAnchor;   // 当前菜单挂在哪个按钮上（同一按钮再点要收起）

            public Menu(Canvas host)
            {
                this.host = host;
                root = new Border();
                root.Background = Theme.Brush("glass2");
                root.BorderBrush = Theme.Brush("glassBorder");
                root.BorderThickness = new Thickness(1);
                root.CornerRadius = new CornerRadius(Theme.RBtn);
                root.Padding = new Thickness(6);
                root.MinWidth = 212;
                root.Visibility = Visibility.Collapsed;
                panel = new StackPanel();
                root.Child = panel;
                Canvas.SetZIndex(root, 60);
                host.Children.Add(root);

                // 点菜单外面就关掉；点在锚点按钮上则交给按钮自己的 Click 做切换，
                // 否则这里先 Hide、按钮再展开，表现就是"怎么点都收不回去"。
                host.PreviewMouseDown += delegate(object s, MouseButtonEventArgs e)
                {
                    if (!open) return;
                    DependencyObject src = e.OriginalSource as DependencyObject;
                    if (IsInside(src)) return;
                    if (IsAnchorOrChild(src)) return;
                    Hide();
                };
            }

            /// <summary>菜单是否正处于打开状态。</summary>
            public bool IsOpen { get { return open; } }

            /// <summary>文档截图用：菜单根元素（用于取屏幕坐标）。</summary>
            internal FrameworkElement RootElement { get { return root; } }

            /// <summary>菜单是否挂在指定按钮上并处于打开状态。</summary>
            public bool IsOpenFor(FrameworkElement anchor)
            {
                return open && ReferenceEquals(shownAnchor, anchor);
            }

            bool IsAnchorOrChild(DependencyObject d)
            {
                if (shownAnchor == null) return false;
                while (d != null)
                {
                    if (ReferenceEquals(d, shownAnchor)) return true;
                    d = VisualTreeHelper.GetParent(d);
                }
                return false;
            }

            bool IsInside(DependencyObject d)
            {
                while (d != null)
                {
                    if (ReferenceEquals(d, root)) return true;
                    d = VisualTreeHelper.GetParent(d);
                }
                return false;
            }

            public Menu Clear()
            {
                panel.Children.Clear();
                return this;
            }

            public Menu AddTitle(string t)
            {
                TextBlock tb = Text(t, Theme.FsHint, "textDim");
                tb.Margin = new Thickness(9, 6, 9, 4);
                panel.Children.Add(tb);
                return this;
            }

            public Menu AddSeparator()
            {
                Border b = new Border();
                b.Height = 1;
                b.Background = Theme.Brush("cardLine");
                b.Margin = new Thickness(4, 5, 4, 5);
                panel.Children.Add(b);
                return this;
            }

            public Menu AddItem(string icon, string text, Action action,
                bool danger = false, bool disabled = false, string sub = null, bool check = false)
            {
                Button b = new Button();
                b.Template = ButtonTemplate(Theme.RCtl);
                b.Height = 30;
                b.MinHeight = 30;
                b.Padding = new Thickness(9, 0, 9, 0);
                b.FontSize = Theme.FsBody;
                b.FontFamily = Theme.Font;
                b.Cursor = disabled ? Cursors.Arrow : Cursors.Hand;
                b.BorderThickness = new Thickness(0);
                b.FocusVisualStyle = null;
                b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                b.Background = Theme.Brush("glass2");
                b.Foreground = Theme.Brush(danger ? "red" : "text");
                if (disabled)
                {
                    b.Opacity = 0.4;
                    b.IsEnabled = false;
                }

                Grid g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                if (!string.IsNullOrEmpty(icon))
                {
                    FrameworkElement ic = Icons.Create(icon, 15, danger ? "red" : "text2");
                    ic.Margin = new Thickness(0, 0, 9, 0);
                    Grid.SetColumn(ic, 0);
                    g.Children.Add(ic);
                }
                TextBlock t = Text(text, Theme.FsBody, danger ? "red" : "text");
                Grid.SetColumn(t, 1);
                g.Children.Add(t);
                if (!string.IsNullOrEmpty(sub))
                {
                    TextBlock s = Text(sub, Theme.FsHint, "textDim");
                    s.Margin = new Thickness(10, 0, 0, 0);
                    Grid.SetColumn(s, 2);
                    g.Children.Add(s);
                }
                if (check)
                {
                    FrameworkElement ck = Icons.Create("check", 14, "accent");
                    ck.Margin = new Thickness(10, 0, 0, 0);
                    Grid.SetColumn(ck, 3);
                    g.Children.Add(ck);
                }
                b.Content = g;

                string hoverBg = danger ? "redSoft" : "hover";
                b.MouseEnter += delegate(object s, MouseEventArgs e)
                {
                    if (b.IsEnabled) b.Background = Theme.Brush(hoverBg);
                };
                b.MouseLeave += delegate(object s, MouseEventArgs e)
                {
                    b.Background = Theme.Brush("glass2");
                };
                b.Click += delegate(object s, RoutedEventArgs e)
                {
                    Hide();
                    if (action != null) action();
                };
                panel.Children.Add(b);
                return this;
            }

            public Menu AddSegmented(string[] items, int selected, Action<int> onSelect)
            {
                Border seg = Segmented(items, selected, onSelect);
                seg.Margin = new Thickness(4, 2, 4, 6);
                panel.Children.Add(seg);
                return this;
            }

            /// <summary>往菜单里插入任意内容（快捷键列表、说明行等）。</summary>
            public Menu AddContent(FrameworkElement content)
            {
                if (content != null) panel.Children.Add(content);
                return this;
            }

            /// <summary>快捷键行：左侧键帽、右侧说明，不再用"禁用菜单项"。</summary>
            public Menu AddKeyRow(string key, string desc)
            {
                Grid g = new Grid();
                g.Margin = new Thickness(9, 3, 9, 3);
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(128) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Border kbd = new Border();
                kbd.Background = Theme.Brush("surface2");
                kbd.BorderBrush = Theme.Brush("borderStrong");
                kbd.BorderThickness = new Thickness(1);
                kbd.CornerRadius = new CornerRadius(5);
                kbd.Padding = new Thickness(6, 1, 6, 1);
                kbd.HorizontalAlignment = HorizontalAlignment.Left;
                TextBlock kt = Text(key, Theme.FsHint, "text2");
                kt.FontFamily = Theme.Mono;
                kbd.Child = kt;
                Grid.SetColumn(kbd, 0);
                g.Children.Add(kbd);
                TextBlock d = Text(desc, Theme.FsSub, "textDim");
                d.Margin = new Thickness(6, 0, 0, 0);
                d.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(d, 1);
                g.Children.Add(d);
                panel.Children.Add(g);
                return this;
            }

            /// <summary>文档截图用：把菜单项全部设为可用/正常前景色（截图不展示禁用态）。</summary>
            internal void DebugEnableAll()
            {
                try
                {
                    host.IsEnabled = true;
                    host.Opacity = 1.0;
                    root.IsEnabled = true;
                    root.Opacity = 1.0;
                    ForceNormal(root);
                }
                catch (Exception) { }
            }

            static void ForceNormal(DependencyObject d)
            {
                FrameworkElement fe = d as FrameworkElement;
                if (fe != null) { fe.IsEnabled = true; fe.Opacity = 1.0; }
                TextBlock tb = d as TextBlock;
                if (tb != null && tb.FontSize > 11.5) tb.Foreground = Theme.Brush("text");
                int n = VisualTreeHelper.GetChildrenCount(d);
                for (int i = 0; i < n; i++) ForceNormal(VisualTreeHelper.GetChild(d, i));
            }

            public void Show(FrameworkElement anchor)
            {
                shownAnchor = anchor;
                // 折叠状态下 Measure 得到 0×0，定位会把菜单推到右边被裁（S11）。
                // 先 Hidden（参与布局但不渲染）量出真实尺寸，定位后再 Visible。
                root.Visibility = Visibility.Hidden;
                root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double w = root.DesiredSize.Width;
                double h = root.DesiredSize.Height;
                // 不能用 TransformToAncestor：anchor（工具栏按钮）和 host（菜单画布）是兄弟节点，
                // 强行求祖先会抛 "指定的 Visual 不是此 Visual 的上级"，菜单一点就崩。
                Point p;
                try
                {
                    p = anchor.TransformToVisual(host).Transform(new Point(0, anchor.ActualHeight + 6));
                }
                catch (InvalidOperationException)
                {
                    // 锚点还没进入可视树（首帧/模板未应用）。退化为左上角，
                    // 保证菜单能打开、不崩溃；下一次打开时布局已完成会回到锚点。
                    p = new Point(12, anchor.ActualHeight + 6);
                }
                double left = p.X + anchor.ActualWidth / 2 - w / 2;
                if (left < 8) left = 8;
                if (left + w > host.ActualWidth - 8) left = Math.Max(8, host.ActualWidth - w - 8);
                double top = p.Y;
                if (top + h > host.ActualHeight - 8) top = Math.Max(8, p.Y - anchor.ActualHeight - h - 12);
                Canvas.SetLeft(root, left);
                Canvas.SetTop(root, top);
                root.Visibility = Visibility.Visible;
                // 只有菜单打开时才让画布拦截鼠标（用于点外面关闭），平时必须穿透。
                host.Background = Brushes.Transparent;
                open = true;
            }

            public void Hide()
            {
                root.Visibility = Visibility.Collapsed;
                host.Background = null;
                open = false;
                shownAnchor = null;
            }
        }
    }
}
