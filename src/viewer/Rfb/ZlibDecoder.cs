using System;
using System.IO;

namespace NewLanVncViewer
{
    /// <summary>
    /// ZRLE 用的常驻 zlib 解压器（自研 raw DEFLATE 解码）。
    /// 每个矩形调用一次 Feed，把该矩形的压缩数据整体解压到输出缓冲；
    /// 32KB 滑窗跨矩形保留，供后续矩形的回溯引用使用。
    /// 不使用 DeflateStream，避免其"填满缓冲"语义在矩形末尾阻塞等待输入。
    ///
    /// 【引擎耦合约束】这里假设每个矩形的压缩数据都止于一个 DEFLATE 块边界。
    /// 内置引擎的 ZrleEncoder 每矩形做 Z_SYNC_FLUSH（vendor zlib-lib/Deflater.cpp），假设成立；
    /// 但 RFC 6143 并不保证其他服务端如此。若将来换引擎/对接第三方 ZRLE 出现
    /// "压缩数据被截断"，优先怀疑这条约束，而不是算法实现。
    /// </summary>
    internal sealed class ZlibDecoder : IDisposable
    {
        const int WindowSize = 32768;
        const int MaxBits = 15;

        readonly byte[] window = new byte[WindowSize];
        int windowPos;
        int windowFill;
        long totalOut;

        readonly byte[] header = new byte[2];
        int headerBytes;
        bool headerDone;

        byte[] output = new byte[64 * 1024];
        int outputLen;
        int outputPos;
        public int LastOutputLength { get { return outputLen; } }
        long basePos;
        int maxOut;
        bool finished;

        // 动态 Huffman 表复用，避免每矩形分配
        readonly Huffman lit = new Huffman(288);
        readonly Huffman dist = new Huffman(32);
        readonly Huffman codelen = new Huffman(19);
        readonly short[] lengths = new short[320];

        static readonly Huffman fixedLit;
        static readonly Huffman fixedDist;

