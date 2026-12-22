using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace NewLanVnc
{
    /// <summary>
    /// 矢量图标集：24×24 网格、1.6px 描边、圆头圆角、跟随文字颜色。
    /// 路径数据与设计稿 icons.js 一一对应（同一份数据两边各存一份，改动时要同步）。
    ///
    /// 为什么不用图标字体 / emoji：
    /// Win7 没有 Segoe MDL2，emoji 在不同系统上长得不一样；直接喂给 WPF 的 Path 最稳。
    /// </summary>
    internal static class Icons
    {
        static readonly Dictionary<string, string> Paths = new Dictionary<string, string>
        {
            // ---- 通用 ----
            { "x", "M6 6l12 12M18 6L6 18" },
            { "check", "M5 12.5l4.5 4.5L19 7.5" },
            { "plus", "M12 5v14M5 12h14" },
            { "minus", "M5 12h14" },
            { "more", "M6 10.8a1.2 1.2 0 1 0 0 2.4a1.2 1.2 0 1 0 0-2.4zM12 10.8a1.2 1.2 0 1 0 0 2.4a1.2 1.2 0 1 0 0-2.4zM18 10.8a1.2 1.2 0 1 0 0 2.4a1.2 1.2 0 1 0 0-2.4z" },
            { "menu", "M4 7h16M4 12h16M4 17h16" },
            { "search", "M11 4.5a6.5 6.5 0 1 0 0 13 6.5 6.5 0 0 0 0-13zM16 16l4.5 4.5" },
            { "settings", "M4 7h9M18 7h2M4 17h3M12 17h8M16 5.2a1.8 1.8 0 1 0 0 3.6 1.8 1.8 0 0 0 0-3.6zM9.2 15.2a1.8 1.8 0 1 0 0 3.6 1.8 1.8 0 0 0 0-3.6z" },
            { "refresh", "M20 12a8 8 0 1 1-2.6-5.9M20 4v5h-5" },
            { "copy", "M9 9h11v11H9zM5 15V4h11" },
            { "trash", "M4 7h16M9 7V4h6v3M6.5 7l1 13h9l1-13M10 11v6M14 11v6" },
            { "edit", "M4 20l1-4L16 5l3 3L8 19z" },
            { "open", "M14 5h5v5M19 5l-8 8M11 6H6v12h12v-5" },
            { "folder", "M3 6h6l2 2h10v11H3z" },
            { "file", "M6 3h8l5 5v13H6zM14 3v5h5" },
            { "link", "M10 14a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1 1M14 10a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1-1" },
            { "unlink", "M10 14a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1 1M14 10a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1-1M4 4l16 16" },
            { "chevron-down", "M6 9l6 6 6-6" },
            { "chevron-right", "M9 6l6 6-6 6" },
            { "arrow-right", "M5 12h14M13 6l6 6-6 6" },
            { "arrow-left", "M19 12H5M11 6l-6 6 6 6" },
            { "upload", "M12 16V5M7 10l5-5 5 5M5 19h14" },
            { "download", "M12 5v11M7 11l5 5 5-5M5 19h14" },
            { "filter", "M4 5h16l-6 7v7l-4-2v-5z" },
            { "tag", "M3 12V4h8l10 10-8 8zM7.5 7.5h.01" },
            { "star", "M12 4l2.5 5.2 5.5.7-4 3.9 1 5.5-5-2.7-5 2.7 1-5.5-4-3.9 5.5-.7z" },
            { "clock", "M12 3.5a8.5 8.5 0 1 0 0 17 8.5 8.5 0 0 0 0-17zM12 7.5V12l3 2" },
            { "bell", "M6 16v-5a6 6 0 0 1 12 0v5l2 2H4zM10 20a2 2 0 0 0 4 0" },
            { "user", "M12 4.5a3.5 3.5 0 1 0 0 7 3.5 3.5 0 0 0 0-7zM5 20a7 7 0 0 1 14 0" },
            { "grid", "M4 4h7v7H4zM13 4h7v7h-7zM4 13h7v7H4zM13 13h7v7h-7z" },
            { "list", "M8 6h12M8 12h12M8 18h12M4 6h.01M4 12h.01M4 18h.01" },
            { "info", "M12 3.5a8.5 8.5 0 1 0 0 17 8.5 8.5 0 0 0 0-17zM12 11v6M12 7.5h.01" },
            { "warning", "M12 4l9 16H3zM12 10v4.5M12 17.5h.01" },
            { "help", "M12 3.5a8.5 8.5 0 1 0 0 17 8.5 8.5 0 0 0 0-17zM9.6 9.3a2.5 2.5 0 1 1 3.6 2.3c-.8.5-1.2 1-1.2 2M12 16.8h.01" },
            { "sun", "M12 6.5a5.5 5.5 0 1 0 0 11 5.5 5.5 0 0 0 0-11zM12 2v2M12 20v2M4.9 4.9l1.4 1.4M17.7 17.7l1.4 1.4M2 12h2M20 12h2M4.9 19.1l1.4-1.4M17.7 6.3l1.4-1.4" },
            { "moon", "M20 14.5A8.5 8.5 0 1 1 9.5 4a7 7 0 0 0 10.5 10.5z" },

            // ---- 安全 ----
            { "shield", "M12 3l7 3v6c0 4.2-2.9 7.4-7 9-4.1-1.6-7-4.8-7-9V6z" },
            { "shield-check", "M12 3l7 3v6c0 4.2-2.9 7.4-7 9-4.1-1.6-7-4.8-7-9V6zM8.8 12l2.3 2.3 4.2-4.3" },
            { "lock", "M6 11h12v9H6zM8.5 11V8a3.5 3.5 0 0 1 7 0v3" },
            { "key", "M8 11.5a3.5 3.5 0 1 0 0 7 3.5 3.5 0 0 0 0-7zM10.5 12.5L19 4M16 7l2.5 2.5M13.5 9.5l2 2" },
            { "eye", "M2.5 12S6 5.5 12 5.5 21.5 12 21.5 12 18 18.5 12 18.5 2.5 12 2.5 12zM12 9a3 3 0 1 0 0 6 3 3 0 0 0 0-6z" },
            { "eye-off", "M2.5 12S6 5.5 12 5.5c1.5 0 2.9.4 4.1 1M21.5 12s-1.7 3-4.5 4.9M9.9 5.6A9.6 9.6 0 0 1 12 5.5M4 4l16 16M9.9 9.9a3 3 0 0 0 4.2 4.2" },

            // ---- 主机 / 连接 ----
            { "monitor", "M3 5h18v11H3zM9 20h6M12 16v4" },
            { "displays", "M3 6h11v9H3zM14 9h7v9h-7z" },
            { "power", "M12 4v7M7.5 7a7 7 0 1 0 9 0" },
            { "wifi", "M4 9.5a12 12 0 0 1 16 0M7 13a8 8 0 0 1 10 0M10 16.5a4 4 0 0 1 4 0M12 19.5h.01" },
            { "pointer", "M6 3l12 9-5.5 1L15 19l-2.5 1.2-2.4-6L6 17z" },
            { "history", "M4 12a8 8 0 1 0 2.6-5.9M4 4v5h5M12 8v4l3 2" },

            // ---- 远程控制窗 ----
            { "fullscreen", "M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5" },
            { "fullscreen-exit", "M9 4v5H4M15 4v5h5M9 20v-5H4M15 20v-5h5" },
            { "fit", "M4 8V4h4M20 8V4h-4M4 16v4h4M20 16v4h-4M9 9h6v6H9z" },
            { "fill", "M4 4l5 5M20 4l-5 5M4 20l5-5M20 20l-5-5M9 9h6v6H9z" },
            { "zoom-in", "M11 4.5a6.5 6.5 0 1 0 0 13 6.5 6.5 0 0 0 0-13zM16 16l4.5 4.5M8.5 11h5M11 8.5v5" },
            { "zoom-out", "M11 4.5a6.5 6.5 0 1 0 0 13 6.5 6.5 0 0 0 0-13zM16 16l4.5 4.5M8.5 11h5" },
            { "keyboard", "M3 7h18v10H3zM7 11h.01M10.5 11h.01M14 11h.01M17 11h.01M8 14.5h8" },
            { "clipboard", "M9 4h6v3H9zM9 5H6v15h12V5h-3M9 11h6M9 14h6" },
            { "chat", "M4 5h16v11H10l-6 4z" },
            { "volume", "M11 5L6 9H3v6h3l5 4V5zM15.5 8.5a5 5 0 0 1 0 7M18.5 5.5a9 9 0 0 1 0 13" },
            { "mic", "M12 3a3 3 0 0 0-3 3v6a3 3 0 0 0 6 0V6a3 3 0 0 0-3-3zM5 11a7 7 0 0 0 14 0M12 18v3M9 21h6" },
            { "mic-off", "M9 9v3a3 3 0 0 0 5.1 2.1M15 10V6a3 3 0 0 0-5.4-1.8M5 11a7 7 0 0 0 11.6 5.3M19 11a7 7 0 0 1-.4 2.3M12 18v3M9 21h6M3 3l18 18" },
            { "image", "M4 5h16v14H4zM4 16l5-5 4 4 3-3 4 4M9 8.2a1.3 1.3 0 1 0 0 .01z" },
            { "stats", "M5 20v-9M12 20V5M19 20v-6" },
            { "sidebar", "M3 5h18v14H3zM9 5v14" },
            { "window", "M3 5h18v14H3zM3 9h18" },
            { "pin", "M9 4h6l-1 6 3 3H7l3-3zM12 13v7" },
            { "cursor-off", "M6 3l12 9-5.5 1L15 19l-2.5 1.2-2.4-6L6 17zM4 4l16 16" },
            { "hd", "M3 6h18v12H3zM7 10v4M7 12h2.2a1 1 0 0 1 0 2H7M13 10v4h1.6a2 2 0 0 0 0-4z" },

            // ---- 聊天 / 文件 ----
            { "send", "M21 3L10.5 13.5M21 3l-6.5 18-4-7.5L3 9.5z" },
            { "paperclip", "M20 11.5l-8.3 8.3a4.5 4.5 0 0 1-6.4-6.4l8.6-8.6a3 3 0 0 1 4.2 4.2l-8.5 8.5a1.5 1.5 0 0 1-2.1-2.1l7.8-7.8" },
            { "play", "M8 5l11 7-11 7z" },
            { "stop", "M6 6h12v12H6z" },
            { "package", "M3 8l9-4 9 4v8l-9 4-9-4zM3 8l9 4 9-4M12 12v8" }
        };

        public static IEnumerable<string> Names { get { return Paths.Keys; } }

        public static bool TryGet(string name, out string data)
        {
            return Paths.TryGetValue(name, out data);
        }

        /// <summary>创建图标；未知名字退回 info（避免界面上出现空洞）。</summary>
        public static FrameworkElement Create(string name, double size, string brushToken = "text2")
        {
            string d;
            if (!Paths.TryGetValue(name, out d)) d = Paths["info"];

            Path p = new Path();
            p.Data = Geometry.Parse(d);
            p.Width = 24;
            p.Height = 24;
            p.Stretch = Stretch.Uniform;
            p.StrokeThickness = 1.6;
            p.StrokeStartLineCap = PenLineCap.Round;
            p.StrokeEndLineCap = PenLineCap.Round;
            p.StrokeLineJoin = PenLineJoin.Round;
            p.Fill = Brushes.Transparent;
            p.Stroke = Theme.Brush(brushToken);
            p.SnapsToDevicePixels = true;

            Viewbox vb = new Viewbox();
            vb.Width = size;
            vb.Height = size;
            vb.Stretch = Stretch.Uniform;
            vb.VerticalAlignment = VerticalAlignment.Center;
            vb.HorizontalAlignment = HorizontalAlignment.Left;
            vb.Child = p;
            return vb;
        }

        /// <summary>自检：把每个图标的路径都解析一遍，返回第一个失败的名字（全部成功返回 null）。</summary>
        public static string VerifyAll(out int count)
        {
            count = 0;
            foreach (KeyValuePair<string, string> kv in Paths)
            {
                count++;
                try { Geometry.Parse(kv.Value); }
                catch (Exception e) { return kv.Key + ": " + e.Message; }
            }
            return null;
        }
    }
}
