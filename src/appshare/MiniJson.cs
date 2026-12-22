using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NewLanVnc.AppShare
{
    /// <summary>
    /// 零依赖纯 C# 5 JSON 解析与序列化器（RFC 8259 子集，满足 MCP JSON-RPC 2.0 全部需求）。
    /// 对象映射为 Dictionary&lt;string, object&gt;，数组映射为 List&lt;object&gt;，数字映射为 long 或 double。
    /// </summary>
    internal static class MiniJson
    {
        public static object Parse(string json)
        {
            if (json == null) return null;
            int idx = 0;
            SkipWs(json, ref idx);
            if (idx >= json.Length) return null;
            object val = ParseValue(json, ref idx, 0);
            SkipWs(json, ref idx);
            if (idx < json.Length) throw new FormatException("Unexpected trailing JSON content");
            return val;
        }

        public static Dictionary<string, object> ParseObject(string json)
        {
            return Parse(json) as Dictionary<string, object>;
        }

        public static string Serialize(object obj)
        {
            StringBuilder sb = new StringBuilder(256);
            WriteValue(sb, obj);
            return sb.ToString();
        }

        public static string GetString(Dictionary<string, object> d, string key, string defVal = "")
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return defVal;
            return v.ToString();
        }

        public static int GetInt(Dictionary<string, object> d, string key, int defVal = 0)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return defVal;
            if (v is long)
            {
                long lv = (long)v;
                return (lv >= int.MinValue && lv <= int.MaxValue) ? (int)lv : defVal;
            }
            if (v is int) return (int)v;
            if (v is double)
            {
                double dv = (double)v;
                if (double.IsNaN(dv) || double.IsInfinity(dv) || dv < int.MinValue || dv > int.MaxValue) return defVal;
                return (int)dv;
            }
            int n;
            return int.TryParse(v.ToString(), out n) ? n : defVal;
        }

        public static long GetLong(Dictionary<string, object> d, string key, long defVal = 0)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return defVal;
            if (v is long) return (long)v;
            if (v is int) return (int)v;
            if (v is double)
            {
                double dv = (double)v;
                if (double.IsNaN(dv) || double.IsInfinity(dv) || dv < long.MinValue || dv > long.MaxValue) return defVal;
                return (long)dv;
            }
            long n;
            return long.TryParse(v.ToString(), out n) ? n : defVal;
        }

        public static bool GetBool(Dictionary<string, object> d, string key, bool defVal = false)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return defVal;
            if (v is bool) return (bool)v;
            bool b;
            return bool.TryParse(v.ToString(), out b) ? b : defVal;
        }

        public static Dictionary<string, object> GetObject(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v)) return null;
            return v as Dictionary<string, object>;
        }

        static void SkipWs(string s, ref int i)
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\uFEFF') i++;
                else break;
            }
        }

        static object ParseValue(string s, ref int i, int depth)
        {
            if (depth > 64) throw new FormatException("JSON nesting too deep");
            SkipWs(s, ref i);
            if (i >= s.Length) throw new FormatException("Unexpected end of JSON");
            char c = s[i];
            if (c == '{') return ParseObj(s, ref i, depth + 1);
            if (c == '[') return ParseArr(s, ref i, depth + 1);
            if (c == '"') return ParseStr(s, ref i);
            if (c == 't') { Expect(s, ref i, "true"); return true; }
            if (c == 'f') { Expect(s, ref i, "false"); return false; }
            if (c == 'n') { Expect(s, ref i, "null"); return null; }
            if (c == '-' || (c >= '0' && c <= '9')) return ParseNum(s, ref i);
            throw new FormatException("Unexpected JSON char: " + c);
        }

        static Dictionary<string, object> ParseObj(string s, ref int i, int depth)
        {
            i++; // '{'
            Dictionary<string, object> d = new Dictionary<string, object>();
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return d; }
            while (true)
            {
                SkipWs(s, ref i);
                if (i >= s.Length || s[i] != '"') throw new FormatException("Expected JSON string key");
                string k = ParseStr(s, ref i);
                SkipWs(s, ref i);
                if (i >= s.Length || s[i] != ':') throw new FormatException("Expected ':'");
                i++;
                object val = ParseValue(s, ref i, depth);
                d[k] = val;
                SkipWs(s, ref i);
                if (i >= s.Length) throw new FormatException("Unterminated object");
                if (s[i] == '}') { i++; return d; }
                if (s[i] != ',') throw new FormatException("Expected ',' or '}'");
                i++;
            }
        }

        static List<object> ParseArr(string s, ref int i, int depth)
        {
            i++; // '['
            List<object> list = new List<object>();
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return list; }
            while (true)
            {
                list.Add(ParseValue(s, ref i, depth));
                SkipWs(s, ref i);
                if (i >= s.Length) throw new FormatException("Unterminated array");
                if (s[i] == ']') { i++; return list; }
                if (s[i] != ',') throw new FormatException("Expected ',' or ']'");
                i++;
            }
        }

        static string ParseStr(string s, ref int i)
        {
            i++; // '"'
            StringBuilder sb = new StringBuilder();
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c == '\\')
                {
                    if (i >= s.Length) throw new FormatException("Unterminated escape");
                    char e = s[i++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (i + 4 > s.Length) throw new FormatException("Short \\u escape");
                            ushort code = ushort.Parse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                            sb.Append((char)code);
                            i += 4;
                            break;
                        default:
                            sb.Append(e);
                            break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            throw new FormatException("Unterminated string");
        }

        static object ParseNum(string s, ref int i)
        {
            int start = i;
            bool isFloat = false;
            if (s[i] == '-') i++;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
            if (i < s.Length && s[i] == '.')
            {
                isFloat = true;
                i++;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
            }
            if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
            {
                isFloat = true;
                i++;
                if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
            }
            string raw = s.Substring(start, i - start);
            if (!isFloat)
            {
                long lv;
                if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out lv))
                    return lv;
            }
            double dv;
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out dv) ||
                double.IsNaN(dv) || double.IsInfinity(dv))
                throw new FormatException("JSON number out of range: " + raw);
            return dv;
        }

        static void Expect(string s, ref int i, string lit)
        {
            if (i + lit.Length > s.Length || string.CompareOrdinal(s, i, lit, 0, lit.Length) != 0)
                throw new FormatException("Expected " + lit);
            i += lit.Length;
        }

        static void WriteValue(StringBuilder sb, object v)
        {
            if (v == null) { sb.Append("null"); return; }
            if (v is bool) { sb.Append((bool)v ? "true" : "false"); return; }
            if (v is string) { WriteStr(sb, (string)v); return; }
            if (v is int || v is long || v is short || v is byte || v is uint || v is ulong)
            {
                sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture));
                return;
            }
            if (v is double)
            {
                double dv = (double)v;
                sb.Append((double.IsNaN(dv) || double.IsInfinity(dv)) ? "null" : dv.ToString(CultureInfo.InvariantCulture));
                return;
            }
            if (v is float)
            {
                float fv = (float)v;
                sb.Append((float.IsNaN(fv) || float.IsInfinity(fv)) ? "null" : fv.ToString(CultureInfo.InvariantCulture));
                return;
            }
            if (v is decimal)
            {
                sb.Append(((decimal)v).ToString(CultureInfo.InvariantCulture));
                return;
            }
            IDictionary<string, object> dict = v as IDictionary<string, object>;
            if (dict != null)
            {
                sb.Append('{');
                bool first = true;
                foreach (KeyValuePair<string, object> kv in dict)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteStr(sb, kv.Key);
                    sb.Append(':');
                    WriteValue(sb, kv.Value);
                }
                sb.Append('}');
                return;
            }
            IEnumerable arr = v as IEnumerable;
            if (arr != null)
            {
                sb.Append('[');
                bool first = true;
                foreach (object item in arr)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteValue(sb, item);
                }
                sb.Append(']');
                return;
            }
            WriteStr(sb, v.ToString());
        }

        static void WriteStr(StringBuilder sb, string s)
        {
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)c);
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
