using System;
using System.Diagnostics;

namespace NewLanVnc
{
    /// <summary>
    /// 关键事件写入 Windows 事件日志（Application 日志），便于运维用现有工具采集/告警。
    /// 事件源需要在管理员上下文注册一次（安装服务时做）；服务以 SYSTEM 运行，写已注册的源不需要额外权限。
    /// 事件日志只是补充，磁盘上的 service.log / audit.log 仍是权威记录。
    /// </summary>
    internal static class EventLogger
    {
        public const string Source = "NewLanVNC";
        const string LogName = "Application";

        public static void Install()
        {
            try
            {
                if (EventLog.SourceExists(Source)) return;
                EventLog.CreateEventSource(Source, LogName);
                Log.Info("event source created: " + Source);
            }
            catch (Exception e) { Log.Info("event source create failed: " + e.Message); }
        }

        public static void Remove()
        {
            try
            {
                if (EventLog.SourceExists(Source)) EventLog.DeleteEventSource(Source);
            }
            catch (Exception e) { Log.Info("event source delete failed: " + e.Message); }
        }

        public static void Info(string msg) { Write(msg, EventLogEntryType.Information); }
        public static void Warn(string msg) { Write(msg, EventLogEntryType.Warning); }
        public static void Error(string msg) { Write(msg, EventLogEntryType.Error); }

        static void Write(string msg, EventLogEntryType type)
        {
            try { EventLog.WriteEntry(Source, msg ?? "", type); }
            catch (Exception) { }   // 源未注册（普通模式/非管理员）时静默跳过
        }
    }
}
