using System;
using System.IO;
using System.Text;
using System.Threading;

namespace NewLanVncViewer
{
    /// <summary>
    /// A 端引擎 → B 端显示通道的 RFB 中继。
    /// 只放行握手/像素相关消息，把 FramebufferUpdateRequest 强制夹紧到虚拟屏区域，
    /// 并丢弃键盘、鼠标、剪贴板消息；防止 B 端请求 A 的主屏或反向控制。
    /// </summary>
    internal sealed class RfbRegionRelay : IDisposable
    {
        readonly Stream engine;
        readonly Stream tls;
        readonly int rx, ry, rw, rh;
        volatile bool closed;
        int closeOnce;
        Thread upThread;
        Thread downThread;
        public event Action Closed;

        public RfbRegionRelay(Stream engine, Stream tls, int x, int y, int w, int h)
        {
            this.engine = engine;
            this.tls = tls;
            rx = x;
            ry = y;
            rw = w;
            rh = h;
        }

        public void Start()
        {
            upThread = new Thread(ServerToClient);
            upThread.IsBackground = true;
            upThread.Start();
            downThread = new Thread(ClientToServer);
            downThread.IsBackground = true;
            downThread.Start();
        }

        void ServerToClient()
        {
            byte[] buf = new byte[65536];
            try
            {
                while (!closed)
                {
                    int n = engine.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    tls.Write(buf, 0, n);
                    tls.Flush();
                }
            }
            catch (Exception) { }
            Close();
        }

        void ClientToServer()
        {
            try
            {
                // RFB 3.8 + VNC auth 的客户端前 30 字节：版本 12、安全类型 1、
                // challenge response 16、ClientInit 1。原样转发，不解析。
                int handshake = 0;
                byte[] small = new byte[64];
                while (handshake < 30)
                {
                    int need = 30 - handshake;
                    int n = tls.Read(small, 0, need);
                    if (n <= 0) return;
                    engine.Write(small, 0, n);
                    engine.Flush();
                    handshake += n;
                }

                while (!closed)
                {
                    int type = tls.ReadByte();
                    if (type < 0) return;
                    if (type == 0)
                    {
                        // SetPixelFormat: 20 bytes total
                        byte[] body = ReadExact(19);
                        if (body == null) return;
                        engine.WriteByte(0);
                        engine.Write(body, 0, body.Length);
                        engine.Flush();
                    }
                    else if (type == 2)
                    {
                        // SetEncodings: type + pad + count + count*4
                        byte[] head = ReadExact(3);
                        if (head == null) return;
                        int count = (head[1] << 8) | head[2];
                        byte[] enc = ReadExact(count * 4);
                        if (enc == null) return;
                        engine.WriteByte(2);
                        engine.Write(head, 0, head.Length);
                        engine.Write(enc, 0, enc.Length);
                        engine.Flush();
                    }
                    else if (type == 3)
                    {
                        // FramebufferUpdateRequest: incremental + x/y/w/h
                        byte[] req = ReadExact(9);
                        if (req == null) return;
                        int x = (req[1] << 8) | req[2];
                        int y = (req[3] << 8) | req[4];
                        int w = (req[5] << 8) | req[6];
                        int h = (req[7] << 8) | req[8];
                        int x0 = Math.Max(x, rx);
                        int y0 = Math.Max(y, ry);
                        int x1 = Math.Min(x + w, rx + rw);
                        int y1 = Math.Min(y + h, ry + rh);
                        if (x1 <= x0 || y1 <= y0)
                        {
                            // 请求完全在区域外：换成区域原点的 1×1，保持更新循环不断。
                            x0 = rx; y0 = ry; x1 = rx + 1; y1 = ry + 1;
                        }
                        byte[] outReq = new byte[10];
                        outReq[0] = 3;
                        outReq[1] = req[0];
                        outReq[2] = (byte)(x0 >> 8); outReq[3] = (byte)x0;
                        outReq[4] = (byte)(y0 >> 8); outReq[5] = (byte)y0;
                        int ww = x1 - x0, hh = y1 - y0;
                        outReq[6] = (byte)(ww >> 8); outReq[7] = (byte)ww;
                        outReq[8] = (byte)(hh >> 8); outReq[9] = (byte)hh;
                        engine.Write(outReq, 0, outReq.Length);
                        engine.Flush();
                    }
                    else if (type == 4)
                    {
                        if (ReadExact(7) == null) return;   // KeyEvent: drop
                    }
                    else if (type == 5)
                    {
                        if (ReadExact(5) == null) return;   // PointerEvent: drop
                    }
                    else if (type == 6)
                    {
                        if (ReadExact(3) == null) return;   // CutText: 3 bytes padding
                        byte[] lenBuf = ReadExact(4);
                        if (lenBuf == null) return;
                        int len = (lenBuf[0] << 24) | (lenBuf[1] << 16) |
                                  (lenBuf[2] << 8) | lenBuf[3];
                        if (len < 0 || len > 1024 * 1024) return;
                        if (ReadExact(len) == null) return; // CutText: drop
                    }
                    else
                    {
                        Log.Write("display relay: unexpected client message " + type);
                        return;
                    }
                }
            }
            catch (Exception) { }
            Close();
        }

        byte[] ReadExact(int n)
        {
            if (n < 0) return null;
            byte[] b = new byte[n];
            int off = 0;
            while (off < n)
            {
                int r = tls.Read(b, off, n - off);
                if (r <= 0) return null;
                off += r;
            }
            return b;
        }

        void Close()
        {
            if (Interlocked.Exchange(ref closeOnce, 1) != 0) return;
            closed = true;
            try { tls.Close(); } catch (Exception) { }
            try { engine.Close(); } catch (Exception) { }
            Action h = Closed;
            if (h != null) { try { h(); } catch (Exception) { } }
        }

        public void Dispose() { Close(); }
    }
}
