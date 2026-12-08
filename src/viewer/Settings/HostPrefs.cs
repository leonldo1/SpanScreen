using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NewLanVncViewer
{
    /// <summary>
    /// 按主机保存的画质偏好（`%APPDATA%\NewLanVncViewer\hostprefs.ini`，一行 `地址=档位`）。
    /// 目的：总部机器保持无损，跨园区/产线机器单独记住"中画质"，不必每次重连后手动切。
    /// 键用"地址:端口"（与连接页显示一致）。
    /// </summary>
    internal static class HostPrefs
    {
        // 多会话时多个查看窗会并发读写同一个文件，进程内必须串行。
        static readonly object lk = new object();

        public const int Unset = int.MinValue;

        static string FilePath
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "NewLanVNC");
                return Path.Combine(dir, "hostprefs.ini");
            }
        }

        /// <summary>返回 -1(无损)/5/7/9；未设置返回 <see cref="Unset"/>。</summary>
        public static int ReadQuality(string address)
        {
            if (string.IsNullOrEmpty(address)) return Unset;
            lock (lk)
            {
                try
                {
                    if (!File.Exists(FilePath)) return Unset;
                    foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
                    {
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        if (!string.Equals(line.Substring(0, i).Trim(), address.Trim(),
                            StringComparison.OrdinalIgnoreCase)) continue;
                        return ParseLevel(line.Substring(i + 1).Trim());
                    }
                }
                catch (Exception) { }
                return Unset;
            }
        }

        public static void WriteQuality(string address, string name)
        {
            if (string.IsNullOrEmpty(address)) return;
            lock (lk)
            {
                try
                {
                    string path = FilePath;
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    List<string> lines = new List<string>();
                    bool replaced = false;
                    if (File.Exists(path))
                    {
                        foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                        {
                            int i = line.IndexOf('=');
                            if (i > 0 && string.Equals(line.Substring(0, i).Trim(), address.Trim(),
                                StringComparison.OrdinalIgnoreCase))
                            {
                                if (!replaced) { lines.Add(address.Trim() + "=" + name); replaced = true; }
                                continue;
                            }
                            if (line.Trim().Length > 0) lines.Add(line);
                        }
                    }
                    if (!replaced) lines.Add(address.Trim() + "=" + name);
                    File.WriteAllLines(path, lines.ToArray(), new UTF8Encoding(false));
                }
                catch (Exception) { }
            }
        }

        public static int ParseLevel(string name)
        {
            switch ((name ?? "").Trim().ToLowerInvariant())
            {
                case "lossless": return -1;
                case "high": return 9;
                case "medium": return 7;
                case "low": return 5;
                default: return Unset;
            }
        }

        public static string LevelName(int level)
        {
            if (level < 0) return "无损";
            if (level >= 9) return "高";
            if (level >= 7) return "中";
            return "低";
        }

        public static string NextName(int currentLevel)
        {
            if (currentLevel < 0) return "high";
            if (currentLevel >= 9) return "medium";
            if (currentLevel >= 7) return "low";
            return "lossless";
        }
    }
}
