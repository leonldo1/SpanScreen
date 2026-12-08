using System;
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
            int length = (int)client.ReadU32();
            if (length < 0 || length > 16 * 1024 * 1024)
                throw new Exception("ZRLE 压缩数据长度无效");
            if (length == 0) return;

            byte[] compressed = client.ZrleCompressed(length);
            client.ReadExact(compressed, 0, length);
            // 该矩形解压后的理论上限：raw tile（4 字节 CPIXEL 预留）+ 子编码/调色板开销。
            // 再设 64MB 安全上限，防止解压炸弹；正常桌面矩形远小于此值。
            int tiles = ((w + 63) / 64) * ((h + 63) / 64);
            long need = (long)w * h * 4 + (long)tiles * 17 + 64;
            int budget = (int)Math.Min(need, 64L * 1024 * 1024);
            client.Zlib.Feed(compressed, length, budget);

            if (tile == null) tile = new byte[64 * 64 * 4];
            ZReader reader = new ZReader(client.Zlib);

            for (int ty = 0; ty < h; ty += 64)
            {
                for (int tx = 0; tx < w; tx += 64)
                {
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
                    int run = ReadRunLength(r);
                    if (p + run > pixels) throw new Exception("ZRLE plain RLE 长度越界");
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
                        run = ReadRunLength(r);
                    }
                    if (b >= paletteSize) throw new Exception("ZRLE 调色板 RLE 索引越界");
                    if (p + run > pixels) throw new Exception("ZRLE 调色板 RLE 长度越界");
                    uint color = palette[b];
                    for (int i = 0; i < run; i++) WritePixel(dst, p++, color);
                }
                return;
            }
            throw new Exception("不支持的 ZRLE 子编码：" + sub);
        }

        static int ReadRunLength(ZReader r)
        {
            int total = 0;
            int delta;
            do
            {
                delta = r.ReadByte();
                total += delta;
            } while (delta == 255);
            return total + 1;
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
