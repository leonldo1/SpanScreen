using System;
using System.Security.Cryptography;
using System.Text;

namespace NewLanVncViewer
{
    internal static class VncAuth
    {
        public static byte[] Response(string password, byte[] challenge)
        {
            byte[] key = new byte[8];
            byte[] pw = Encoding.ASCII.GetBytes(password ?? "");
            for (int i = 0; i < 8 && i < pw.Length; i++) key[i] = pw[i];
            for (int i = 0; i < 8; i++) key[i] = ReverseBits(key[i]);
            // VR-11: 使用纯 C# DES ECB 实现，不再因空口令/合法弱密钥口令抛 CryptographicException。
            byte[] blk = new byte[16];
            Buffer.BlockCopy(challenge, 0, blk, 0, 16);
            return VncCrypto.DesEcb(key, blk, true);
        }

        static byte ReverseBits(byte b)
        {
            int r = 0;
            for (int i = 0; i < 8; i++)
                if ((b & (1 << i)) != 0) r |= 1 << (7 - i);
            return (byte)r;
        }
    }
}
