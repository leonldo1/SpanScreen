using System;
using System.Diagnostics;
using System.IO;

namespace NewLanVncViewer
{
    /// <summary>
    /// ZRLE 解码（RFC 6143 §7.7.6）：常驻 zlib 流 + 3 字节 CPIXEL（本客户端 32bpp/24bpp 格式）。
    /// </summary>
    internal static class Zrle
    {
        [ThreadStatic] static byte[] tile;

        public static void Decode(RfbClient client, Framebuffer fb, int x, int y, int w, int h)
        {
            long frameBudget = IntPtr.Size >= 8 ? (192L * 1024 * 1024) : (96L * 1024 * 1024);
            Decode(client, fb, x, y, w, h, ref frameBudget, null);
        }

        public static void Decode(RfbClient client, Framebuffer fb, int x, int y, int w, int h,
            ref long frameDecompressedBudget, Stopwatch frameWatch = null)
        {
            // P2-09 + N03-1: 64 位放宽压缩输入上限至 144MB（覆盖 8192x4320 高熵帧 ~122.7MB），32 位 72MB
            int maxCompressed = IntPtr.Size >= 8 ? (144 * 1024 * 1024) : (72 * 1024 * 1024);
            int length = (int)client.ReadU32();
            if (length < 0 || length > maxCompressed)
                throw new Exception("ZRLE 压缩数据长度无效");
            if (length == 0) return;

            byte[] compressed = client.ZrleCompressed(length);
            client.ReadExact(compressed, 0, length);
            // P2-09 + N03-1: RFC 6143 §7.7.6 plain-RLE 最坏每像素 4B；
            // 64 位单矩形上限 160MB，32 位 72MB（覆盖允许最大 4096x4096 plain-RLE 约 67.11MB）。
            long tiles = (long)((w + 63) / 64) * ((h + 63) / 64);
            long need = (long)w * h * 4L + tiles * 17L + 64L;
            long maxRect = IntPtr.Size >= 8 ? (160L * 1024 * 1024) : (72L * 1024 * 1024);
            long limit = Math.Min(need, maxRect);
            if (frameDecompressedBudget <= 0)
                throw new IOException("ZRLE 单帧解压总数据超出安全上限");
            if (limit > frameDecompressedBudget) limit = frameDecompressedBudget;
            int budget = (int)Math.Min(limit, int.MaxValue);
            client.Zlib.Feed(compressed, length, budget);
            frameDecompressedBudget -= client.Zlib.LastOutputLength;
            if (frameDecompressedBudget < 0)
                throw new IOException("ZRLE 单帧解压总数据超出安全上限");

            if (tile == null) tile = new byte[64 * 64 * 4];
            ZReader reader = new ZReader(client.Zlib);

            // R3-03-1: 墙钟仅在压缩数据读完并开始像素解码后计时且给足 15s 兜底，
            // 主防放大由 RfbClient.maxFramePixels（几百毫秒截断恶意重复矩形）承担，绝不误杀合法 7680x3000 高熵首屏！
            Stopwatch tileWatch = Stopwatch.StartNew();
            int tileCount = 0;
            for (int ty = 0; ty < h; ty += 64)
            {
                for (int tx = 0; tx < w; tx += 64)
                {
                    if (((tileCount & 63) == 0) &&
                        (tileWatch.ElapsedMilliseconds > 15000 || (frameWatch != null && frameWatch.ElapsedMilliseconds > 20000)))
                        throw new IOException("ZRLE 单帧解码耗时超出安全上限");
                    tileCount++;
                    int tw = Math.Min(64, w - tx);
                    int th = Math.Min(64, h - ty);
                    int sub = reader.ReadByte();
                    DecodeTile(reader, tile, tw, th, sub);
                    fb.WriteRaw(x + tx, y + ty, tw, th, tile);
                }
            }
            if (reader.HasData) throw new IOException("ZRLE 矩形数据未用尽");
        }

