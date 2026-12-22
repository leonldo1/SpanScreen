using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace NewLanVncViewer
{
    internal static class NativeClipboardWpf
    {
        [DllImport("user32.dll")]
        public static extern uint GetClipboardSequenceNumber();
    }

    /// <summary>
    /// 剪贴板通道：复用 16000 TLS（SNI nlv2-clip2.local），
    /// 文本走 UTF-8，图片走 PNG；用 VNC 密码做挑战应答认证。
    /// </summary>
    internal sealed class ClipboardClient : IDisposable
    {
        public const int MaxImageBytes = 20 * 1024 * 1024;
        /// <summary>剪贴板文件（format 5）单文件上限。</summary>
        public const int MaxFileBytes = 100 * 1024 * 1024;

        readonly TlsConnection conn;
        readonly Thread reader;
        readonly object writeLk = new object();
        volatile bool running;
        int failFlag;

        public event Action<string> TextReceived;
        public event Action<byte[]> ImageReceived;
        /// <summary>远端剪贴板文件（format 5）：相对路径列表 + 内容列表（目录项路径以 '/' 结尾）。</summary>
        public event Action<System.Collections.Generic.List<string>, System.Collections.Generic.List<byte[]>> FilesReceived;
        /// <summary>富文本：format(3=HTML,4=RTF)、纯文本副本、富文本内容。</summary>
        public event Action<int, string, string> RichReceived;
        public event Action<string> Disconnected;
        public bool IsConnected { get { return running; } }

        public static ClipboardClient Connect(string host, int port, string password)
        {
            TlsConnection c = TlsConnection.ConnectClip(host, port);
            try
            {
                c.Stream.ReadTimeout = 60000;
                c.Stream.WriteTimeout = 60000;
                byte[] challenge = new byte[16];
                ReadExact(c.Stream, challenge, 0, 16);
                byte[] response = VncAuth.Response(password, challenge);
                c.Stream.Write(response, 0, response.Length);
                c.Stream.Flush();
                int status = c.Stream.ReadByte();
                if (status != 0)
                    throw new Exception("剪贴板通道认证失败（密码错误或服务端未升级）");
                c.Stream.ReadTimeout = Timeout.Infinite;
                // SslStream.WriteTimeout 在 .NET Framework 下不保证传导到 Socket，必须设 Socket。
                // 发送在 UI 线程同步写，没有超时的话对端不读会直接冻住控制端。
                c.Stream.WriteTimeout = 10000;
                try { c.Tcp.SendTimeout = 10000; } catch (Exception) { }
                ClipboardClient cc = new ClipboardClient(c);
                cc.running = true;
                cc.reader.Start();
                return cc;
            }
            catch (Exception)
            {
                c.Dispose();
                throw;
            }
        }

        ClipboardClient(TlsConnection c)
        {
            conn = c;
            reader = new Thread(ReaderLoop);
            reader.IsBackground = true;
        }

        public void Send(string text)
        {
            SendFrame(1, Encoding.UTF8.GetBytes(text ?? ""));
        }

        public void SendImage(byte[] png)
        {
            if (png == null || png.Length == 0 || png.Length > MaxImageBytes) return;
            SendFrame(2, png);
        }

        /// <summary>
        /// 发富文本（3=HTML、4=RTF）。载荷 = u32 纯文本长度 + 纯文本 + 富文本，
        /// 同时带纯文本是为了让记事本/旧版被控端仍能粘贴内容。
        /// </summary>
        public void SendRich(int format, string plain, string rich)
        {
            if (string.IsNullOrEmpty(rich)) return;
            byte[] p = Encoding.UTF8.GetBytes(plain ?? "");
            byte[] r = Encoding.UTF8.GetBytes(rich);
            if (r.Length > 1024 * 1024) return;
            // 先发纯文本帧：旧版被控端不认识 3/4，会整帧丢弃，靠这一帧保住"至少文本能同步"。
            if (p.Length > 0) SendFrame(1, p);
            byte[] data = new byte[4 + p.Length + r.Length];
            data[0] = (byte)(p.Length >> 24);
            data[1] = (byte)(p.Length >> 16);
            data[2] = (byte)(p.Length >> 8);
            data[3] = (byte)p.Length;
            Buffer.BlockCopy(p, 0, data, 4, p.Length);
            Buffer.BlockCopy(r, 0, data, 4 + p.Length, r.Length);
            SendFrame(format, data);
        }

        /// <summary>
        /// 发剪贴板文件（format 5）：文件数 + 每个"名称 + 大小 + 内容"。
        /// 总量上限 MaxFileBytes。
        /// </summary>
        public void SendFiles(string[] names, byte[][] contents)
        {
            if (names == null || contents == null) return;
            int rawCount = Math.Min(names.Length, contents.Length);
            if (rawCount <= 0) return;
            // VR-13: 校验条目数 <= ushort.MaxValue 且每个 UTF-8 名称字节长度 <= ushort.MaxValue，防截断损坏帧。
            System.Collections.Generic.List<byte[]> encNames = new System.Collections.Generic.List<byte[]>();
            System.Collections.Generic.List<byte[]> encContents = new System.Collections.Generic.List<byte[]>();
            long total = 2;
            long maxTotal = (long)MaxFileBytes + 1024L * 1024;
            for (int i = 0; i < rawCount && encNames.Count < ushort.MaxValue; i++)
            {
                byte[] n = Encoding.UTF8.GetBytes(names[i] ?? "");
                if (n.Length == 0 || n.Length > ushort.MaxValue) continue;
                int len = contents[i] == null ? 0 : contents[i].Length;
                long entryBytes = 2L + n.Length + 8L + len;
                if (total + entryBytes > maxTotal) break;
                total += entryBytes;
                encNames.Add(n);
                encContents.Add(contents[i]);
            }
            if (encNames.Count == 0) return;
            byte[] data = new byte[(int)total];
            int p = 0;
            int count = encNames.Count;
            data[p++] = (byte)(count >> 8);
            data[p++] = (byte)count;
            for (int i = 0; i < count; i++)
            {
                byte[] n = encNames[i];
                data[p++] = (byte)(n.Length >> 8);
                data[p++] = (byte)n.Length;
                n.CopyTo(data, p); p += n.Length;
                long size = encContents[i] == null ? 0 : encContents[i].Length;
                for (int k = 0; k < 8; k++) data[p++] = (byte)(size >> (56 - k * 8));
                if (size > 0) { Buffer.BlockCopy(encContents[i], 0, data, p, (int)size); p += (int)size; }
            }
            SendFrame(5, data);
        }

        void SendFrame(int format, byte[] data)
        {
            if (!running) return;
            try
            {
                byte[] h = new byte[5];
                h[0] = (byte)format;
                h[1] = (byte)(data.Length >> 24);
                h[2] = (byte)(data.Length >> 16);
                h[3] = (byte)(data.Length >> 8);
                h[4] = (byte)data.Length;
                lock (writeLk)
                {
                    conn.Stream.Write(h, 0, 5);
                    conn.Stream.Write(data, 0, data.Length);
                    conn.Stream.Flush();
                }
            }
            catch (Exception)
            {
                Fail("剪贴板通道发送失败");
            }
        }

        void ReaderLoop()
        {
            try
            {
                while (running)
                {
                    byte[] h = new byte[5];
                    ReadExact(conn.Stream, h, 0, 5);
                    int format = h[0];
                    int len = (h[1] << 24) | (h[2] << 16) | (h[3] << 8) | h[4];
                    if (len < 0 || len > MaxFileBytes + 1024 * 1024) throw new IOException("剪贴板数据长度非法");
                    byte[] data = new byte[len];
                    if (len > 0) ReadExact(conn.Stream, data, 0, len);
                    if (format == 1)
                    {
                        Action<string> hnd = TextReceived;
                        if (hnd != null) hnd(Encoding.UTF8.GetString(data));
                    }
                    else if (format == 2)
                    {
                        Log.Write("clipboard image received: " + data.Length + " bytes");
                        Action<byte[]> hnd = ImageReceived;
                        if (hnd != null) hnd(data);
                    }
                    else if (format == 5)
                    {
                        // [文件数 u16] + 每个 [名长 u16][名][大小 u64][内容]
                        if (data.Length >= 2)
                        {
                            int count = (data[0] << 8) | data[1];
                            int p = 2;
                            System.Collections.Generic.List<string> names =
                                new System.Collections.Generic.List<string>();
                            System.Collections.Generic.List<byte[]> contents =
                                new System.Collections.Generic.List<byte[]>();
                            for (int i = 0; i < count && p + 10 <= data.Length; i++)
                            {
                                int nlen = (data[p] << 8) | data[p + 1]; p += 2;
                                if (nlen <= 0 || p + nlen + 8 > data.Length) break;
                                string name = Encoding.UTF8.GetString(data, p, nlen); p += nlen;
                                long size = 0;
                                for (int k = 0; k < 8; k++) size = (size << 8) | data[p + k];
                                p += 8;
                                // VR-13: 用减法比较避免 p + size 64位有符号整数溢出。
                                if (size < 0 || size > data.Length - p) break;
                                byte[] content = new byte[size];
                                if (size > 0) Buffer.BlockCopy(data, p, content, 0, (int)size);
                                p += (int)size;
                                names.Add(name);
                                contents.Add(content);
                            }
                            if (names.Count > 0)
                            {
                                Log.Write("clipboard files received: " + names.Count);
                                Action<System.Collections.Generic.List<string>, System.Collections.Generic.List<byte[]>> hnd = FilesReceived;
                                if (hnd != null) hnd(names, contents);
                            }
                        }
                    }
                    else if (format == 3 || format == 4)
                    {
                        if (data.Length < 4) continue;
                        int plainLen = (data[0] << 24) | (data[1] << 16) | (data[2] << 8) | data[3];
                        if (plainLen < 0 || plainLen > data.Length - 4) continue;
                        string plain = Encoding.UTF8.GetString(data, 4, plainLen);
                        string rich = Encoding.UTF8.GetString(data, 4 + plainLen, data.Length - 4 - plainLen);
                        Action<int, string, string> hnd = RichReceived;
                        if (hnd != null) hnd(format, plain, rich);
                    }
                }
            }
            catch (Exception)
            {
                Fail("剪贴板通道已断开");
            }
        }

        void Fail(string message)
        {
            if (Interlocked.Exchange(ref failFlag, 1) != 0) return;
            running = false;
            try { conn.Dispose(); } catch (Exception) { }
            Action<string> h = Disconnected;
            if (h != null) h(message);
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

        public void Dispose()
        {
            Interlocked.Exchange(ref failFlag, 1);
            running = false;
            try { conn.Dispose(); } catch (Exception) { }
        }
    }
}
