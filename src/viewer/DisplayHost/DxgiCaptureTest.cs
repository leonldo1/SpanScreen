using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace NewLanVncViewer
{
    /// <summary>DXGI 单屏抓取 + JPEG 计时测试（隐藏 CLI，用于 5A 原型验证）。</summary>
    internal static class DxgiCaptureTest
    {
        public static int Run(int seconds)
        {
            List<string> lines = new List<string>();
            Rectangle vdd = Rectangle.Empty;
            foreach (Screen s in Screen.AllScreens)
                if (s.Bounds.X >= 3000) vdd = s.Bounds;
            if (vdd.Width <= 0) { lines.Add("no vdd screen"); Write(lines); return 1; }

            int rc = DxgiCapture.Start(vdd.Left, vdd.Top, vdd.Width, vdd.Height, 80, 1.0);
            lines.Add("start rc=" + rc + " vdd=" + vdd);
            if (rc != 0) { Write(lines); return 2; }

            byte[] buf = new byte[4 * 1024 * 1024];
            byte[] best = null;
            int frames = 0, maxLen = 0;
            long bytes = 0;
            DateTime start = DateTime.Now;
            try
            {
                while ((DateTime.Now - start).TotalSeconds < Math.Max(1, seconds))
                {
                    int len, w, h;
                    int fr = DxgiCapture.Frame(buf, buf.Length, out len, out w, out h, 200);
                    if (fr == 1) continue;
                    if (fr != 0) { lines.Add("frame rc=" + fr); break; }
                    frames++;
                    bytes += len;
                    if (len > maxLen)
                    {
                        maxLen = len;
                        best = new byte[len];
                        Buffer.BlockCopy(buf, 0, best, 0, len);
                    }
                }
            }
            finally { DxgiCapture.Stop(); }

            if (best != null && best.Length > 0)
            {
                try
                {
                    string dir = Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                    Directory.CreateDirectory(dir);
                    File.WriteAllBytes(Path.Combine(dir, "dxgiframe.jpg"), best);
                }
                catch (Exception) { }
            }

            double sec = (DateTime.Now - start).TotalSeconds;
            lines.Add("frames=" + frames + " fps=" + (frames / sec).ToString("F1") +
                " avgKB=" + (frames > 0 ? bytes / frames / 1024 : 0) +
                " maxKB=" + (maxLen / 1024));
            Write(lines);
            return frames > 0 ? 0 : 3;
        }

        static void Write(List<string> lines)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                Directory.CreateDirectory(dir);
                File.WriteAllLines(Path.Combine(dir, "dxgitest.txt"),
                    lines.ToArray(), new UTF8Encoding(false));
            }
            catch (Exception) { }
        }
    }
}