        static readonly short[] Order = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };
        static readonly short[] LengthBase = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258 };
        static readonly short[] LengthExtra = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0 };
        static readonly short[] DistBase = { 1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577 };
        static readonly short[] DistExtra = { 0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13 };

        static ZlibDecoder()
        {
            short[] lens = new short[288];
            for (int i = 0; i < 144; i++) lens[i] = 8;
            for (int i = 144; i < 256; i++) lens[i] = 9;
            for (int i = 256; i < 280; i++) lens[i] = 7;
            for (int i = 280; i < 288; i++) lens[i] = 8;
            fixedLit = new Huffman(288);
            Construct(fixedLit, lens, 0, 288);
            short[] dl = new short[30];
            for (int i = 0; i < 30; i++) dl[i] = 5;
            fixedDist = new Huffman(30);
            Construct(fixedDist, dl, 0, 30);
        }

        /// <summary>
        /// 重置整条流（Tight 编码的 control 低 4 位可以显式要求重置某一路 zlib 流）。
        /// 清空滑窗与 zlib 头状态，下一次 Feed 会重新读 2 字节头。
        /// </summary>
        public void Reset()
        {
            windowPos = 0;
            windowFill = 0;
            totalOut = 0;
            Array.Clear(window, 0, window.Length);
            header[0] = 0;
            header[1] = 0;
            headerBytes = 0;
            headerDone = false;
            outputLen = 0;
            outputPos = 0;
            basePos = 0;
            maxOut = 0;
            finished = false;
        }

        /// <summary>解压一个矩形的压缩数据；maxOut 为该矩形解压后的硬上限。</summary>
        public void Feed(byte[] data, int len, int maxOut)
        {
            if (finished) throw new IOException("压缩流已结束");
            this.maxOut = maxOut > 0 ? maxOut : 16 * 1024 * 1024;
            int off = 0;
            if (!headerDone)
            {
                while (headerBytes < 2 && off < len) header[headerBytes++] = data[off++];
                if (headerBytes < 2) return;
                headerDone = true;
                int cmf = header[0];
                int flg = header[1];
                if ((cmf & 0x0F) != 8 || (((cmf << 8) | flg) % 31) != 0)
                    throw new IOException("ZRLE zlib 头无效");
            }

            outputLen = 0;
            outputPos = 0;
            if (off >= len) return;
            basePos = totalOut;
            Inflate(data, off, len - off);
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            int avail = outputLen - outputPos;
            if (avail <= 0) return 0;
            int n = Math.Min(avail, count);
            Buffer.BlockCopy(output, outputPos, buffer, offset, n);
            outputPos += n;
            return n;
        }

        public bool Pending
        {
            get { return outputPos < outputLen; }
        }

        public void Dispose()
        {
        }

        void Inflate(byte[] data, int off, int len)
        {
            BitReader br = new BitReader(data, off, off + len);
            while (br.HasBits)
            {
                int last = br.Bits(1);
                int type = br.Bits(2);
                if (type == 0) InflateStored(br);
                else if (type == 1) InflateCodes(br, fixedLit, fixedDist);
                else if (type == 2) InflateDynamic(br);
                else throw new IOException("ZRLE 压缩块类型无效");
                if (last != 0)
                {
                    // 服务端若用 Z_FINISH 收尾，后面还有填充位和 Adler-32，直接视为流结束。
                    finished = true;
                    return;
                }
            }
        }

        void InflateStored(BitReader br)
        {
            br.AlignToByte();
            int n = br.Byte() | (br.Byte() << 8);
            int nn = br.Byte() | (br.Byte() << 8);
            if ((n ^ 0xFFFF) != nn) throw new IOException("ZRLE 存储块长度校验失败");
            for (int i = 0; i < n; i++) Put((byte)br.Byte());
        }

        void InflateDynamic(BitReader br)
        {
            int nlen = br.Bits(5) + 257;
            int ndist = br.Bits(5) + 1;
            int ncode = br.Bits(4) + 4;
            if (nlen > 286 || ndist > 30) throw new IOException("ZRLE 动态码表数量无效");

            Array.Clear(lengths, 0, lengths.Length);
            for (int i = 0; i < ncode; i++) lengths[Order[i]] = (short)br.Bits(3);
            Construct(codelen, lengths, 0, 19);

            int index = 0;
            while (index < nlen + ndist)
            {
                int symbol = codelen.Decode(br);
                if (symbol < 16) lengths[index++] = (short)symbol;
                else
                {
                    int rep;
                    short value = 0;
                    if (symbol == 16)
                    {
                        if (index == 0) throw new IOException("ZRLE 码长重复无效");
                        value = lengths[index - 1];
                        rep = 3 + br.Bits(2);
                    }
                    else if (symbol == 17) rep = 3 + br.Bits(3);
                    else rep = 11 + br.Bits(7);
                    if (index + rep > nlen + ndist) throw new IOException("ZRLE 码长溢出");
                    while (rep-- > 0) lengths[index++] = value;
                }
            }
            if (lengths[256] == 0) throw new IOException("ZRLE 缺少块结束码");

            Construct(lit, lengths, 0, nlen);
            Construct(dist, lengths, nlen, ndist);
            InflateCodes(br, lit, dist);
        }

        void InflateCodes(BitReader br, Huffman litTree, Huffman distTree)
        {
            while (true)
            {
                int symbol = litTree.Decode(br);
                if (symbol < 256)
                {
                    Put((byte)symbol);
                    continue;
                }
                if (symbol == 256) return;
                symbol -= 257;
                if (symbol >= 29) throw new IOException("ZRLE 长度码无效");
                int length = LengthBase[symbol] + br.Bits(LengthExtra[symbol]);
                int dsym = distTree.Decode(br);
                if (dsym >= 30) throw new IOException("ZRLE 距离码无效");
                int distance = DistBase[dsym] + br.Bits(DistExtra[dsym]);
                CopyMatch(distance, length);
            }
        }

        void CopyMatch(int distance, int length)
        {
            if (distance <= 0 || distance > windowFill)
                throw new IOException("ZRLE 回溯距离无效");
            for (int i = 0; i < length; i++)
            {
                long src = totalOut - distance;
                byte b;
                if (src >= basePos) b = output[(int)(src - basePos)];
                else b = window[(int)(src % WindowSize)];
                Put(b);
            }
        }

        void Put(byte b)
        {
            if (outputLen >= maxOut) throw new IOException("ZRLE 解压数据超出上限");
            if (outputLen == output.Length)
                Array.Resize(ref output, Math.Min(output.Length * 2, maxOut));
            output[outputLen++] = b;
            window[windowPos] = b;
            windowPos = (windowPos + 1) & (WindowSize - 1);
            if (windowFill < WindowSize) windowFill++;
            totalOut++;
        }

        static void Construct(Huffman h, short[] lengthsIn, int offset, int n)
        {
            for (int i = 0; i <= MaxBits; i++) h.Count[i] = 0;
            for (int i = 0; i < n; i++) h.Count[lengthsIn[offset + i]]++;
            if (h.Count[0] == n) return;

            int left = 1;
            for (int len = 1; len <= MaxBits; len++)
            {
                left <<= 1;
                left -= h.Count[len];
                if (left < 0) throw new IOException("ZRLE 霍夫曼表超订");
            }

            short[] offs = new short[MaxBits + 1];
            for (int len = 1; len < MaxBits; len++) offs[len + 1] = (short)(offs[len] + h.Count[len]);
            for (int i = 0; i < n; i++)
            {
                int l = lengthsIn[offset + i];
                if (l != 0) h.Symbol[offs[l]++] = (short)i;
            }
        }

        sealed class Huffman
        {
            public readonly short[] Count = new short[MaxBits + 1];
            public readonly short[] Symbol;

            public Huffman(int symbols)
            {
                Symbol = new short[symbols];
            }

            public int Decode(BitReader br)
            {
                int code = 0, first = 0, index = 0;
                for (int len = 1; len <= MaxBits; len++)
                {
                    code |= br.Bits(1);
                    int count = Count[len];
                    if (code - count < first) return Symbol[index + (code - first)];
                    index += count;
                    first += count;
                    first <<= 1;
                    code <<= 1;
                }
                throw new IOException("ZRLE 霍夫曼码无效");
            }
        }

        sealed class BitReader
        {
            readonly byte[] data;
            int pos;
            readonly int end;
            long bitBuf;
            int bitCnt;

            public BitReader(byte[] data, int offset, int end)
            {
                this.data = data;
                pos = offset;
                this.end = end;
            }

            public bool HasBits
            {
                get { return bitCnt > 0 || pos < end; }
            }

            public int Bits(int need)
            {
                while (bitCnt < need)
                {
                    if (pos >= end) throw new IOException("ZRLE 压缩数据被截断");
                    bitBuf |= (long)data[pos++] << bitCnt;
                    bitCnt += 8;
                }
                int v = (int)(bitBuf & ((1L << need) - 1));
                bitBuf >>= need;
                bitCnt -= need;
                return v;
            }

            public void AlignToByte()
            {
                bitBuf = 0;
                bitCnt = 0;
            }

            public int Byte()
            {
                if (bitCnt >= 8)
                {
                    int v = (int)(bitBuf & 0xFF);
                    bitBuf >>= 8;
                    bitCnt -= 8;
                    return v;
                }
                bitBuf = 0;
                bitCnt = 0;
                if (pos >= end) throw new IOException("ZRLE 压缩数据被截断");
                return data[pos++];
            }
        }
    }
}
