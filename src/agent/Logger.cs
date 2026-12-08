using System;
using System.IO;
using System.Text;

namespace NewLanVnc
{
    internal static class Log
    {
        static readonly object Lk = new object();
        static string _path;
        static string _auditPath;

        public static void Init(string path)
        {
            _path = path;
            // 审计单独一个文件：运维可以直接采集/用 jq 解析，人读日志仍保持原来的中文行。
            try
            {
                string dir = Path.GetDirectoryName(path);
                _auditPath = string.IsNullOrEmpty(dir) ? "audit.log" : Path.Combine(dir, "audit.log");
            }
            catch (Exception) { _auditPath = null; }
        }

        public static void Info(string msg)
        {
            WriteLine(_path,
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss,fff") + " " + msg,
                2 * 1024 * 1024);
        }

        /// <summary>
        /// 结构化审计：JSON Lines，一行一个事件。键值成对传入，例如
        /// <c>Log.Audit("session_open", "ip", ip, "sni", sni, "port", port)</c>。
        /// 不改变原有 Info 日志格式。
        /// </summary>
        public static void Audit(string evt, params object[] kv)
        {
            if (_auditPath == null) return;
            try
            {
                StringBuilder sb = new StringBuilder(192);
                sb.Append("{\"ts\":");
                AppendJson(sb, DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff"));
                sb.Append(",\"event\":");
                AppendJson(sb, evt);
                for (int i = 0; i + 1 < kv.Length; i += 2)
                {
                    sb.Append(',');
                    AppendJson(sb, Convert.ToString(kv[i]));
                    sb.Append(':');
                    object v = kv[i + 1];
                    if (v is int || v is long || v is short || v is byte || v is uint)
                        sb.Append(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture));
                    else if (v is bool)
                        sb.Append(((bool)v) ? "true" : "false");
                    else if (v is double || v is float)
                        sb.Append(Convert.ToDouble(v).ToString("F0", System.Globalization.CultureInfo.InvariantCulture));
                    else
                        AppendJson(sb, Convert.ToString(v));
                }
                sb.Append('}');
                WriteLine(_auditPath, sb.ToString(), 8 * 1024 * 1024);
            }
            catch (Exception) { }
        }

        static void WriteLine(string path, string line, long rotateBytes)
        {
            if (path == null) return;
            try
            {
                lock (Lk)
                {
                    Rotate(path, rotateBytes);
                    File.AppendAllText(path, line + Environment.NewLine, new UTF8Encoding(false));
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (Exception) { }
        }

        /// <summary>超过阈值时滚动为 .1，避免日志无限增长。</summary>
        static void Rotate(string path, long limit)
        {
            try
            {
                FileInfo fi = new FileInfo(path);
                if (!fi.Exists || fi.Length < limit) return;
                string old = path + ".1";
                try { if (File.Exists(old)) File.Delete(old); } catch (Exception) { }
                try { File.Move(path, old); } catch (Exception) { }
            }
            catch (Exception) { }
        }

        static void AppendJson(StringBuilder sb, string s)
        {
            if (s == null) { sb.Append("\"\""); return; }
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
