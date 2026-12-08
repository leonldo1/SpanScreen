using System;
using System.IO;
using System.Net.Sockets;
using System.Text;

namespace NewLanVnc
{
    internal static class RfbClient
    {
        public static bool AuthCheck(string host, int port, string pw, out string detail)
        {
            detail = "";
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    c.ReceiveTimeout = 5000;
                    c.SendTimeout = 5000;
                    c.Connect(host, port);
                    using (NetworkStream s = c.GetStream())
                    {
                        byte[] ver = ReadExact(s, 12);
                        string vs = Encoding.ASCII.GetString(ver);
                        if (!vs.StartsWith("RFB ")) { detail = "非 RFB 协议: " + vs; return false; }
                        byte[] hello = Encoding.ASCII.GetBytes("RFB 003.008\n");
                        s.Write(hello, 0, hello.Length);
                        int[] types;
                        if (vs.Trim() == "RFB 003.003")
                        {
                            byte[] t = ReadExact(s, 4);
                            types = new int[] { (t[0] << 24) | (t[1] << 16) | (t[2] << 8) | t[3] };
                        }
                        else
                        {
                            int n = ReadExact(s, 1)[0];
                            byte[] tl = ReadExact(s, n);
                            types = new int[n];
                            for (int i = 0; i < n; i++) types[i] = tl[i];
                        }
                        bool has2 = false;
                        foreach (int t in types) if (t == 2) has2 = true;
                        if (!has2) { detail = "服务端未提供 VNC 认证(type 2)"; return false; }
                        s.WriteByte(2);
                        byte[] challenge = ReadExact(s, 16);
                        byte[] resp = VncCrypto.RfbResponse(pw, challenge);
                        s.Write(resp, 0, resp.Length);
                        byte[] res = ReadExact(s, 4);
                        int code = (res[0] << 24) | (res[1] << 16) | (res[2] << 8) | res[3];
                        if (code == 0) { detail = vs.Trim() + " / VNC auth OK"; return true; }
                        detail = "认证失败 result=" + code;
                        return false;
                    }
                }
            }
            catch (Exception e)
            {
                detail = "连接异常: " + e.Message;
                return false;
            }
        }

        public static byte[] ReadExact(Stream s, int n)
        {
            byte[] buf = new byte[n];
            int off = 0;
            while (off < n)
            {
                int r = s.Read(buf, off, n - off);
                if (r <= 0) throw new IOException("连接提前关闭");
                off += r;
            }
            return buf;
        }
    }
}