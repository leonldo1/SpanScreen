using System;
using System.IO;

namespace NewLanVncViewer
{
    /// <summary>
    /// 合二为一后，同机的"被控端会话助手"也会写本地剪贴板（把远端内容写进来）。
    /// 它每次写完会在 %LOCALAPPDATA%\NewLanVNC\clip-assist.seq 记下剪贴板序列号；
    /// 控制端这边靠它判断"这次变化来自协助通道"，从而：
    /// 1) 不把协助通道收到的内容再推回远端（回环）；
    /// 2) 不因为内容里含 newlanvnc:// 邀请链接就误弹"收到连接信息"。
    /// </summary>
    internal static class AssistClipMarker
    {
        static string MarkerPath
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                    "NewLanVNC", "clip-assist.seq");
            }
        }

        /// <summary>当前这次剪贴板变化是不是协助通道刚写进来的。</summary>
        internal static bool IsAssistWrite(uint seq)
        {
            try
            {
                string p = MarkerPath;
                if (!File.Exists(p)) return false;
                uint marked;
                if (uint.TryParse(File.ReadAllText(p).Trim(), out marked) && marked == seq) return true;
                // 序列号没对上但文件是刚写的（写剪贴板和写标记之间有窗口）：也算协助通道写的。
                return (DateTime.UtcNow - File.GetLastWriteTimeUtc(p)).TotalSeconds < 1.5;
            }
            catch (Exception) { return false; }
        }
    }
}
