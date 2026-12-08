using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NewLanVncViewer
{
    /// <summary>
    /// 控制端的界面偏好（key=value），与主机无关，所以和 known_hosts 放同一目录。
    /// 目前只有帧率上限：0=自适应（30/60 自动切换），30/60=固定。
    /// </summary>
    internal static class ViewerSettings
    {
        const string FpsKey = "fps";
        const string ExtendSharpKey = "extendsharp";
        // 多会话时多个查看窗会并发读写同一个文件，进程内必须串行。
        static readonly object lk = new object();

        static string FilePath
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "NewLanVNC");
                return Path.Combine(dir, "viewer.ini");
            }
        }

        /// <summary>通用开关（1/true 视为开）。目前用于 `tight=1` 临时启用 Tight 编码做真机验证。</summary>
        public static bool ReadFlag(string key, bool fallback)
        {
            lock (lk)
            {
                try
                {
                    if (!File.Exists(FilePath)) return fallback;
                    foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
                    {
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        if (line.Substring(0, i).Trim() != key) continue;
                        string v = line.Substring(i + 1).Trim().ToLowerInvariant();
                        if (v == "1" || v == "true" || v == "yes" || v == "on") return true;
                        if (v == "0" || v == "false" || v == "no" || v == "off") return false;
                        return fallback;
                    }
                }
                catch (Exception) { }
                return fallback;
            }
        }

        /// <summary>
        /// Tight 解码器已就绪，默认用无损 Tight（比默认 ZRLE 更适合办公内容）；
        /// 如遇花屏可在 viewer.ini 写 tight=0 退回 ZRLE。
        /// </summary>
        public static bool TightEnabled
        {
            get { return ReadFlag("tight", true); }
        }

        /// <summary>Tight 的 zlib 压缩级别 0..9，默认 1（局域网优先低延迟）。</summary>
        public static int CompressLevel
        {
            get
            {
                int v;
                string s = ReadValue("compress");
                if (int.TryParse(s, out v) && v >= 0 && v <= 9) return v;
                return 1;
            }
        }

        /// <summary>
        /// 文档截图/自检专用：只读不写，避免 --docshot 改掉用户的 viewer.ini
        /// （首次引导 tipseen、快捷按钮配置等）。
        /// </summary>
        internal static bool SuppressWrites;

        /// <summary>首次引导是否已经看过；返回 true 表示"已看过"（调用即标记为已看过）。</summary>
        public static bool RaiseTipSeen()
        {
            if (SuppressWrites) return true;   // 截图时隐藏引导条，且不写文件
            string v = ReadValue("tipseen");
            bool seen = v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
            if (!seen) WriteValue("tipseen", "1");
            return seen;
        }

        /// <summary>读一个键的原始字符串值；不存在返回 null。</summary>
        public static string ReadValue(string key)
        {
            lock (lk)
            {
                try
                {
                    if (!File.Exists(FilePath)) return null;
                    foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
                    {
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        if (line.Substring(0, i).Trim() != key) continue;
                        return line.Substring(i + 1).Trim();
                    }
                }
                catch (Exception) { }
                return null;
            }
        }

        /// <summary>写一个键，保留文件里的其它键。</summary>
        public static void WriteValue(string key, string value)
        {
            if (SuppressWrites) return;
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
                            if (line.TrimStart().StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))
                            {
                                if (!replaced) { lines.Add(key + "=" + value); replaced = true; }
                                continue;
                            }
                            if (line.Trim().Length > 0) lines.Add(line);
                        }
                    }
                    if (!replaced) lines.Add(key + "=" + value);
                    File.WriteAllLines(path, lines.ToArray(), new UTF8Encoding(false));
                }
                catch (Exception) { }
            }
        }

        /// <summary>
        /// JPEG 质量级别：-1 = 无损（不通告质量级别，Tight 只走 basic/palette/fill/gradient）；
        /// 0..9 = 有损，引擎实际用的 JPEG quality 是 L*10+5（见 TightEncoder::sendJpegRect）。
        /// </summary>
        public static int JpegQualityLevel
        {
            get
            {
                string v = ReadValue("quality");
                if (string.IsNullOrEmpty(v)) return -1;
                switch (v.ToLowerInvariant())
                {
                    case "high": return 9;
                    case "medium": return 7;
                    case "low": return 5;
                    default: return -1;
                }
            }
        }

        /// <summary>按主机的画质：该主机单独设置优先，否则用全局默认（当作新机器的初始值）。</summary>
        public static int JpegQualityLevelFor(string address)
        {
            int perHost = HostPrefs.ReadQuality(address);
            return perHost == HostPrefs.Unset ? JpegQualityLevel : perHost;
        }

        public static string QualityNameFor(string address)
        {
            return HostPrefs.LevelName(JpegQualityLevelFor(address));
        }

        public static string QualityName
        {
            get
            {
                int q = JpegQualityLevel;
                if (q < 0) return "无损";
                if (q >= 9) return "高";
                if (q >= 7) return "中";
                return "低";
            }
        }

        public static int ReadFps()
        {
            try
            {
                if (!File.Exists(FilePath)) return 0;
                foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    if (line.Substring(0, i).Trim() != FpsKey) continue;
                    int v;
                    if (!int.TryParse(line.Substring(i + 1).Trim(), out v)) return 0;
                    return (v == 30 || v == 60) ? v : 0;
                }
            }
            catch (Exception) { }
            return 0;
        }

        public static void WriteFps(int fps)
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
                        if (line.TrimStart().StartsWith(FpsKey + "=", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!replaced) { lines.Add(FpsKey + "=" + fps); replaced = true; }
                            continue;
                        }
                        if (line.Trim().Length > 0) lines.Add(line);
                    }
                }
                if (!replaced) lines.Add(FpsKey + "=" + fps);
                File.WriteAllLines(path, lines.ToArray(), new UTF8Encoding(false));
            }
            catch (Exception) { }
        }

        /// <summary>扩展屏“清晰优先”：停手约 400ms 就补无损 PNG；关闭则 1500ms。</summary>
        public static bool ReadExtendSharp()
        {
            try
            {
                if (!File.Exists(FilePath)) return true;
                foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    if (line.Substring(0, i).Trim() != ExtendSharpKey) continue;
                    return line.Substring(i + 1).Trim() != "0";
                }
            }
            catch (Exception) { }
            return true;
        }

        public static void WriteExtendSharp(bool sharp)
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
                        if (line.TrimStart().StartsWith(ExtendSharpKey + "=",
                            StringComparison.OrdinalIgnoreCase))
                        {
                            if (!replaced)
                            {
                                lines.Add(ExtendSharpKey + "=" + (sharp ? "1" : "0"));
                                replaced = true;
                            }
                            continue;
                        }
                        if (line.Trim().Length > 0) lines.Add(line);
                    }
                }
                if (!replaced) lines.Add(ExtendSharpKey + "=" + (sharp ? "1" : "0"));
                File.WriteAllLines(path, lines.ToArray(), new UTF8Encoding(false));
            }
            catch (Exception) { }
        }
    }
}
