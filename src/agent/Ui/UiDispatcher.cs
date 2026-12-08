using System;

namespace NewLanVnc
{
    /// <summary>
    /// 进程内 UI 线程投递。主界面（WinForms 或 WPF）和会话助手各自在启动时设置一个 poster；
    /// 非 UI 层（ServerController/ChatHub/ClipboardHub）只依赖这里，不再依赖 WinForms Control。
    /// </summary>
    internal static class UiDispatcher
    {
        static volatile Action<Action> poster;

        public static void SetPoster(Action<Action> p)
        {
            poster = p;
        }

        public static void Post(Action a)
        {
            if (a == null) return;
            Action<Action> p = poster;
            if (p == null) return;
            try { p(a); }
            catch (Exception e)
            {
                // UI 已退出/句柄已销毁时不能影响后台线程；保留一行日志便于排查“事件丢失”。
                try { Log.Info("ui post: " + e.Message); } catch (Exception) { }
            }
        }
    }
}
