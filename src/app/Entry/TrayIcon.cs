using System;
using System.Drawing;
using System.Windows.Forms;

namespace NewLanVnc.Entry
{
    /// <summary>
    /// 托盘图标：打开工作台 / 停止协助 / 退出。
    /// 关窗只隐藏到托盘，"退出"必须走这里，避免误关协助。
    /// </summary>
    internal static class TrayIcon
    {
        static NotifyIcon icon;
        static WorkbenchWindow window;
        static bool balloonShown;
        static Timer menuTimer;

        internal static void Attach(WorkbenchWindow w)
        {
            window = w;
            if (icon != null)
            {
                NewLanVnc.Log.Info("tray attach ignored (already exists)");
                return;
            }
            NewLanVnc.Log.Info("tray attach");

            MenuItem open = new MenuItem("打开工作台");
            open.Click += delegate { w.ShowFromTray(); };
            MenuItem stop = new MenuItem("停止协助");
            stop.Click += delegate { StopAssist(); };
            MenuItem exit = new MenuItem("退出");
            exit.Click += delegate { w.ExitApp(); };

            ContextMenu menu = new ContextMenu(new MenuItem[] { open, stop, new MenuItem("-"), exit });

            icon = new NotifyIcon();
            icon.Text = "SpanScreen 跨屏";
            try
            {
                icon.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath)
                    ?? SystemIcons.Application;
            }
            catch (Exception) { icon.Icon = SystemIcons.Application; }
            icon.ContextMenu = menu;
            icon.Visible = true;
            icon.DoubleClick += delegate { w.ShowFromTray(); };

            // 托盘菜单里的"停止协助"要按当前状态置灰：用轻量定时器刷新，比每次打开菜单钩原生消息简单。
            menuTimer = new Timer();
            menuTimer.Interval = 3000;
            menuTimer.Tick += delegate
            {
                try
                {
                    bool running = NewLanVnc.ServiceInstaller.IsRunning;
                    stop.Enabled = running;
                    icon.Text = running ? "SpanScreen 跨屏 · 协助进行中" : "SpanScreen 跨屏";
                }
                catch (Exception) { }
            };
            menuTimer.Start();
        }

        static void StopAssist()
        {
            if (!NewLanVnc.UiKit.Confirm(window, "停止协助",
                    "停止协助会立即断开所有远程连接，确定吗？",
                    "停止协助", true, "取消", false, 420))
                return;
            string error;
            AssistService.ClearResult();
            Elevation.Result r = Elevation.RunSelf(Elevation.Role.AssistStop, out error);
            if (r == Elevation.Result.Failed)
                MessageBox.Show("无法启动停止操作：" + error, "停止协助",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else if (r == Elevation.Result.Started && window != null)
                window.ShowFromTray();
        }

        internal static void ShowBalloonOnce()
        {
            if (balloonShown || icon == null) return;
            balloonShown = true;
            try
            {
                icon.ShowBalloonTip(2500, "仍在运行",
                    "窗口已最小化到托盘。要完全退出，请右键托盘图标选择「退出」。",
                    ToolTipIcon.Info);
            }
            catch (Exception) { }
        }

        internal static void Dispose()
        {
            try
            {
                if (menuTimer != null) { menuTimer.Stop(); menuTimer.Dispose(); menuTimer = null; }
                if (icon != null) { NewLanVnc.Log.Info("tray dispose"); icon.Visible = false; icon.Dispose(); icon = null; }
            }
            catch (Exception) { }
        }
    }
}
