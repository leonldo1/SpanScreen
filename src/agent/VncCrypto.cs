using System;
using System.Security.Cryptography;
using System.Text;

namespace NewLanVnc
{
    internal static class VncCrypto
    {
        static readonly byte[] FixedKey = { 0x17, 0x52, 0x6B, 0x06, 0x23, 0x4E, 0x58, 0x07 };
        public static readonly byte[] EngineKey = BitRevAll(FixedKey);

        public static byte BitRev(byte b)
        {
            int r = 0;
            for (int i = 0; i < 8; i++) { r = (r << 1) | (b & 1); b >>= 1; }
            return (byte)r;
        }

        static byte[] BitRevAll(byte[] k)
        {
            byte[] o = new byte[k.Length];
            for (int i = 0; i < k.Length; i++) o[i] = BitRev(k[i]);
            return o;
        }

        // VN-05 / VR-11: 纯 C# FIPS 46-3 单重 DES ECB 实现，避免 .NET DES.Key 对 RFB 标准合法
        // 弱密钥/半弱密钥口令（如空口令或 "xxxxpppp"）抛 CryptographicException 导致误封 IP。
        static readonly byte[] IP =
        {
            58,50,42,34,26,18,10,2,  60,52,44,36,28,20,12,4,
            62,54,46,38,30,22,14,6,  64,56,48,40,32,24,16,8,
            57,49,41,33,25,17,9,1,   59,51,43,35,27,19,11,3,
            61,53,45,37,29,21,13,5,  63,55,47,39,31,23,15,7
        };

        static readonly byte[] FP =
        {
            40,8,48,16,56,24,64,32,  39,7,47,15,55,23,63,31,
            38,6,46,14,54,22,62,30,  37,5,45,13,53,21,61,29,
            36,4,44,12,52,20,60,28,  35,3,43,11,51,19,59,27,
            34,2,42,10,50,18,58,26,  33,1,41,9,49,17,57,25
        };

        static readonly byte[] PC1 =
        {
            57,49,41,33,25,17,9,   1,58,50,42,34,26,18,
            10,2,59,51,43,35,27,  19,11,3,60,52,44,36,
            63,55,47,39,31,23,15,  7,62,54,46,38,30,22,
            14,6,61,53,45,37,29,  21,13,5,28,20,12,4
        };

        static readonly byte[] PC2 =
        {
            14,17,11,24,1,5,    3,28,15,6,21,10,
            23,19,12,4,26,8,   16,7,27,20,13,2,
            41,52,31,37,47,55, 30,40,51,45,33,48,
            44,49,39,56,34,53, 46,42,50,36,29,32
        };

        static readonly byte[] Shifts = { 1, 1, 2, 2, 2, 2, 2, 2, 1, 2, 2, 2, 2, 2, 2, 1 };

        static readonly byte[] Exp =
        {
            32,1,2,3,4,5,     4,5,6,7,8,9,
            8,9,10,11,12,13,  12,13,14,15,16,17,
            16,17,18,19,20,21,20,21,22,23,24,25,
            24,25,26,27,28,29,28,29,30,31,32,1
        };

        static readonly byte[] PermP =
        {
            16,7,20,21,29,12,28,17,  1,15,23,26,5,18,31,10,
            2,8,24,14,32,27,3,9,    19,13,30,6,22,11,4,25
        };

        static readonly byte[,] SBox =
        {
            {
                14,4,13,1,2,15,11,8,3,10,6,12,5,9,0,7,
                0,15,7,4,14,2,13,1,10,6,12,11,9,5,3,8,
                4,1,14,8,13,6,2,11,15,12,9,7,3,10,5,0,
                15,12,8,2,4,9,1,7,5,11,3,14,10,0,6,13
            },
            {
                15,1,8,14,6,11,3,4,9,7,2,13,12,0,5,10,
                3,13,4,7,15,2,8,14,12,0,1,10,6,9,11,5,
                0,14,7,11,10,4,13,1,5,8,12,6,9,3,2,15,
                13,8,10,1,3,15,4,2,11,6,7,12,0,5,14,9
            },
            {
                10,0,9,14,6,3,15,5,1,13,12,7,11,4,2,8,
                13,7,0,9,3,4,6,10,2,8,5,14,12,11,15,1,
                13,6,4,9,8,15,3,0,11,1,2,12,5,10,14,7,
                1,10,13,0,6,9,8,7,4,15,14,3,11,5,2,12
            },
            {
                7,13,14,3,0,6,9,10,1,2,8,5,11,12,4,15,
                13,8,11,5,6,15,0,3,4,7,2,12,1,10,14,9,
                10,6,9,0,12,11,7,13,15,1,3,14,5,2,8,4,
                3,15,0,6,10,1,13,8,9,4,5,11,12,7,2,14
            },
            {
                2,12,4,1,7,10,11,6,8,5,3,15,13,0,14,9,
                14,11,2,12,4,7,13,1,5,0,15,10,3,9,8,6,
                4,2,1,11,10,13,7,8,15,9,12,5,6,3,0,14,
                11,8,12,7,1,14,2,13,6,15,0,9,10,4,5,3
            },
            {
                12,1,10,15,9,2,6,8,0,13,3,4,14,7,5,11,
                10,15,4,2,7,12,9,5,6,1,13,14,0,11,3,8,
                9,14,15,5,2,8,12,3,7,0,4,10,1,13,11,6,
                4,3,2,12,9,5,15,10,11,14,1,7,6,0,8,13
            },
            {
                4,11,2,14,15,0,8,13,3,12,9,7,5,10,6,1,
                13,0,11,7,4,9,1,10,14,3,5,12,2,15,8,6,
                1,4,11,13,12,3,7,14,10,15,6,8,0,5,9,2,
                6,11,13,8,1,4,10,7,9,5,0,15,14,2,3,12
            },
            {
                13,2,8,4,6,15,11,1,10,9,3,14,5,0,12,7,
                1,15,13,8,10,3,7,4,12,5,6,11,0,14,9,2,
                7,11,4,1,9,12,14,2,0,6,10,13,15,3,5,8,
                2,1,14,7,4,10,8,13,15,12,9,0,3,5,6,11
            }
        };

