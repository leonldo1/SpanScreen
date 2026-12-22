using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NewLanVncViewer
{
    /// <summary>Tight 解码器的数据源：正式路径是 RfbClient，自检时是内存数组。</summary>
    internal interface ITightSource
    {
        byte ReadByte();
        void ReadExact(byte[] buffer, int offset, int count);
    }

    /// <summary>
    /// Tight 解码（TightVNC 2.8.x 实现，与 RFC 6143 §7.7.7 一致）。
    ///
    /// control 字节：
    ///   bit 7-4 子编码：0–7 = basic、8 = fill、9 = JPEG
    ///   bit 6   basic 下表示"后面跟一个 filter 字节"（0=copy、1=palette、2=gradient）
    ///   bit 5-4 basic 下是 zlib 流号（0–3）
    ///   bit 3-0 要重置的 zlib 流掩码
    ///
    /// 数据块：期望长度 &lt; 12 字节时原样传输；否则先读变长 compactSize，再读该长度的
    /// zlib 数据（同一流跨矩形常驻，引擎每块 Z_SYNC_FLUSH，正好满足 ZlibDecoder 的块边界假设）。
    ///
    /// 像素：本客户端固定 32bpp/depth24，Tight 用 3 字节 CPIXEL，线上顺序是 R,G,B
    /// （见 vendor TightEncoder::packPixels），写帧缓冲时要转成 B,G,R,X。
    /// </summary>
    internal sealed class TightDecoder : IDisposable
    {
        const int NumStreams = 4;
        const int MinToCompress = 12;
        const int MaxCompressed = 32 * 1024 * 1024;

        readonly ZlibDecoder[] streams = new ZlibDecoder[NumStreams];
        readonly int[] palette = new int[256];   // 已转成帧缓冲像素布局的颜色
        byte[] work = new byte[0];               // 解压后的 3 字节/像素数据
        byte[] bgra = new byte[0];               // 转换后的 BGRA
        byte[] comp = new byte[0];               // 压缩数据
        byte[] jpeg = new byte[0];

        public TightDecoder()
        {
            for (int i = 0; i < NumStreams; i++) streams[i] = new ZlibDecoder();
        }

        public void Decode(ITightSource src, Framebuffer fb, int x, int y, int w, int h)
        {
            int control = src.ReadByte();
            int type = (control >> 4) & 0x0F;
            for (int i = 0; i < NumStreams; i++)
                if ((control & (1 << i)) != 0) streams[i].Reset();

            if (type == 0x08)
            {
                fb.Fill(x, y, w, h, ReadCPixel(src));
                return;
            }
            if (type == 0x09)
            {
                DecodeJpeg(src, fb, x, y, w, h);
                return;
            }
            // VR-08: 拒绝非法 Tight 子编码 0x0A..0x0F，避免误落入 Basic 分支污染持久化 zlib 流。
            if (type > 0x09)
                throw new IOException("不支持的 Tight 子编码：" + type);

            int streamId = (control & 0x30) >> 4;
            int filter = 0;
            if ((control & 0x40) != 0) filter = src.ReadByte();

            int area = w * h;
            switch (filter)
            {
                case 0:
                    {
                        byte[] data = ReadData(src, area * 3, streamId);
                        WriteCPixels(fb, x, y, w, h, data, area);
                        break;
                    }
                case 1:
                    DecodePalette(src, fb, x, y, w, h, streamId);
                    break;
                case 2:
                    {
                        byte[] data = ReadData(src, area * 3, streamId);
                        DrawGradient(fb, x, y, w, h, data);
                        break;
                    }
                default:
                    throw new IOException("不支持的 Tight filter：" + filter);
            }
        }

        /// <summary>读一个数据块：短块不压缩，长块带 compactSize + zlib 数据。</summary>
        byte[] ReadData(ITightSource src, int expected, int streamId)
        {
            if (expected <= 0) return work;
            if (expected < MinToCompress)
            {
                byte[] raw = Ensure(ref work, expected);
                src.ReadExact(raw, 0, expected);
                return raw;
            }

            int compLen = ReadCompactSize(src);
            if (compLen <= 0 || compLen > MaxCompressed)
                throw new IOException("Tight 压缩数据长度无效：" + compLen);
            if (comp.Length < compLen) comp = new byte[compLen];
            src.ReadExact(comp, 0, compLen);

            ZlibDecoder z = streams[streamId];
            z.Feed(comp, compLen, expected);
            byte[] outBuf = Ensure(ref work, expected);
            int got = 0;
            while (got < expected)
            {
                int n = z.Read(outBuf, got, expected - got);
                if (n <= 0) break;
                got += n;
            }
            if (got != expected)
                throw new IOException("Tight 解压长度不足：" + got + "/" + expected);
            return outBuf;
        }

        void DecodePalette(ITightSource src, Framebuffer fb, int x, int y, int w, int h, int streamId)
        {
            int size = src.ReadByte() + 1;
            for (int i = 0; i < size; i++) palette[i] = (int)ReadCPixel(src);

            int area = w * h;
            int rowBytes = size == 2 ? (w + 7) / 8 : w;
            byte[] idx = ReadData(src, rowBytes * h, streamId);
            byte[] outBuf = Ensure(ref bgra, area * 4);
            int d = 0;
            if (size == 2)
            {
                for (int row = 0; row < h; row++)
                {
                    int baseIdx = row * rowBytes;
                    for (int col = 0; col < w; col++)
                    {
                        int bit = (idx[baseIdx + (col >> 3)] >> (7 - (col & 7))) & 1;
                        WritePixel(outBuf, d, palette[bit]);
                        d += 4;
                    }
                }
            }
            else
            {
                for (int i = 0; i < area; i++)
                {
                    int p = idx[i];
                    if (p >= size) throw new IOException("Tight 调色板索引越界");
                    WritePixel(outBuf, d, palette[p]);
                    d += 4;
                }
            }
            fb.WriteRaw(x, y, w, h, outBuf);
        }

        /// <summary>
        /// gradient 反变换：P = up + left - upLeft，clamp 到 [0,255]，再加差值。
        /// 算法与 vendor TightDecoder::drawGradient 一致（每行两个 ushort 行缓存，宽度偏移 3 个分量）。
        /// </summary>
        void DrawGradient(Framebuffer fb, int x, int y, int w, int h, byte[] data)
        {
            int rowLen = (w + 1) * 3;
            ushort[] rowA = new ushort[rowLen];
            ushort[] rowB = new ushort[rowLen];
            ushort[] prev = rowA;
            ushort[] cur = rowB;
            byte[] outBuf = Ensure(ref bgra, w * h * 4);

            int s = 0;
            int d = 0;
            for (int row = 0; row < h; row++)
            {
                ushort[] t = prev;
                prev = cur;
                cur = t;
                for (int col = 0; col < w; col++)
                {
                    int j = (col + 1) * 3;
                    int dr = prev[j] + cur[j - 3] - prev[j - 3];
                    int dg = prev[j + 1] + cur[j - 2] - prev[j - 2];
                    int db = prev[j + 2] + cur[j - 1] - prev[j - 1];
                    int cr = (Clamp255(dr) + data[s]) & 0xFF;
                    int cg = (Clamp255(dg) + data[s + 1]) & 0xFF;
                    int cb = (Clamp255(db) + data[s + 2]) & 0xFF;
                    s += 3;
                    cur[j] = (ushort)cr;
                    cur[j + 1] = (ushort)cg;
                    cur[j + 2] = (ushort)cb;
                    outBuf[d] = (byte)cb;
                    outBuf[d + 1] = (byte)cg;
                    outBuf[d + 2] = (byte)cr;
                    outBuf[d + 3] = 0;
                    d += 4;
                }
            }
            fb.WriteRaw(x, y, w, h, outBuf);
        }

        void DecodeJpeg(ITightSource src, Framebuffer fb, int x, int y, int w, int h)
        {
            int len = ReadCompactSize(src);
            if (len <= 0 || len > MaxCompressed)
                throw new IOException("Tight JPEG 数据长度无效：" + len);
            if (jpeg.Length < len) jpeg = new byte[len];
            src.ReadExact(jpeg, 0, len);

            BitmapSource frame;
            using (MemoryStream ms = new MemoryStream(jpeg, 0, len))
            {
                JpegBitmapDecoder dec = new JpegBitmapDecoder(ms,
                    BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                frame = dec.Frames[0];
            }
            if (frame.PixelWidth != w || frame.PixelHeight != h)
                throw new IOException("Tight JPEG 尺寸与矩形不符");
            // 帧缓冲布局是 B,G,R,X（Bgr32），直接按 Bgr32 转换：
            // 之前转 Bgra32 会多填一遍 alpha 通道，再原样写进帧缓冲。
            BitmapSource bgrSrc = frame.Format == PixelFormats.Bgr32
                ? frame
                : new FormatConvertedBitmap(frame, PixelFormats.Bgr32, null, 0);

            int stride = w * 4;
            byte[] outBuf = Ensure(ref bgra, stride * h);
            bgrSrc.CopyPixels(outBuf, stride, 0);
            fb.WriteRaw(x, y, w, h, outBuf);
        }

        void WriteCPixels(Framebuffer fb, int x, int y, int w, int h, byte[] data, int area)
        {
            byte[] outBuf = Ensure(ref bgra, area * 4);
            int s = 0;
            int d = 0;
            for (int i = 0; i < area; i++)
            {
                // 线上是 R,G,B；帧缓冲内存布局是 B,G,R,X
                outBuf[d] = data[s + 2];
                outBuf[d + 1] = data[s + 1];
                outBuf[d + 2] = data[s];
                outBuf[d + 3] = 0;
                s += 3;
                d += 4;
            }
            fb.WriteRaw(x, y, w, h, outBuf);
        }

        /// <summary>CPIXEL（本格式恒为 3 字节，线上 R,G,B）转成帧缓冲像素值（低字节是 B）。</summary>
        static uint ReadCPixel(ITightSource src)
        {
            uint r = src.ReadByte();
            uint g = src.ReadByte();
            uint b = src.ReadByte();
            return b | (g << 8) | (r << 16);
        }

        static void WritePixel(byte[] dst, int off, int pixel)
        {
            dst[off] = (byte)pixel;
            dst[off + 1] = (byte)(pixel >> 8);
            dst[off + 2] = (byte)(pixel >> 16);
            dst[off + 3] = 0;
        }

        static int Clamp255(int v)
        {
            if (v < 0) return 0;
            if (v > 255) return 255;
            return v;
        }

        static int ReadCompactSize(ITightSource src)
        {
            int b = src.ReadByte();
            int size = b & 0x7F;
            if ((b & 0x80) != 0)
            {
                b = src.ReadByte();
                size += (b & 0x7F) << 7;
                if ((b & 0x80) != 0) size += src.ReadByte() << 14;
            }
            return size;
        }

        static byte[] Ensure(ref byte[] buf, int need)
        {
            if (buf.Length < need) buf = new byte[need];
            return buf;
        }

        public void Dispose()
        {
            for (int i = 0; i < NumStreams; i++)
                try { streams[i].Dispose(); } catch (Exception) { }
        }
    }
}
