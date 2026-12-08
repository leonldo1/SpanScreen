using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NewLanVncViewer
{
    /// <summary>隐藏自检：释放内置引擎、启动、用 Plain RFB 连接读桌面尺寸，再停止/恢复配置。</summary>
    internal static class HostEngineTest
    {
        public static int Run()
        {
            List<string> lines = new List<string>();
            HostEngine engine = new HostEngine();
            RfbClient client = null;
            try
            {
                string error;
                if (!engine.Start(out error))
                {
                    lines.Add("FAIL start " + error);
                    Write(lines);
                    return 1;
                }
                lines.Add("PASS start port=" + engine.Port);
                client = new RfbClient("127.0.0.1", engine.Port, engine.Password);
                client.Plain = true;
                client.PipelineEnabled = true;
                int frames = 0;
                client.FrameUpdated += delegate { System.Threading.Interlocked.Increment(ref frames); };
                client.Connect();
                lines.Add("PASS screen=" + client.Width + "x" + client.Height);
                lines.Add("PASS desktop=" + client.DesktopName);

                // 等一帧完整提交，确认 UI 侧读的 DisplayPixels 真的被更新，
                // 而不是只有解码缓冲 Pixels 有内容（整帧提交回归）。
                System.Threading.Thread.Sleep(1200);
                bool nonZero = false;
                lock (client.Framebuffer.Sync)
                {
                    byte[] dp = client.Framebuffer.DisplayPixels;
                    if (dp != null)
                    {
                        for (int i = 0; i < dp.Length; i += 4096)
                            if (dp[i] != 0) { nonZero = true; break; }
                    }
                }
                lines.Add((frames > 0 ? "PASS" : "FAIL") + " frames=" + frames);
                lines.Add((nonZero ? "PASS" : "FAIL") + " displaypixels");
                if (frames <= 0 || !nonZero) return 3;
                try { client.Dispose(); } catch (Exception) { }
                client = null;
                engine.Stop();
                lines.Add("PASS stop");
                Write(lines);
                return 0;
            }
            catch (Exception e)
            {
                lines.Add("FAIL exception " + e);
                Write(lines);
                return 2;
            }
            finally
            {
                if (client != null) { try { client.Dispose(); } catch (Exception) { } }
                try { engine.Dispose(); } catch (Exception) { }
            }
        }

        static void Write(List<string> lines)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                Directory.CreateDirectory(dir);
                File.WriteAllLines(Path.Combine(dir, "hostenginetest.txt"),
                    lines.ToArray(), new UTF8Encoding(false));
            }
            catch (Exception) { }
            Log.Write("host engine test: " + string.Join("; ", lines.ToArray()));
        }
    }
}
