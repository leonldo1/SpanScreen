using System;
using System.Threading;
using System.Windows.Threading;

namespace NewLanVnc
{
    /// <summary>
    /// 在独立 STA 线程上跑 WPF 全屏接收窗。受控端主进程/会话助手已有 WinForms 或 WPF
    /// 消息循环，不能直接在这条线程上 ShowDialog；独立线程 + 独立 Dispatcher 最稳。
    /// </summary>
    internal sealed class DisplayReceiverHost
    {
        readonly Thread thread;
        volatile DisplayReceiverWindow window;
        volatile bool stopped;

        public static DisplayReceiverHost Start(string host, int port, string password,
            int x, int y, int w, int h, byte[] authToken = null)
        {
            DisplayReceiverHost hst = new DisplayReceiverHost(host, port, password, x, y, w, h, false, 0, false, authToken);
            hst.thread.Start();
            return hst;
        }

        /// <summary>视频模式：codec=1 JPEG（5A），codec=2 H.264（5B）；ack=逐帧回执；authToken=32 字节本地回环握手令牌。</summary>
        public static DisplayReceiverHost StartVideo(int port, int w, int h, int codec, bool ack, byte[] authToken = null)
        {
            DisplayReceiverHost hst = new DisplayReceiverHost("", port, "", 0, 0, w, h, true, codec, ack, authToken);
            hst.thread.Start();
            return hst;
        }

        DisplayReceiverHost(string host, int port, string password, int x, int y, int w, int h,
            bool video, int codec, bool ack, byte[] authToken)
        {
            thread = new Thread(delegate()
            {
                try
                {
                    Dispatcher.CurrentDispatcher.UnhandledException += delegate(
                        object s, DispatcherUnhandledExceptionEventArgs e)
                    {
                        e.Handled = true;
                        Log.Info("display receiver ui: " + e.Exception.Message);
                    };
                    window = new DisplayReceiverWindow(host, port, password, x, y, w, h, video, codec, ack, authToken);
                    if (stopped)
                    {
                        window.Close();
                        return;
                    }
                    window.Closed += delegate
                    {
                        Dispatcher.CurrentDispatcher.BeginInvokeShutdown(
                            DispatcherPriority.Background);
                    };
                    window.Show();
                    Dispatcher.Run();
                }
                catch (Exception e)
                {
                    Log.Info("display receiver thread: " + e);
                }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
        }

        public void Stop()
        {
            if (stopped) return;
            stopped = true;
            try
            {
                DisplayReceiverWindow w = window;
                if (w != null)
                    w.Dispatcher.BeginInvoke(new Action(delegate { w.Close(); }));
            }
            catch (Exception) { }
            try { thread.Join(3000); } catch (Exception) { }
        }
    }
}
