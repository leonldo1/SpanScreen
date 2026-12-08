using System;
using System.IO;

namespace NewLanVncViewer
{
    /// <summary>
    /// 请求被控端发送 Ctrl+Alt+Del。服务模式下才有效。
    /// </summary>
    internal static class SasClient
    {
        public static void Send(string host, int port, string password)
        {
            TlsConnection c = TlsConnection.ConnectSas(host, port);
            try
            {
                c.Stream.ReadTimeout = 15000;
                c.Stream.WriteTimeout = 15000;
                byte[] challenge = new byte[16];
                ReadExact(c.Stream, challenge, 0, 16);
                byte[] response = VncAuth.Response(password, challenge);
                c.Stream.Write(response, 0, response.Length);
                c.Stream.Flush();
                int status = c.Stream.ReadByte();
                if (status != 0) throw new Exception("认证失败（密码错误或服务端未升级）");
                c.Stream.WriteByte(1);
                c.Stream.Flush();
                int result = c.Stream.ReadByte();
                if (result == 2) throw new Exception("需安装服务模式（当前被控端为普通模式）");
                if (result == 3) throw new Exception("被控端未允许远程发送 Ctrl+Alt+Del（请在被控端勾选「允许远程 Ctrl+Alt+Del」）");
                if (result != 0) throw new Exception("系统拒绝了 Ctrl+Alt+Del");
            }
            finally
            {
                c.Dispose();
            }
        }

        static void ReadExact(Stream s, byte[] buf, int off, int len)
        {
            while (len > 0)
            {
                int n = s.Read(buf, off, len);
                if (n <= 0) throw new IOException("连接已关闭");
                off += n;
                len -= n;
            }
        }
    }
}
