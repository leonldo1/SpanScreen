using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace NewLanVncViewer
{
    /// <summary>
    /// 控制端接收文件确认框：exe/脚本/大文件必须先确认，30 秒无操作自动拒绝。
    /// 默认按钮是"拒绝"，避免连按回车误收。
    /// </summary>
    internal sealed class ReceiveConfirmWindow : Window
    {
        readonly DispatcherTimer timer;
        readonly TextBlock countdown;
        int seconds = 30;

        public ReceiveConfirmWindow(string name, string sizeText, string dir)
        {
            Title = "接收文件";
            Width = 460;
            Height = 230;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = true;
            Background = new SolidColorBrush(Color.FromRgb(250, 250, 250));
            FontFamily = new FontFamily("Microsoft YaHei UI");
            FontSize = 13;

            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(18);
            Content = sp;

            TextBlock title = new TextBlock();
            title.Text = "对方要发送文件：";
            title.FontWeight = FontWeights.SemiBold;
            sp.Children.Add(title);

            TextBlock detail = new TextBlock();
            detail.Text = name + "\r\n大小：" + sizeText + "\r\n保存到：" + dir;
            detail.TextWrapping = TextWrapping.Wrap;
            detail.Margin = new Thickness(0, 8, 0, 6);
            sp.Children.Add(detail);

            countdown = new TextBlock();
            countdown.Text = "30 秒内未操作将自动拒绝。";
            countdown.Foreground = Brushes.DimGray;
            sp.Children.Add(countdown);

            StackPanel buttons = new StackPanel();
            buttons.Orientation = Orientation.Horizontal;
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
            buttons.Margin = new Thickness(0, 14, 0, 0);
            sp.Children.Add(buttons);

            Button accept = new Button();
            accept.Content = "接收";
            accept.Width = 80;
            accept.Height = 30;
            accept.Click += delegate { DialogResult = true; };
            buttons.Children.Add(accept);

            Button reject = new Button();
            reject.Content = "拒绝";
            reject.Width = 80;
            reject.Height = 30;
            reject.Margin = new Thickness(8, 0, 0, 0);
            reject.IsDefault = true;
            reject.IsCancel = true;
            reject.Click += delegate { DialogResult = false; };
            buttons.Children.Add(reject);

            timer = new DispatcherTimer();
            timer.Interval = TimeSpan.FromSeconds(1);
            timer.Tick += delegate
            {
                seconds--;
                if (seconds <= 0)
                {
                    timer.Stop();
                    DialogResult = false;
                    return;
                }
                countdown.Text = seconds + " 秒内未操作将自动拒绝。";
            };
            timer.Start();

            Loaded += delegate { try { reject.Focus(); } catch (Exception) { } };
            Closed += delegate { timer.Stop(); };
        }
    }
}
