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

            using (DES des = DES.Create())
            {
                des.Key = key;
                des.Mode = CipherMode.ECB;
                des.Padding = PaddingMode.None;
                using (ICryptoTransform enc = des.CreateEncryptor())
                    return enc.TransformFinalBlock(challenge, 0, 16);
            }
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
