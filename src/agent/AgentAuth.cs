using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace NewLanVnc
{
    /// <summary>
    /// 网关（SYSTEM 服务）与用户会话助手之间的双向 HMAC 证明。
    /// 令牌本身不再通过网络传输；即使本地进程抢占回环端口，也只能看到 nonce 和 HMAC。
    /// </summary>
    internal static class AgentAuth
    {
        public const int NonceSize = 16;
        public const int ProofSize = 32;

        public static byte[] NewNonce()
        {
            byte[] b = new byte[NonceSize];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return b;
        }

        /// <summary>HMAC-SHA256(token, label || serverNonce || clientNonce)。</summary>
        public static byte[] Proof(string token, string label, byte[] serverNonce, byte[] clientNonce)
        {
            byte[] key = Encoding.ASCII.GetBytes(token ?? "");
            byte[] labelBytes = Encoding.ASCII.GetBytes(label ?? "");
            byte[] data = new byte[labelBytes.Length + serverNonce.Length + clientNonce.Length];
            int p = 0;
            Buffer.BlockCopy(labelBytes, 0, data, p, labelBytes.Length);
            p += labelBytes.Length;
            Buffer.BlockCopy(serverNonce, 0, data, p, serverNonce.Length);
            p += serverNonce.Length;
            Buffer.BlockCopy(clientNonce, 0, data, p, clientNonce.Length);
            using (HMACSHA256 h = new HMACSHA256(key)) return h.ComputeHash(data);
        }

        public static bool Equal(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        public static void ReadExact(Stream s, byte[] buf, int count)
        {
            int off = 0;
            while (count > 0)
            {
                int n = s.Read(buf, off, count);
                if (n <= 0) throw new IOException("连接已关闭");
                off += n;
                count -= n;
            }
        }
    }
}