        static ulong[] BuildSubkeys(byte[] key)
        {
            ulong k64 = 0;
            for (int i = 0; i < 8; i++) k64 = (k64 << 8) | key[i];
            ulong perm = 0;
            for (int i = 0; i < 56; i++)
                perm = (perm << 1) | ((k64 >> (64 - PC1[i])) & 1UL);
            uint c = (uint)((perm >> 28) & 0x0FFFFFFFUL);
            uint d = (uint)(perm & 0x0FFFFFFFUL);
            ulong[] sub = new ulong[16];
            for (int r = 0; r < 16; r++)
            {
                int sh = Shifts[r];
                c = ((c << sh) | (c >> (28 - sh))) & 0x0FFFFFFFU;
                d = ((d << sh) | (d >> (28 - sh))) & 0x0FFFFFFFU;
                ulong cd = ((ulong)c << 28) | d;
                ulong sk = 0;
                for (int i = 0; i < 48; i++)
                    sk = (sk << 1) | ((cd >> (56 - PC2[i])) & 1UL);
                sub[r] = sk;
            }
            return sub;
        }

        static ulong DesBlock(ulong block, ulong[] subkeys, bool encrypt)
        {
            ulong p = 0;
            for (int i = 0; i < 64; i++)
                p = (p << 1) | ((block >> (64 - IP[i])) & 1UL);
            uint l = (uint)(p >> 32);
            uint r = (uint)(p & 0xFFFFFFFFUL);
            for (int round = 0; round < 16; round++)
            {
                ulong sk = subkeys[encrypt ? round : 15 - round];
                ulong exp = 0;
                for (int i = 0; i < 48; i++)
                    exp = (exp << 1) | ((r >> (32 - Exp[i])) & 1U);
                ulong x = exp ^ sk;
                uint sOut = 0;
                for (int b = 0; b < 8; b++)
                {
                    int chunk = (int)((x >> (42 - b * 6)) & 0x3FUL);
                    int row = ((chunk & 0x20) >> 4) | (chunk & 1);
                    int col = (chunk >> 1) & 0x0F;
                    sOut = (sOut << 4) | SBox[b, row * 16 + col];
                }
                uint f = 0;
                for (int i = 0; i < 32; i++)
                    f = (f << 1) | ((sOut >> (32 - PermP[i])) & 1U);
                uint nextR = l ^ f;
                l = r;
                r = nextR;
            }
            ulong combined = ((ulong)r << 32) | l;
            ulong res = 0;
            for (int i = 0; i < 64; i++)
                res = (res << 1) | ((combined >> (64 - FP[i])) & 1UL);
            return res;
        }

        internal static byte[] DesEcb(byte[] key, byte[] data, bool encrypt)
        {
            if (key == null || key.Length != 8) throw new ArgumentException("DES key must be 8 bytes");
            if (data == null || (data.Length % 8) != 0) throw new ArgumentException("DES data must be multiple of 8 bytes");
            ulong[] sub = BuildSubkeys(key);
            byte[] output = new byte[data.Length];
            for (int off = 0; off < data.Length; off += 8)
            {
                ulong blk = 0;
                for (int i = 0; i < 8; i++) blk = (blk << 8) | data[off + i];
                ulong enc = DesBlock(blk, sub, encrypt);
                for (int i = 7; i >= 0; i--)
                {
                    output[off + i] = (byte)(enc & 0xFF);
                    enc >>= 8;
                }
            }
            return output;
        }

        static byte[] Pw8(string pw)
        {
            byte[] raw = Encoding.ASCII.GetBytes(pw);
            byte[] b = new byte[8];
            for (int i = 0; i < 8 && i < raw.Length; i++) b[i] = raw[i];
            return b;
        }

        public static byte[] Obfuscate(string pw)
        {
            return DesEcb(EngineKey, Pw8(pw), true);
        }

        public static string Deobfuscate(byte[] blob)
        {
            byte[] p = DesEcb(EngineKey, blob, false);
            int n = p.Length;
            while (n > 0 && p[n - 1] == 0) n--;
            return Encoding.ASCII.GetString(p, 0, n);
        }

        public static byte[] RfbResponse(string pw, byte[] challenge)
        {
            return DesEcb(BitRevAll(Pw8(pw)), challenge, true);
        }
    }
}