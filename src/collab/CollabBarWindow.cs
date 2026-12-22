using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace NewLanVnc.Collab
{
    /// <summary>
    /// 多屏协同进行中的顶部悬浮控制条（极简可拖动胶囊）：
    /// 显示连接状态、对端方位，提供「推当前窗」「拉回全部」「换方位」「断开协同」快捷按钮。
    /// </summary>
    internal sealed class CollabBarWindow : Window
    {
        readonly TextBlock statusText;
        readonly TextBlock edgeBadge;
        readonly Button btnPush;
        readonly Button btnRecall;
        readonly Button btnSwapEdge;
        CollabEdge currentEdge;
        bool remoteInputLocked;
        bool closingByCode;

        public event Action PushForegroundRequested;
        public event Action RecallAllRequested;
        public event Action SwapEdgeRequested;
        public event Action DisconnectRequested;

        public CollabBarWindow(string peerName, CollabEdge peerEdge, bool stageEnabled)
        {
            currentEdge = peerEdge;
            Title = "SpanScreen 多屏协同";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.Manual;
            FontFamily = new FontFamily("Microsoft YaHei UI");
            FontSize = 12;

            Border pill = new Border();
            pill.Background = new SolidColorBrush(Color.FromArgb(236, 20, 25, 34));
            pill.BorderBrush = new SolidColorBrush(Color.FromArgb(190, 59, 130, 246));
            pill.BorderThickness = new Thickness(1);
            pill.CornerRadius = new CornerRadius(18);
            pill.Padding = new Thickness(12, 6, 10, 6);
            pill.Cursor = Cursors.SizeAll;

            StackPanel row = new StackPanel();
            row.Orientation = Orientation.Horizontal;
            row.VerticalAlignment = VerticalAlignment.Center;

            Border dot = new Border();
            dot.Width = 8;
            dot.Height = 8;
            dot.CornerRadius = new CornerRadius(4);
            dot.Background = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            dot.Margin = new Thickness(0, 0, 7, 0);
            row.Children.Add(dot);

            statusText = new TextBlock();
            statusText.Text = "多屏协同 · " + (string.IsNullOrEmpty(peerName) ? "对端" : peerName);
            statusText.Foreground = new SolidColorBrush(Color.FromRgb(241, 245, 249));
            statusText.FontWeight = FontWeights.SemiBold;
            statusText.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(statusText);

            Border edgeChip = new Border();
            edgeChip.Background = new SolidColorBrush(Color.FromArgb(70, 59, 130, 246));
            edgeChip.CornerRadius = new CornerRadius(10);
            edgeChip.Padding = new Thickness(7, 2, 7, 2);
            edgeChip.Margin = new Thickness(8, 0, 8, 0);
            edgeBadge = new TextBlock();
            edgeBadge.Text = "对方在" + CollabEdgeUtil.DisplayName(peerEdge);
            edgeBadge.Foreground = new SolidColorBrush(Color.FromRgb(147, 197, 253));
            edgeBadge.FontSize = 11.5;
            edgeChip.Child = edgeBadge;
            row.Children.Add(edgeChip);

            btnPush = MakeBtn("送窗 →", Color.FromRgb(37, 99, 235),
                "把当前活动窗口送到对方显示器（也可用鼠标直接拖过边缘，或按 Ctrl+Alt+方向键）");
            btnPush.IsEnabled = stageEnabled;
            btnPush.Opacity = stageEnabled ? 1.0 : 0.45;
            btnPush.Click += delegate
            {
                Action cb = PushForegroundRequested;
                if (cb != null) cb();
            };
            row.Children.Add(btnPush);

            btnRecall = MakeBtn("拉回全部", Color.FromRgb(51, 65, 85), "将本机所有跨屏窗口拉回本机主屏");
            btnRecall.Margin = new Thickness(5, 0, 0, 0);
            btnRecall.Click += delegate
            {
                Action cb = RecallAllRequested;
                if (cb != null) cb();
            };
            row.Children.Add(btnRecall);

            btnSwapEdge = MakeBtn(SwapLabel(peerEdge), Color.FromRgb(51, 65, 85), "切换对方屏幕位于对侧方位");
            btnSwapEdge.Margin = new Thickness(5, 0, 0, 0);
            btnSwapEdge.Click += delegate
            {
                Action cb = SwapEdgeRequested;
                if (cb != null) cb();
            };
            row.Children.Add(btnSwapEdge);

            Button btnStop = MakeBtn("断开", Color.FromRgb(220, 38, 38), "结束多屏协同并还原所有窗口");
            btnStop.Margin = new Thickness(6, 0, 0, 0);
            btnStop.Click += delegate
            {
                Action cb = DisconnectRequested;
                if (cb != null) cb();
            };
            row.Children.Add(btnStop);

            pill.Child = row;
            pill.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.OriginalSource is Button) return;
                try { DragMove(); } catch (Exception) { }
            };
            Content = pill;

            Loaded += delegate
            {
                try
                {
                    Rect wa = SystemParameters.WorkArea;
                    Left = wa.Left + Math.Max(12, (wa.Width - ActualWidth) / 2);
                    Top = wa.Top + 8;
                }
                catch (Exception) { }
            };
            Closing += delegate(object s, System.ComponentModel.CancelEventArgs e)
            {
                if (!closingByCode)
                {
                    Action cb = DisconnectRequested;
                    if (cb != null) cb();
                }
            };
        }

        static Button MakeBtn(string text, Color bg, string tip)
        {
            Button b = new Button();
            b.Content = text;
            b.Foreground = Brushes.White;
            b.Background = new SolidColorBrush(bg);
            b.BorderThickness = new Thickness(0);
            b.Padding = new Thickness(8, 3, 8, 3);
            b.FontSize = 11.5;
            b.FontFamily = new FontFamily("Microsoft YaHei UI");
            b.Cursor = Cursors.Hand;
            b.Focusable = false;
            b.ToolTip = tip;
            return b;
        }

        static string SwapLabel(CollabEdge edge)
        {
            return (edge == CollabEdge.Top || edge == CollabEdge.Bottom) ? "上下互换" : "左右互换";
        }

        public void UpdateEdge(CollabEdge edge)
        {
            try
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    currentEdge = edge;
                    btnSwapEdge.Content = SwapLabel(edge);
                    // R3-05-4: 远端输入锁存期间换边/拓扑更新绝不覆盖锁存警告与解锁热键提示
                    if (!remoteInputLocked)
                        edgeBadge.Text = "对方在" + CollabEdgeUtil.DisplayName(edge);
                });
            }
            catch (Exception) { }
        }

        public void UpdateStageReady(bool stageEnabled, string note)
        {
            try
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    btnPush.IsEnabled = stageEnabled;
                    btnPush.Opacity = stageEnabled ? 1.0 : 0.45;
                    if (!string.IsNullOrEmpty(note)) statusText.ToolTip = note;
                });
            }
            catch (Exception) { }
        }

        /// <summary>N05-1 + R3-05-4: 在悬浮条直观显示远端输入锁存状态及解锁热键，且解锁自动恢复方位文案。</summary>
        public void UpdateRemoteLockState(bool blocked)
        {
            try
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    remoteInputLocked = blocked;
                    if (blocked)
                    {
                        edgeBadge.Text = "远端输入已锁定（再按 Ctrl+Alt+Shift+F12 恢复）";
                        edgeBadge.Foreground = new SolidColorBrush(Color.FromRgb(252, 165, 165));
                    }
                    else
                    {
                        edgeBadge.Text = "对方在" + CollabEdgeUtil.DisplayName(currentEdge);
                        edgeBadge.Foreground = new SolidColorBrush(Color.FromRgb(147, 197, 253));
                    }
                });
            }
            catch (Exception) { }
        }

        public void ForceClose()
        {
            closingByCode = true;
            try { Close(); } catch (Exception) { }
        }
    }
}
