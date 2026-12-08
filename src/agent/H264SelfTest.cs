using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace NewLanVnc
{
    /// <summary>5B 离线自检：释放内嵌解码 DLL，解一个内置 IDR，验证 BGRA 输出。</summary>
    internal static class H264SelfTest
    {
        public static int Run()
        {
            List<string> lines = new List<string>();
            bool ok = true;
            try
            {
                bool ex = NativeDecoder.Ensure();
                lines.Add((ex ? "PASS" : "FAIL") + " native_extract");
                ok &= ex;

                if (ex)
                {
                    int rc = DisplayVideoDecoder.Start(2160, 1440);
                    lines.Add((rc == 0 ? "PASS" : "FAIL") + " decoder_start rc=" + rc);
                    ok &= rc == 0;

                    if (rc == 0)
                    {
                        byte[] au = ReadResource("NewLanVnc.native.test.h264");
                        bool have = au != null && au.Length > 0;
                        lines.Add((have ? "PASS" : "FAIL") + " test_au=" +
                            (au == null ? 0 : au.Length));
                        ok &= have;

                        if (have)
                        {
                            byte[] buf = new byte[2160 * 1440 * 4];
                            int ol, ow, oh;
                            int dr = DisplayVideoDecoder.Frame(au, au.Length, buf, buf.Length,
                                out ol, out ow, out oh);
                            bool dok = dr == 0 && ow == 2160 && oh == 1440 &&
                                ol == buf.Length;
                            lines.Add((dok ? "PASS" : "FAIL") + " decode rc=" + dr + " " +
                                ow + "x" + oh + " len=" + ol);
                            ok &= dok;
                        }
                        DisplayVideoDecoder.Stop();
                    }
                }
            }
            catch (Exception e)
            {
                lines.Add("FAIL exception " + e.Message);
                ok = false;
            }

            lines.Add(ok ? "H264_SELFTEST_OK" : "H264_SELFTEST_FAIL");
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                Directory.CreateDirectory(dir);
                File.WriteAllLines(Path.Combine(dir, "h264selftest.txt"),
                    lines.ToArray(), new UTF8Encoding(false));
            }
            catch (Exception) { }
            try { Log.Info("h264 selftest: " + string.Join("; ", lines.ToArray())); }
            catch (Exception) { }
            return ok ? 0 : 1;
        }

        static byte[] ReadResource(string name)
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (s == null) return null;
                using (MemoryStream ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            }
        }
    }
}
