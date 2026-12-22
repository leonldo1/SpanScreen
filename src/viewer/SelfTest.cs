using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NewLanVncViewer
{
    internal static class SelfTest
    {
        public static int Run(string host, string portText, string password, int soakSeconds)
        {
            int port;
            if (!int.TryParse(portText, out port))
            {
                WriteFile(new string[] { "FAIL 端口无效", "SELFTEST_FAIL" });
                return 2;
            }

            List<string> lines = new List<string>();
            bool vectorOk = CheckVector();
            lines.Add((vectorOk ? "PASS" : "FAIL") + " des vector");

            RfbClient client = null;
            bool connected = false;
            bool frameOk = false;
            int frames = 0;
            int nonZero = 0;
            string disc = null;
            try
            {
                client = new RfbClient(host, port, password);
                // 无头自检没有 UI 可核对指纹：用显式环境变量代替人工确认，
                // 指纹不匹配仍然拒绝（不是静默信任）。
                string expectFp = Environment.GetEnvironmentVariable("NEWLANVNC_TRUST_FP");
                if (!string.IsNullOrEmpty(expectFp))
                {
                    string want = expectFp.Replace(" ", "").Replace(":", "");
                    client.FirstUseConfirm = delegate(string addr, string fp)
                    {
                        return string.Equals(fp, want, StringComparison.OrdinalIgnoreCase);
                    };
                }
                else
                {
                    client.FirstUseConfirm = delegate(string addr, string fp)
                    {
                        lines.Add("FAIL 首次连接需要核对指纹；设置 NEWLANVNC_TRUST_FP=<SHA256> 后重试。当前=" + fp);
                        return false;
                    };
                }
                ManualResetEvent got = new ManualResetEvent(false);
                client.FrameUpdated += delegate { Interlocked.Increment(ref frames); got.Set(); };
                client.Disconnected += delegate(string m) { disc = m; };
                client.Connect();
                connected = true;
                lines.Add("PASS tls fingerprint=" + client.TlsFingerprint + " firstUse=" + client.TlsFirstUse);
                lines.Add("PASS desktop " + client.Width + "x" + client.Height + " name=" + client.DesktopName);

                int duration = soakSeconds > 0 ? soakSeconds : 15;
                DateTime end = DateTime.Now.AddSeconds(duration);
                while (DateTime.Now < end)
                {
                    got.WaitOne(500);
                    got.Reset();
                    lock (client.Framebuffer.Sync)
                    {
                        byte[] px = client.Framebuffer.Pixels;
                        nonZero = 0;
                        for (int i = 0; i < px.Length; i += 97)
                            if (px[i] != 0) nonZero++;
                    }
                    if (nonZero > 0)
                    {
                        frameOk = true;
                        if (soakSeconds <= 0) break;
                    }
                }
                lines.Add((frameOk ? "PASS" : "FAIL") + " framebuffer pixels nonZeroSamples=" + nonZero);
#if DEBUG
                string dump = Environment.GetEnvironmentVariable("NEWLANVNC_TEST_DUMP");
                if (!string.IsNullOrEmpty(dump) && frameOk)
                {
                    try
                    {
                        DumpPng(client.Framebuffer, dump);
                        lines.Add("PASS dump " + dump);
                    }
                    catch (Exception e) { lines.Add("FAIL dump " + e.Message); }
                }
#endif
                lines.Add("PASS encoding " + client.EncodingSummary
                    + " hextile=" + client.HextileRects
                    + " raw=" + client.RawRects
                    + " copy=" + client.CopyRects
                    + " zrle=" + client.ZrleRects);
                if (soakSeconds > 0)
                {
                    bool alive = disc == null && frames >= 2;
                    lines.Add((alive ? "PASS" : "FAIL") + " soak " + soakSeconds + "s frames=" + frames
                        + (disc == null ? "" : " disconnected=" + disc));
                    frameOk = frameOk && alive;
                }
            }
            catch (Exception e)
            {
                lines.Add("FAIL " + e.Message);
            }
            finally
            {
                if (client != null) client.Dispose();
            }

            bool ok = vectorOk && connected && frameOk;
            lines.Add(ok ? "SELFTEST_OK" : "SELFTEST_FAIL");
            WriteFile(lines.ToArray());
            Log.Write("selftest: " + string.Join("; ", lines.ToArray()));
            return ok ? 0 : 1;
        }

        static bool CheckVector()
        {
            try
            {
                byte[] challenge = Hex("A489C9790FB7C3CE2E56868C788641FC");
                byte[] response = VncAuth.Response("AAAAAAAA", challenge);
                string hex = BitConverter.ToString(response).Replace("-", "");
                return hex == "D33BAD35B07EF500A82329749CEE9192";
            }
            catch (Exception) { return false; }
        }

        static void DumpPng(Framebuffer fb, string path)
        {
            lock (fb.Sync)
            {
                BitmapSource bmp = BitmapSource.Create(fb.Width, fb.Height, 96, 96,
                    PixelFormats.Bgr32, null, fb.Pixels, fb.Width * 4);
                bmp.Freeze();
                PngBitmapEncoder enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using (FileStream fs = File.Create(path)) enc.Save(fs);
            }
        }

        static byte[] Hex(string s)
        {
            byte[] b = new byte[s.Length / 2];
            for (int i = 0; i < b.Length; i++)
                b[i] = Convert.ToByte(s.Substring(i * 2, 2), 16);
            return b;
        }

        static void WriteFile(string[] lines)
        {
            WriteFile("selftest.txt", lines);
        }

        static void WriteFile(string name, string[] lines)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                Directory.CreateDirectory(dir);
                File.WriteAllLines(Path.Combine(dir, name), lines, new UTF8Encoding(false));
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 内置 VDD 包自检：只释放资源、校验哈希/签名、检测设备和管道；
        /// 不会安装驱动，也不改显示设置。用法：--vddselftest
        /// </summary>
        public static int RunVdd()
        {
            List<string> lines = new List<string>();
            bool ok = true;
            try
            {
                string dir = VddPackage.Ensure();
                lines.Add("PASS package " + dir);
                foreach (string f in new string[] { "MttVDD.dll", "MttVDD.inf", "mttvdd.cat" })
                {
                    string path = Path.Combine(dir, f);
                    lines.Add((File.Exists(path) ? "PASS" : "FAIL") + " file " + f);
                    if (!File.Exists(path)) ok = false;
                }
                try
                {
                    System.Security.Cryptography.X509Certificates.X509Certificate cert =
                        System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(
                            Path.Combine(dir, "MttVDD.dll"));
                    lines.Add("PASS signer " + cert.Subject);
                    if (cert.Subject.IndexOf("SignPath", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        lines.Add("FAIL unexpected signer");
                        ok = false;
                    }
                }
                catch (Exception e)
                {
                    lines.Add("FAIL signature " + e.Message);
                    ok = false;
                }

                bool present = VddController.IsDevicePresent();
                lines.Add("INFO device_present=" + present);
                lines.Add("INFO pipe_ping=" + VddController.Ping());
                foreach (string s in VddController.GetScreens())
                    lines.Add("INFO screen " + s);
                foreach (VddController.DisplayDevice d in VddController.EnumDisplays())
                    lines.Add("INFO display " + d.Name + " | " + d.String + " | " + d.Id);
            }
            catch (Exception e)
            {
                lines.Add("FAIL exception " + e.Message);
                ok = false;
            }
            lines.Add(ok ? "VDD_SELFTEST_OK" : "VDD_SELFTEST_FAIL");
            Log.Write("vdd selftest: " + string.Join("; ", lines.ToArray()));
            WriteFile("vddselftest.txt", lines.ToArray());
            return ok ? 0 : 1;
        }

        // ------------------------------------------------------------------
        // Tight 解码离线自检（不连服务器）：构造各类子编码的矩形数据喂给解码器。
        // 用法：SpanScreen控制端.exe --tightselftest
        // ------------------------------------------------------------------

        public static int RunTight()
        {
            List<string> lines = new List<string>();
            bool ok = true;
            try
            {
                ok &= CheckTight(lines, "fill", TestFill());
                ok &= CheckTight(lines, "copy", TestCopy(4, 4));
                ok &= CheckTight(lines, "copy_large_compactlen", TestCopy(32, 8));
                ok &= CheckTight(lines, "palette2", TestPalette2());
                ok &= CheckTight(lines, "palette8", TestPalette8());
                ok &= CheckTight(lines, "gradient", TestGradient());
                ok &= CheckTight(lines, "stream_reset", TestStreamReset());
                ok &= CheckTight(lines, "jpeg", TestJpeg());
                ok &= CheckTight(lines, "invalid_subencoding_rejected", TestTightInvalidSubencoding());
                ok &= CheckTight(lines, "zrle_run_overflow_rejected", TestZrleRunOverflow());
                ok &= CheckTight(lines, "framebuffer_resize_in_frame", TestFramebufferResizeInFrame());
                ok &= CheckTight(lines, "des_weak_key_parity", TestDesWeakKeyParity());
            }
            catch (Exception e)
            {
                lines.Add("FAIL exception " + e.Message);
                ok = false;
            }
            lines.Add(ok ? "TIGHT_SELFTEST_OK" : "TIGHT_SELFTEST_FAIL");
            Log.Write("tight selftest: " + string.Join("; ", lines.ToArray()));
            WriteFile("tightselftest.txt", lines.ToArray());
            return ok ? 0 : 1;
        }

        /// <summary>CF_HTML 编解码离线自检（字节偏移、无头字符串、多字节 UTF-8）。</summary>
        public static int RunClip()
        {
            List<string> lines = new List<string>();
            bool ok = true;
            try
            {
                string frag = "<b>中文</b> & <i>测试</i>";
                bool round = ClipHtml.ExtractFragment(ClipHtml.Build(frag)) == frag;
                lines.Add((round ? "PASS" : "FAIL") + " cliphtml_roundtrip");
                ok &= round;

                bool noHeader = ClipHtml.ExtractFragment("<b>no header</b>") == null;
                lines.Add((noHeader ? "PASS" : "FAIL") + " cliphtml_no_header");
                ok &= noHeader;

                // 中文是 3 字节/字，专门验证偏移按字节而不是字符算
                string big = new string('中', 2000);
                bool utf8 = ClipHtml.ExtractFragment(ClipHtml.Build(big)) == big;
                lines.Add((utf8 ? "PASS" : "FAIL") + " cliphtml_utf8_offsets");
                ok &= utf8;

                // AG-20: 忽略 HTML 正文内伪造的 StartFragment 以及超限整数溢出偏移
                string fakeBody = "Version:0.9\r\n<html><body>StartFragment:00000000\r\nEndFragment:00000005</body></html>";
                string hugeOff = "Version:0.9\r\nStartFragment:999999999999\r\nEndFragment:999999999999\r\n<html></html>";
                bool safeHtml = ClipHtml.ExtractFragment(fakeBody) == null && ClipHtml.ExtractFragment(hugeOff) == null;
                lines.Add((safeHtml ? "PASS" : "FAIL") + " cliphtml_header_only_and_overflow");
                ok &= safeHtml;
            }
            catch (Exception e)
            {
                lines.Add("FAIL exception " + e.Message);
                ok = false;
            }
            lines.Add(ok ? "CLIP_SELFTEST_OK" : "CLIP_SELFTEST_FAIL");
            Log.Write("clip selftest: " + string.Join("; ", lines.ToArray()));
            WriteFile("clipselftest.txt", lines.ToArray());
            return ok ? 0 : 1;
        }

        static bool CheckTight(List<string> lines, string name, bool ok)
        {
            lines.Add((ok ? "PASS " : "FAIL ") + "tight_" + name);
            return ok;
        }

        /// <summary>内存输入源：让解码器可以脱离网络被测试。</summary>
        sealed class ArraySource : ITightSource
        {
            readonly byte[] data;
            int pos;

            public ArraySource(byte[] d) { data = d; }

            public byte ReadByte()
            {
                if (pos >= data.Length) throw new IOException("测试数据不足");
                return data[pos++];
            }

            public void ReadExact(byte[] buf, int off, int count)
            {
                if (pos + count > data.Length) throw new IOException("测试数据不足");
                Buffer.BlockCopy(data, pos, buf, off, count);
                pos += count;
            }
        }

        static bool TestFill()
        {
            List<byte> d = new List<byte>();
            d.Add(0x80);              // 子编码 8 = fill
            d.Add(10); d.Add(20); d.Add(30);   // 线上 R,G,B
            Framebuffer fb = new Framebuffer(3, 2);
            new TightDecoder().Decode(new ArraySource(d.ToArray()), fb, 0, 0, 3, 2);
            uint want = (uint)(30 | 20 << 8 | 10 << 16);   // 内存 B,G,R
            return Pixel(fb, 0, 0) == want && Pixel(fb, 2, 1) == want;
        }

        /// <summary>basic + copy filter：像素数 ≥ 4（12 字节）时走 zlib 压缩路径。</summary>
        static bool TestCopy(int w, int h)
        {
            int area = w * h;
            byte[] raw = new byte[area * 3];
            for (int i = 0; i < area; i++)
            {
                raw[i * 3] = (byte)(i + 1);
                raw[i * 3 + 1] = (byte)(i + 2);
                raw[i * 3 + 2] = (byte)(i + 3);
            }
            List<byte> d = new List<byte>();
            d.Add(0x00);              // basic、流 0、无 filter
            byte[] z = Zlib(raw);
            AddCompact(d, z.Length);
            d.AddRange(z);

            Framebuffer fb = new Framebuffer(w, h);
            new TightDecoder().Decode(new ArraySource(d.ToArray()), fb, 0, 0, w, h);
            for (int i = 0; i < area; i++)
            {
                uint want = (uint)(raw[i * 3 + 2] | raw[i * 3 + 1] << 8 | raw[i * 3] << 16);
                if (Pixel(fb, i % w, i / w) != want) return false;
            }
            return true;
        }


        /// <summary>2 色调色板 + 每行按 8 像素对齐的位图。</summary>
        static bool TestPalette2()
        {
            int w = 8, h = 2;
            List<byte> d = new List<byte>();
            d.Add(0x50);              // filter 标志 + 流 1（子编码 5 = basic）
            d.Add(0x01);              // filter = palette
            d.Add(0x01);              // 颜色数 - 1 = 1 → 2 色
            d.Add(1); d.Add(2); d.Add(3);
            d.Add(4); d.Add(5); d.Add(6);
            d.Add(0xAA);              // 行 0：1,0,1,0,1,0,1,0
            d.Add(0xF0);              // 行 1：1,1,1,1,0,0,0,0

            Framebuffer fb = new Framebuffer(w, h);
            new TightDecoder().Decode(new ArraySource(d.ToArray()), fb, 0, 0, w, h);
            uint c0 = (uint)(3 | 2 << 8 | 1 << 16);
            uint c1 = (uint)(6 | 5 << 8 | 4 << 16);
            return Pixel(fb, 0, 0) == c1 && Pixel(fb, 1, 0) == c0
                && Pixel(fb, 3, 1) == c1 && Pixel(fb, 4, 1) == c0;
        }

        /// <summary>8 色调色板 + 每像素 1 字节索引（8 字节 &lt; 12，走未压缩路径）。</summary>
        static bool TestPalette8()
        {
            int w = 4, h = 2;
            List<byte> d = new List<byte>();
            d.Add(0x50);
            d.Add(0x01);
            d.Add(0x07);              // 8 色
            for (int i = 0; i < 8; i++)
            {
                d.Add((byte)(i + 1)); d.Add((byte)(i + 2)); d.Add((byte)(i + 3));
            }
            for (int i = 0; i < w * h; i++) d.Add((byte)(i % 8));

            Framebuffer fb = new Framebuffer(w, h);
            new TightDecoder().Decode(new ArraySource(d.ToArray()), fb, 0, 0, w, h);
            for (int i = 0; i < w * h; i++)
            {
                int idx = i % 8;
                uint want = (uint)((idx + 3) | (idx + 2) << 8 | (idx + 1) << 16);
                if (Pixel(fb, i % w, i / w) != want) return false;
            }
            return true;
        }


        /// <summary>gradient 反变换：全 0 差值应还原成全 0 像素。</summary>
        static bool TestGradient()
        {
            int w = 4, h = 2;
            List<byte> d = new List<byte>();
            d.Add(0x60);              // filter 标志 + 流 2
            d.Add(0x02);              // filter = gradient
            byte[] raw = new byte[w * h * 3];
            byte[] z = Zlib(raw);
            AddCompact(d, z.Length);
            d.AddRange(z);

            Framebuffer fb = new Framebuffer(w, h);
            new TightDecoder().Decode(new ArraySource(d.ToArray()), fb, 0, 0, w, h);
            for (int i = 0; i < w * h; i++)
                if (Pixel(fb, i % w, i / w) != 0) return false;
            return true;
        }


        /// <summary>control 低 4 位的重置掩码：第二个矩形重置流 0 后仍能正确解出。</summary>
        static bool TestStreamReset()
        {
            byte[] a = new byte[4 * 4 * 3];
            for (int i = 0; i < a.Length; i++) a[i] = (byte)(i * 7);
            byte[] b = new byte[4 * 4 * 3];
            for (int i = 0; i < b.Length; i++) b[i] = (byte)(255 - i * 3);

            Framebuffer fb = new Framebuffer(4, 8);
            TightDecoder td = new TightDecoder();

            List<byte> first = new List<byte>();
            first.Add(0x00);
            byte[] z1 = Zlib(a);
            AddCompact(first, z1.Length);
            first.AddRange(z1);
            td.Decode(new ArraySource(first.ToArray()), fb, 0, 0, 4, 4);

            List<byte> second = new List<byte>();
            second.Add(0x01);         // 低 4 位 = 1：重置流 0
            byte[] z2 = Zlib(b);
            AddCompact(second, z2.Length);
            second.AddRange(z2);
            td.Decode(new ArraySource(second.ToArray()), fb, 0, 4, 4, 4);

            for (int i = 0; i < 16; i++)
            {
                uint wantA = (uint)(a[i * 3 + 2] | a[i * 3 + 1] << 8 | a[i * 3] << 16);
                if (Pixel(fb, i % 4, i / 4) != wantA) return false;
                uint wantB = (uint)(b[i * 3 + 2] | b[i * 3 + 1] << 8 | b[i * 3] << 16);
                if (Pixel(fb, i % 4, 4 + i / 4) != wantB) return false;
            }
            return true;
        }


        /// <summary>JPEG 子编码：造一张纯红 JPEG，解码后按容差校验（有损，允许 ±16）。</summary>
        static bool TestJpeg()
        {
            int w = 16, h = 16;
            byte[] bgra = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++)
            {
                bgra[i * 4] = 0;       // B
                bgra[i * 4 + 1] = 0;   // G
                bgra[i * 4 + 2] = 255; // R
                bgra[i * 4 + 3] = 255; // A
            }
            byte[] jpegData;
            using (MemoryStream ms = new MemoryStream())
            {
                BitmapSource bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, w * 4);
                JpegBitmapEncoder enc = new JpegBitmapEncoder();
                enc.QualityLevel = 90;
                enc.Frames.Add(BitmapFrame.Create(bmp));
                enc.Save(ms);
                jpegData = ms.ToArray();
            }

            List<byte> d = new List<byte>();
            d.Add(0x90);                 // 子编码 9 = JPEG
            AddCompact(d, jpegData.Length);
            d.AddRange(jpegData);

            Framebuffer fb = new Framebuffer(w, h);
            new TightDecoder().Decode(new ArraySource(d.ToArray()), fb, 0, 0, w, h);
            for (int i = 0; i < w * h; i++)
            {
                int off = i * 4;
                if (Math.Abs(fb.Pixels[off] - 0) > 16) return false;
                if (Math.Abs(fb.Pixels[off + 1] - 0) > 16) return false;
                if (Math.Abs(fb.Pixels[off + 2] - 255) > 16) return false;
            }
            return true;
        }


        /// <summary>VR-08: Tight 非法子编码 0x0A..0x0F 必须立即抛出 IOException，不可污染 zlib 流。</summary>
        static bool TestTightInvalidSubencoding()
        {
            byte[] bad = new byte[] { 0xA0, 0x00, 0x00, 0x00 };
            Framebuffer fb = new Framebuffer(4, 4);
            try
            {
                new TightDecoder().Decode(new ArraySource(bad), fb, 0, 0, 4, 4);
                return false;
            }
            catch (IOException) { return true; }
        }

        /// <summary>VR-03: ZRLE 恶意长 RLE（超像素数）必须在 ReadRunLength 循环内抛 IOException。</summary>
        static bool TestZrleRunOverflow()
        {
            // sub=128 (plain RLE), 3 字节颜色 + 20 个 0xFF（5100+ 像素 >> 4x4=16 像素）
            byte[] raw = new byte[1 + 3 + 20];
            raw[0] = 128;
            raw[1] = 1; raw[2] = 2; raw[3] = 3;
            for (int i = 4; i < raw.Length; i++) raw[i] = 255;
            byte[] z = Zlib(raw);
            try
            {
                Zrle.DebugDecodeSingleTile(z, 4, 4);
                return false;
            }
            catch (IOException) { return true; }
        }

        /// <summary>VR-01: 帧内收到 DesktopSize 调用 Resize 后，同帧像素必须在 EndFrame 发布到 DisplayPixels。</summary>
        static bool TestFramebufferResizeInFrame()
        {
            Framebuffer fb = new Framebuffer(4, 4);
            fb.BeginFrame();
            fb.Resize(8, 8);
            fb.Fill(5, 5, 1, 1, 0x00112233u);
            fb.EndFrame();
            int off = (5 * 8 + 5) * 4;
            return fb.Width == 8 && fb.Height == 8
                && fb.DisplayPixels[off] == 0x33
                && fb.DisplayPixels[off + 1] == 0x22
                && fb.DisplayPixels[off + 2] == 0x11;
        }

        /// <summary>VR-11 / VN-05: 控制端与被控端纯 C# DES 遇弱密钥不崩且输出严格一致。</summary>
        static bool TestDesWeakKeyParity()
        {
            byte[] chal = Hex("A489C9790FB7C3CE2E56868C788641FC");
            foreach (string pw in new string[] { "", "xxxxpppp", "AAAAAAAA" })
            {
                byte[] v = VncAuth.Response(pw, chal);
                byte[] a = NewLanVnc.VncCrypto.RfbResponse(pw, chal);
                if (v.Length != 16 || a.Length != 16) return false;
                for (int i = 0; i < 16; i++) if (v[i] != a[i]) return false;
            }
            return true;
        }

        static uint Pixel(Framebuffer fb, int x, int y)
        {
            int off = (y * fb.Width + x) * 4;
            return (uint)(fb.Pixels[off] | fb.Pixels[off + 1] << 8 |
                          fb.Pixels[off + 2] << 16 | fb.Pixels[off + 3] << 24);
        }

        static void AddCompact(List<byte> buf, int len)
        {
            int b0 = len & 0x7F;
            if (len > 0x7F)
            {
                buf.Add((byte)(b0 | 0x80));
                int b1 = (len >> 7) & 0x7F;
                if (len > 0x3FFF)
                {
                    buf.Add((byte)(b1 | 0x80));
                    buf.Add((byte)((len >> 14) & 0xFF));
                }
                else buf.Add((byte)b1);
            }
            else buf.Add((byte)b0);
        }

        /// <summary>构造合法 zlib 流（raw deflate + 2 字节头 + adler32），模拟引擎的每块输出。</summary>
        static byte[] Zlib(byte[] raw)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                ms.WriteByte(0x78);
                ms.WriteByte(0x9C);
                using (DeflateStream ds = new DeflateStream(ms, CompressionMode.Compress, true))
                    ds.Write(raw, 0, raw.Length);
                uint a = Adler32(raw);
                ms.WriteByte((byte)(a >> 24));
                ms.WriteByte((byte)(a >> 16));
                ms.WriteByte((byte)(a >> 8));
                ms.WriteByte((byte)a);
                return ms.ToArray();
            }
        }

        static uint Adler32(byte[] data)
        {
            uint a = 1, b = 0;
            foreach (byte x in data)
            {
                a = (a + x) % 65521;
                b = (b + a) % 65521;
            }
            return (b << 16) | a;
        }
    }
}
