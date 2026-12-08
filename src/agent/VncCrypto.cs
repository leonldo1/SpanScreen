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

        internal static byte[] DesEcb(byte[] key, byte[] data, bool encrypt)
        {
            using (DES d = DES.Create())
            {
                d.Mode = CipherMode.ECB;
                d.Padding = PaddingMode.None;
                d.Key = key;
                using (ICryptoTransform t = encrypt ? d.CreateEncryptor() : d.CreateDecryptor())
                    return t.TransformFinalBlock(data, 0, data.Length);
            }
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