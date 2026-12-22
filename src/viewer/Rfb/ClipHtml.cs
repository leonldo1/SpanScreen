using System;
using System.Text;

namespace NewLanVncViewer
{
    /// <summary>
    /// CF_HTML 的最小实现：Windows 剪贴板的 HTML 是带头的（Version/StartHTML/StartFragment…），
    /// 偏移量是 **UTF-8 字节**偏移而不是字符索引，所以取片段必须按字节切。
    /// 与被控端 ClipHtml.cs 是同一份逻辑的两份拷贝（两端目录要能独立分发）。
    /// </summary>
    internal static class ClipHtml
    {
        /// <summary>从完整 CF_HTML 里取 StartFragment/EndFragment 之间的片段；失败返回 null。</summary>
        public static string ExtractFragment(string cfHtml)
        {
            if (string.IsNullOrEmpty(cfHtml)) return null;
            int start = FindOffset(cfHtml, "StartFragment:");
            int end = FindOffset(cfHtml, "EndFragment:");
            if (start < 0 || end <= start) return null;
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(cfHtml);
                if (end > bytes.Length) return null;
                return Encoding.UTF8.GetString(bytes, start, end - start);
            }
            catch (Exception) { return null; }
        }

        /// <summary>把片段包成标准 CF_HTML（头部数字固定 10 位，方便回填偏移）。</summary>
        public static string Build(string fragment)
        {
            const string head =
                "Version:0.9\r\n" +
                "StartHTML:{0}\r\n" +
                "EndHTML:{1}\r\n" +
                "StartFragment:{2}\r\n" +
                "EndFragment:{3}\r\n";
            const string prefix = "<html><body><!--StartFragment-->";
            const string suffix = "<!--EndFragment--></body></html>";

            string placeholder = string.Format(head, "0000000000", "0000000000", "0000000000", "0000000000");
            int startHtml = Encoding.UTF8.GetByteCount(placeholder);
            int startFragment = startHtml + Encoding.UTF8.GetByteCount(prefix);
            int endFragment = startFragment + Encoding.UTF8.GetByteCount(fragment);
            int endHtml = endFragment + Encoding.UTF8.GetByteCount(suffix);

            return string.Format(head,
                startHtml.ToString("D10"), endHtml.ToString("D10"),
                startFragment.ToString("D10"), endFragment.ToString("D10"))
                + prefix + fragment + suffix;
        }

        static int FindOffset(string s, string key)
        {
            // AG-20: 只在 CF_HTML 头部区段（正文 '<' 之前且上限 2KB）按行首匹配，并用 long 累加防 int 溢出。
            int headerEnd = Math.Min(s.Length, 2048);
            int htmlPos = s.IndexOf('<', 0, headerEnd);
            if (htmlPos >= 0) headerEnd = htmlPos;
            int search = 0;
            int i = -1;
            while (search < headerEnd)
            {
                int idx = s.IndexOf(key, search, headerEnd - search, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return -1;
                if (idx == 0 || s[idx - 1] == '\n' || s[idx - 1] == '\r')
                {
                    i = idx;
                    break;
                }
                search = idx + 1;
            }
            if (i < 0) return -1;
            i += key.Length;
            while (i < headerEnd && (s[i] == ' ' || s[i] == '\t')) i++;
            long value = 0;
            bool any = false;
            while (i < headerEnd && s[i] >= '0' && s[i] <= '9')
            {
                value = value * 10 + (s[i] - '0');
                if (value > 64L * 1024 * 1024) return -1;
                i++;
                any = true;
            }
            return any ? (int)value : -1;
        }
    }
}
