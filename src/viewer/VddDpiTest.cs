using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NewLanVncViewer
{
    /// <summary>隐藏自检：在 VDD 上按“先排屏、再设 DPI”验证 2160×1440@200%。</summary>
    internal static class VddDpiTest
    {
        public static int Run(int width, int height, int percent)
        {
            List<string> lines = new List<string>();
            bool ok = false;
            try
            {
                if (!VddController.IsDevicePresent())
                {
                    lines.Add("FAIL device not present");
                }
                else
                {
                    bool ensure = VddController.EnsureDisplay(width, height, 8);
                    lines.Add("ensure=" + ensure);
                    int pct = 0;
                    ok = ensure && VddController.PrepareNativeDpi(width, height, percent, out pct);
                    lines.Add("prepare ok=" + ok + " pct=" + pct + " target=" + percent);
                    System.Drawing.Rectangle? b = VddController.GetVddBounds();
                    lines.Add("bounds=" + (b.HasValue ? b.Value.ToString() : "null"));
                    lines.Add("dpi=" + VddController.GetVddDpi());
                }
            }
            catch (Exception e)
            {
                lines.Add("FAIL exception " + e.Message);
            }
            finally
            {
                try { VddController.DisableDisplay(); } catch (Exception) { }
            }
            lines.Add(ok ? "VDD_DPI_TEST_OK" : "VDD_DPI_TEST_FAIL");
            Write(lines);
            return ok ? 0 : 1;
        }

        static void Write(List<string> lines)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                Directory.CreateDirectory(dir);
                File.WriteAllLines(Path.Combine(dir, "vdddpitest.txt"),
                    lines.ToArray(), new UTF8Encoding(false));
            }
            catch (Exception) { }
            Log.Write("vdd dpi test: " + string.Join("; ", lines.ToArray()));
        }
    }
}