        static void DecodeTile(ZReader r, byte[] dst, int tw, int th, int sub)
        {
            int pixels = tw * th;
            if (sub == 0)
            {
                for (int i = 0; i < pixels; i++)
                    WritePixel(dst, i, ReadCPixel(r));
                return;
            }
            if (sub == 1)
            {
                uint color = ReadCPixel(r);
                for (int i = 0; i < pixels; i++) WritePixel(dst, i, color);
                return;
            }
            if (sub >= 2 && sub <= 16)
            {
                int paletteSize = sub;
                uint[] palette = new uint[paletteSize];
                for (int i = 0; i < paletteSize; i++) palette[i] = ReadCPixel(r);
                int bits = paletteSize == 2 ? 1 : (paletteSize <= 4 ? 2 : 4);
                int mask = (1 << bits) - 1;
                int p = 0;
                for (int row = 0; row < th; row++)
                {
                    int b = r.ReadByte();
                    int offset = 8;
                    for (int col = 0; col < tw; col++)
                    {
                        offset -= bits;
                        int index = (b >> offset) & mask;
                        if (index >= paletteSize) throw new Exception("ZRLE 调色板索引越界");
                        WritePixel(dst, p++, palette[index]);
                        if (offset == 0 && col != tw - 1)
                        {
                            b = r.ReadByte();
                            offset = 8;
                        }
                    }
                }
                return;
            }
            if (sub == 128)
            {
                int p = 0;
                while (p < pixels)
                {
                    uint color = ReadCPixel(r);
                    int run = ReadRunLength(r, pixels - p);
                    for (int i = 0; i < run; i++) WritePixel(dst, p++, color);
                }
                return;
            }
            if (sub >= 130 && sub <= 255)
            {
                int paletteSize = sub - 128;
                uint[] palette = new uint[paletteSize];
                for (int i = 0; i < paletteSize; i++) palette[i] = ReadCPixel(r);
                int p = 0;
                while (p < pixels)
                {
                    int b = r.ReadByte();
                    int run = 1;
                    if ((b & 0x80) != 0)
                    {
                        b &= 0x7F;
                        run = ReadRunLength(r, pixels - p);
                    }
                    if (b >= paletteSize) throw new Exception("ZRLE 调色板 RLE 索引越界");
                    if (run > pixels - p) throw new Exception("ZRLE 调色板 RLE 长度越界");
                    uint color = palette[b];
                    for (int i = 0; i < run; i++) WritePixel(dst, p++, color);
                }
                return;
            }
            throw new Exception("不支持的 ZRLE 子编码：" + sub);
        }

        static int ReadRunLength(ZReader r, int maxRun)
        {
            // VR-03: 循环内即时校验上限，杜绝连续 0xFF 累加造成 32 位整型溢出绕过边界检查。
            int total = 0;
            int delta;
            do
            {
                delta = r.ReadByte();
                if (delta > maxRun - 1 - total)
                    throw new IOException("ZRLE run length overflow");
                total += delta;
            } while (delta == 255);
            return total + 1;
        }

        /// <summary>离线自检用（VR-03）：直接喂一个 zlib 压缩的 ZRLE 单瓦片以校验越界/溢出防御。</summary>
        internal static void DebugDecodeSingleTile(byte[] zlibBytes, int tw, int th)
        {
            ZlibDecoder z = new ZlibDecoder();
            z.Feed(zlibBytes, zlibBytes.Length, 1024 * 1024);
            ZReader r = new ZReader(z);
            byte[] dst = new byte[tw * th * 4];
            int sub = r.ReadByte();
            DecodeTile(r, dst, tw, th, sub);
        }

        static uint ReadCPixel(ZReader r)
        {
            // 本客户端固定 32bpp/depth24/little-endian/shift 16-8-0，CPIXEL 恰为 3 字节；
            // 若修改 RfbClient.BuildSetPixelFormat，必须同步这里的字节数。
            uint b0 = (uint)r.ReadByte();
            uint b1 = (uint)r.ReadByte();
            uint b2 = (uint)r.ReadByte();
            return b0 | (b1 << 8) | (b2 << 16);
        }

        static void WritePixel(byte[] dst, int index, uint pixel)
        {
            int off = index * 4;
            dst[off] = (byte)pixel;
            dst[off + 1] = (byte)(pixel >> 8);
            dst[off + 2] = (byte)(pixel >> 16);
            dst[off + 3] = 0;
        }

        sealed class ZReader
        {
            readonly ZlibDecoder zlib;
            readonly byte[] buf = new byte[4096];
            int pos;
            int len;

            public ZReader(ZlibDecoder zlib)
            {
                this.zlib = zlib;
            }

            public bool HasData
            {
                get { return pos < len || zlib.Pending; }
            }

            public int ReadByte()
            {
                if (pos >= len)
                {
                    len = zlib.Read(buf, 0, buf.Length);
                    if (len <= 0) throw new IOException("ZRLE 解压数据不足");
                    pos = 0;
                }
                return buf[pos++];
            }
        }
    }
}
