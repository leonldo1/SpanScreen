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
        readonly Func<System.Drawing.Rectangle?> boundsProvider;
        readonly object rectLock = new object();
        int rx, ry, rw, rh;
        long lastBoundsRefreshTicks;
        volatile int serverBpp = 4;
        volatile bool closed;
        int closeOnce;
        Thread upThread;
        Thread downThread;
        public event Action Closed;

        public RfbRegionRelay(Stream engine, Stream tls, int x, int y, int w, int h,
            Func<System.Drawing.Rectangle?> liveBoundsProvider = null)
        {
            this.engine = engine;
            this.tls = tls;
            rx = x;
            ry = y;
            rw = w;
            rh = h;
            boundsProvider = liveBoundsProvider;
            lastBoundsRefreshTicks = DateTime.UtcNow.Ticks;
        }

        void RefreshBoundsIfNeeded(bool force)
        {
            if (boundsProvider == null) return;
            long now = DateTime.UtcNow.Ticks;
            if (!force && (now - Interlocked.Read(ref lastBoundsRefreshTicks)) < TimeSpan.FromMilliseconds(500).Ticks)
                return;
            Interlocked.Exchange(ref lastBoundsRefreshTicks, now);
            try
            {
                System.Drawing.Rectangle? live = boundsProvider();
                if (live == null || live.Value.Width <= 0 || live.Value.Height <= 0)
                {
                    Log.Write("display relay: vdd bounds lost, closing relay");
                    Close();
                    return;
                }
                lock (rectLock)
                {
                    rx = live.Value.X;
                    ry = live.Value.Y;
                    rw = live.Value.Width;
                    rh = live.Value.Height;
                }
            }
            catch (Exception) { }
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

        /// <summary>DN-14: 按 RFB 帧边界解析并丢弃 ServerCutText(3)，防宿主剪贴板单向泄露给 B 端。</summary>
        void ServerToClient()
        {
            try
            {
                byte[] ver = ReadExactFrom(engine, 12);
                if (ver == null) return;
                WriteFlush(tls, ver, 0, ver.Length);

                int count = engine.ReadByte();
                if (count < 0) return;
                tls.WriteByte((byte)count);
                if (count == 0)
                {
                    byte[] rlenB = ReadExactFrom(engine, 4);
                    if (rlenB == null) return;
                    WriteFlush(tls, rlenB, 0, 4);
                    int rlen = ReadBE32(rlenB, 0);
                    if (rlen > 0 && rlen <= 65536)
                    {
                        byte[] msg = ReadExactFrom(engine, rlen);
                        if (msg != null) WriteFlush(tls, msg, 0, msg.Length);
                    }
                    return;
                }
                byte[] types = ReadExactFrom(engine, count);
                if (types == null) return;
                WriteFlush(tls, types, 0, types.Length);

                byte[] chal = ReadExactFrom(engine, 16);
                if (chal == null) return;
                WriteFlush(tls, chal, 0, 16);

                byte[] secRes = ReadExactFrom(engine, 4);
                if (secRes == null) return;
                WriteFlush(tls, secRes, 0, 4);
                if (ReadBE32(secRes, 0) != 0) return;

                byte[] initHdr = ReadExactFrom(engine, 24);
                if (initHdr == null) return;
                serverBpp = Math.Max(1, initHdr[4] / 8);
                int nameLen = ReadBE32(initHdr, 20);
                if (nameLen < 0 || nameLen > 65536) return;
                byte[] nameBytes = nameLen > 0 ? ReadExactFrom(engine, nameLen) : new byte[0];
                if (nameBytes == null) return;
                tls.Write(initHdr, 0, initHdr.Length);
                if (nameBytes.Length > 0) tls.Write(nameBytes, 0, nameBytes.Length);
                tls.Flush();

                while (!closed)
                {
                    int msgType = engine.ReadByte();
                    if (msgType < 0) break;
                    if (msgType == 0)
                    {
                        byte[] fh = ReadExactFrom(engine, 3);
                        if (fh == null) break;
                        int rects = (fh[1] << 8) | fh[2];
                        tls.WriteByte(0);
                        tls.Write(fh, 0, 3);
                        int curBpp = serverBpp;
                        for (int i = 0; i < rects; i++)
                        {
                            byte[] rhdr = ReadExactFrom(engine, 12);
                            if (rhdr == null) return;
                            int w = (rhdr[4] << 8) | rhdr[5];
                            int h = (rhdr[6] << 8) | rhdr[7];
                            int enc = ReadBE32(rhdr, 8);
                            tls.Write(rhdr, 0, 12);

                            if (enc == 0)
                            {
                                if (!CopyExact(engine, tls, (long)w * h * curBpp)) return;
                            }
                            else if (enc == 1)
                            {
                                if (!CopyExact(engine, tls, 4)) return;
                            }
                            else if (enc == 16)
                            {
                                byte[] lb = ReadExactFrom(engine, 4);
                                if (lb == null) return;
                                int zlen = ReadBE32(lb, 0);
                                if (zlen < 0 || zlen > 64 * 1024 * 1024) return;
                                tls.Write(lb, 0, 4);
                                if (!CopyExact(engine, tls, zlen)) return;
                            }
                            else if (enc == -239)
                            {
                                long pxBytes = (long)w * h * curBpp;
                                long maskBytes = (long)((w + 7) / 8) * h;
                                if (!CopyExact(engine, tls, pxBytes + maskBytes)) return;
                            }
                            else if (enc == -232) { }
                            else if (enc == -223) { RefreshBoundsIfNeeded(true); }
                            else
                            {
                                Log.Write("display relay: unsupported server encoding " + enc);
                                return;
                            }
                        }
                        tls.Flush();
                    }
                    else if (msgType == 1)
                    {
                        byte[] cm = ReadExactFrom(engine, 5);
                        if (cm == null) break;
                        int cnt = (cm[3] << 8) | cm[4];
                        tls.WriteByte(1);
                        tls.Write(cm, 0, 5);
                        if (!CopyExact(engine, tls, (long)cnt * 6)) break;
                        tls.Flush();
                    }
                    else if (msgType == 2)
                    {
                        tls.WriteByte(2);
                        tls.Flush();
                    }
                    else if (msgType == 3)
                    {
                        // DN-14: ServerCutText —— 丢弃不转发，避免宿主剪贴板单向泄露
                        byte[] pad = ReadExactFrom(engine, 3);
                        if (pad == null) break;
                        byte[] lb = ReadExactFrom(engine, 4);
                        if (lb == null) break;
                        int clen = ReadBE32(lb, 0);
                        if (clen < 0 || clen > 16 * 1024 * 1024) break;
                        if (!DiscardExact(engine, clen)) break;
                    }
                    else
                    {
                        Log.Write("display relay: unexpected server msg " + msgType);
                        break;
                    }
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
                        byte[] body = ReadExact(19);
                        if (body == null) return;
                        serverBpp = Math.Max(1, body[3] / 8);
                        engine.WriteByte(0);
                        engine.Write(body, 0, body.Length);
                        engine.Flush();
                    }
                    else if (type == 2)
                    {
                        // 仅放行可精确分帧的编码，配合 ServerToClient 过滤 ServerCutText
                        byte[] head = ReadExact(3);
                        if (head == null) return;
                        int count = (head[1] << 8) | head[2];
                        if (count > 256) return;
                        byte[] enc = ReadExact(count * 4);
                        if (enc == null) return;
                        System.Collections.Generic.List<int> allowed = new System.Collections.Generic.List<int>();
                        for (int i = 0; i < count; i++)
                        {
                            int e = ReadBE32(enc, i * 4);
                            if (e == 0 || e == 1 || e == 16 || e == -239 || e == -232 || e == -223)
                                allowed.Add(e);
                        }
                        if (allowed.Count == 0) allowed.Add(0);
                        byte[] outEnc = new byte[4 + allowed.Count * 4];
                        outEnc[0] = 2;
                        outEnc[2] = (byte)(allowed.Count >> 8);
                        outEnc[3] = (byte)allowed.Count;
                        for (int i = 0; i < allowed.Count; i++)
                        {
                            int v = allowed[i];
                            int off = 4 + i * 4;
                            outEnc[off] = (byte)(v >> 24);
                            outEnc[off + 1] = (byte)(v >> 16);
                            outEnc[off + 2] = (byte)(v >> 8);
                            outEnc[off + 3] = (byte)v;
                        }
                        engine.Write(outEnc, 0, outEnc.Length);
                        engine.Flush();
                    }
                    else if (type == 3)
                    {
                        RefreshBoundsIfNeeded(false);
                        if (closed) return;
                        byte[] req = ReadExact(9);
                        if (req == null) return;
                        int curX, curY, curW, curH;
                        lock (rectLock) { curX = rx; curY = ry; curW = rw; curH = rh; }
                        int x = (req[1] << 8) | req[2];
                        int y = (req[3] << 8) | req[4];
                        int w = (req[5] << 8) | req[6];
                        int h = (req[7] << 8) | req[8];
                        int x0 = Math.Max(x, curX);
                        int y0 = Math.Max(y, curY);
                        int x1 = Math.Min(x + w, curX + curW);
                        int y1 = Math.Min(y + h, curY + curH);
                        if (x1 <= x0 || y1 <= y0)
                        {
                            x0 = curX; y0 = curY; x1 = curX + 1; y1 = curY + 1;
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
            return ReadExactFrom(tls, n);
        }

        static byte[] ReadExactFrom(Stream s, int n)
        {
            if (n < 0) return null;
            byte[] b = new byte[n];
            int off = 0;
            while (off < n)
            {
                int r = s.Read(b, off, n - off);
                if (r <= 0) return null;
                off += r;
            }
            return b;
        }

        static bool CopyExact(Stream src, Stream dst, long bytes)
        {
            if (bytes < 0) return false;
            byte[] buf = new byte[32768];
            long rem = bytes;
            while (rem > 0)
            {
                int want = (int)Math.Min(buf.Length, rem);
                int n = src.Read(buf, 0, want);
                if (n <= 0) return false;
                dst.Write(buf, 0, n);
                rem -= n;
            }
            return true;
        }

        static bool DiscardExact(Stream src, long bytes)
        {
            if (bytes < 0) return false;
            byte[] buf = new byte[16384];
            long rem = bytes;
            while (rem > 0)
            {
                int want = (int)Math.Min(buf.Length, rem);
                int n = src.Read(buf, 0, want);
                if (n <= 0) return false;
                rem -= n;
            }
            return true;
        }

        static void WriteFlush(Stream dst, byte[] buf, int off, int len)
        {
            dst.Write(buf, off, len);
            dst.Flush();
        }

        static int ReadBE32(byte[] b, int off)
        {
            return (b[off] << 24) | (b[off + 1] << 16) | (b[off + 2] << 8) | b[off + 3];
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
