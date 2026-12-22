using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NewLanVncViewer;

namespace NewLanVnc.Collab
{
    /// <summary>
    /// 接收端共享舞台帧缓冲（BGRA32）：
    /// H.264 / PNG / JPEG 解码线程写入最新一整帧后台舞台像素，
    /// 任意数量的悬浮代理窗从这里零拷贝裁切自己对应的 (x, y, w, h) 矩形。
    /// </summary>
    internal sealed class CollabFrameStore
    {
        readonly object lk = new object();
        byte[] pixels;
        int width;
        int height;
        int stride;
        long version;

        public event Action FrameUpdated;

        public int Width { get { lock (lk) return width; } }
        public int Height { get { lock (lk) return height; } }
        public long Version { get { lock (lk) return version; } }

        public void PublishBgra(byte[] src, int srcW, int srcH, int srcStride)
        {
            if (src == null || srcW <= 0 || srcH <= 0 || srcStride < srcW * 4) return;
            int dstStride = srcW * 4;
            int need = dstStride * srcH;
            lock (lk)
            {
                if (pixels == null || pixels.Length < need)
                    pixels = new byte[need];
                if (srcStride == dstStride)
                {
                    Buffer.BlockCopy(src, 0, pixels, 0, need);
                }
                else
                {
                    for (int y = 0; y < srcH; y++)
                        Buffer.BlockCopy(src, y * srcStride, pixels, y * dstStride, dstStride);
                }
                width = srcW;
                height = srcH;
                stride = dstStride;
                version++;
            }
            Action cb = FrameUpdated;
            if (cb != null) { try { cb(); } catch (Exception) { } }
        }

        /// <summary>将指定矩形区域拷贝到代理窗的 WriteableBitmap（在 WPF UI 线程调用）。</summary>
        public bool CopyCropToBitmap(int stageX, int stageY, int cropW, int cropH,
            ref WriteableBitmap target)
        {
            if (cropW <= 0 || cropH <= 0) return false;
            lock (lk)
            {
                if (pixels == null || width <= 0 || height <= 0) return false;
                int x = Math.Max(0, Math.Min(stageX, width - 1));
                int y = Math.Max(0, Math.Min(stageY, height - 1));
                int w = Math.Min(cropW, width - x);
                int h = Math.Min(cropH, height - y);
                if (w <= 0 || h <= 0) return false;

                if (target == null || target.PixelWidth != w || target.PixelHeight != h)
                {
                    target = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                }
                int srcOff = y * stride + x * 4;
                target.WritePixels(new System.Windows.Int32Rect(0, 0, w, h), pixels, stride, srcOff);
                return true;
            }
        }

        /// <summary>自检用：读取指定像素 (B,G,R,A)。</summary>
        internal bool ReadPixel(int x, int y, out byte b, out byte g, out byte r)
        {
            b = g = r = 0;
            lock (lk)
            {
                if (pixels == null || x < 0 || y < 0 || x >= width || y >= height) return false;
                int off = y * stride + x * 4;
                b = pixels[off];
                g = pixels[off + 1];
                r = pixels[off + 2];
                return true;
            }
        }
    }

    /// <summary>
    /// 后台舞台视频发送器（复用现有 NlvDxgiCapture.dll：DXGI + H.264 硬件编码 + 停手无损 PNG 补清）。
    /// 注意：DXGI/D3D11 必须在同一条线程上 Start/Frame/Stop。
    /// </summary>
    internal sealed class CollabVideoSender : IDisposable
    {
        readonly Stream stream;
        readonly Rectangle stageBounds;
        readonly string ownerTag;
        readonly object sendLock = new object();
        readonly SemaphoreSlim ackSlots = new SemaphoreSlim(2, 2);
        Thread captureThread;
        Thread ackThread;
        volatile bool running;
        volatile bool streamDead;
        int seq;

        public bool Active { get { return running && !streamDead; } }
        public event Action<string> Disconnected;

        public CollabVideoSender(Stream videoStream, Rectangle bounds, string mediaOwner = "多屏协同")
        {
            stream = videoStream;
            stageBounds = bounds;
            ownerTag = string.IsNullOrEmpty(mediaOwner) ? "多屏协同" : mediaOwner;
        }

        public void Start()
        {
            if (running) return;
            running = true;

            ackThread = new Thread(AckLoop);
            ackThread.IsBackground = true;
            ackThread.Name = "CollabVidAck";
            ackThread.Start();

            captureThread = new Thread(CaptureLoop);
            captureThread.IsBackground = true;
            captureThread.Name = "CollabVidCap";
            captureThread.Start();
        }

        void AckLoop()
        {
            try
            {
                while (running && !streamDead)
                {
                    int b = stream.ReadByte();
                    if (b < 0) break;
                    try { ackSlots.Release(); } catch (SemaphoreFullException) { }
                }
            }
            catch (Exception e)
            {
                if (running && !streamDead) Log.Info("collab video ack: " + e.Message);
            }
            streamDead = true;
            try { ackSlots.Release(); } catch (Exception) { }
            if (running)
            {
                Action<string> cb = Disconnected;
                if (cb != null) { try { cb("视频发送通道已断开"); } catch (Exception) { } }
            }
        }

        void CaptureLoop()
        {
            bool h264 = true;
            bool started = false;
            NativeMediaLock.Slot capSlot = null;
            try
            {
                // CA-07 / DN-01: 获取进程级采集排他槽位，防与扩展屏/其他会话并发踩踏无锁 C++ 全局状态
                string busy;
                capSlot = NativeMediaLock.TryAcquireCapture(ownerTag, out busy);
                if (capSlot == null)
                {
                    Log.Info("collab video capture busy by " + busy);
                    return;
                }

                // 等待 VDD 显示栈稳定，避免 DXGI 首帧 ACCESS_LOST。
                Thread.Sleep(600);
                if (!running || streamDead) return;

                int rc;
                lock (NativeMediaLock.CaptureCallLock)
                {
                    // 多屏协同中对端原生硬件光标画在代理窗上方，禁用光标烘焙，避免双光标。
                    DxgiCapture.SetCursorCompose(false);
                    rc = DxgiCapture.StartH264(stageBounds.Left, stageBounds.Top,
                        stageBounds.Width, stageBounds.Height, 18000000, 1.0);
                    if (rc != 0)
                    {
                        Log.Info("collab video h264 start rc=" + rc + ", fallback jpeg");
                        h264 = false;
                        rc = DxgiCapture.Start(stageBounds.Left, stageBounds.Top,
                            stageBounds.Width, stageBounds.Height, 80, 1.0);
                    }
                }
                if (rc != 0)
                {
                    Log.Info("collab video capture start failed rc=" + rc);
                    return;
                }
                started = true;
                Log.Info("collab video sender active codec=" + (h264 ? "h264" : "jpeg") +
                    " stage=" + stageBounds);

                if (h264) LoopH264();
                else LoopJpeg();
            }
            catch (Exception e)
            {
                Log.Info("collab video sender: " + e.Message);
            }
            finally
            {
                if (started)
                {
                    lock (NativeMediaLock.CaptureCallLock)
                    {
                        try { DxgiCapture.StillCancel(); } catch (Exception) { }
                        try { DxgiCapture.Stop(); } catch (Exception) { }
                    }
                }
                if (capSlot != null) { try { capSlot.Dispose(); } catch (Exception) { } }
            }
        }

        void LoopH264()
        {
            byte[] pktBuf = new byte[4 * 1024 * 1024];
            byte[] pngBuf = new byte[12 * 1024 * 1024];
            Stopwatch sw = Stopwatch.StartNew();
            long lastChangeMs = sw.ElapsedMilliseconds;
            bool stillSent = false;
            bool stillStarted = false;
            int errStreak = 0;

            while (running && !streamDead)
            {
                int len, w, h, kf, changed;
                ulong hash;
                int rc;
                lock (NativeMediaLock.CaptureCallLock)
                {
                    rc = DxgiCapture.FrameH264(pktBuf, pktBuf.Length, out len, out w, out h,
                        33, out kf, out hash, out changed);
                }
                if (rc < 0)
                {
                    errStreak++;
                    Thread.Sleep(100);
                    // 遇到 DXGI_ERROR_ACCESS_LOST (rc=-2) 等显示栈重建时自动重建采集，避免黑屏卡死
                    if (errStreak >= 5 && running && !streamDead)
                    {
                        errStreak = 0;
                        int rrc;
                        lock (NativeMediaLock.CaptureCallLock)
                        {
                            try { DxgiCapture.StillCancel(); } catch (Exception) { }
                            try { DxgiCapture.Stop(); } catch (Exception) { }
                            DxgiCapture.SetCursorCompose(false);
                            rrc = DxgiCapture.StartH264(stageBounds.Left, stageBounds.Top,
                                stageBounds.Width, stageBounds.Height, 18000000, 1.0);
                        }
                        stillStarted = false;
                        stillSent = false;
                        Log.Info("collab video h264 restart rc=" + rrc);
                        if (rrc != 0) Thread.Sleep(400);
                    }
                    continue;
                }
                errStreak = 0;
                if (changed != 0)
                {
                    lastChangeMs = sw.ElapsedMilliseconds;
                    stillSent = false;
                    if (stillStarted)
                    {
                        lock (NativeMediaLock.CaptureCallLock) DxgiCapture.StillCancel();
                        stillStarted = false;
                    }
                }
                if (rc == 0 && len > 0)
                {
                    int flags = 2 | (kf != 0 ? 1 : 0);
                    if (!SendFrameWithAck(pktBuf, len, w, h, flags)) break;
                    continue;
                }

                // 画面静止 800ms 后补一帧无损 PNG，保证飞书/代码文字锐利清晰。
                if (!stillSent && (sw.ElapsedMilliseconds - lastChangeMs) >= 800)
                {
                    if (!stillStarted)
                    {
                        int sr;
                        lock (NativeMediaLock.CaptureCallLock) sr = DxgiCapture.StillStart();
                        if (sr == 0) stillStarted = true;
                    }
                    else
                    {
                        int pl, pw, ph;
                        int pr;
                        lock (NativeMediaLock.CaptureCallLock)
                            pr = DxgiCapture.StillPoll(pngBuf, pngBuf.Length, out pl, out pw, out ph);
                        if (pr == 0 && pl > 0)
                        {
                            stillStarted = false;
                            stillSent = true;
                            if (!SendFrameWithAck(pngBuf, pl, pw, ph, 4)) break;
                        }
                        else if (pr < 0)
                        {
                            stillStarted = false;
                            stillSent = true;
                        }
                    }
                }
                Thread.Sleep(10);
            }
        }

        void LoopJpeg()
        {
            byte[] buf = new byte[4 * 1024 * 1024];
            while (running && !streamDead)
            {
                int len, w, h;
                int rc;
                lock (NativeMediaLock.CaptureCallLock)
                    rc = DxgiCapture.Frame(buf, buf.Length, out len, out w, out h, 50);
                if (rc == 0 && len > 0)
                {
                    if (!SendFrameWithAck(buf, len, w, h, 0)) break;
                }
                else if (rc < 0)
                {
                    Thread.Sleep(100);
                }
            }
        }

        bool SendFrameWithAck(byte[] data, int len, int w, int h, int flags)
        {
            if (!ackSlots.Wait(1500))
            {
                if (!running || streamDead) return false;
            }
            if (!running || streamDead) return false;
            try
            {
                byte[] hdr = new byte[24];
                hdr[0] = (byte)'N'; hdr[1] = (byte)'L'; hdr[2] = (byte)'V'; hdr[3] = (byte)'V';
                Buffer.BlockCopy(BitConverter.GetBytes(w), 0, hdr, 4, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(h), 0, hdr, 8, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(len), 0, hdr, 12, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(++seq), 0, hdr, 16, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(flags), 0, hdr, 20, 4);
                lock (sendLock)
                {
                    stream.Write(hdr, 0, hdr.Length);
                    stream.Write(data, 0, len);
                    stream.Flush();
                }
                return true;
            }
            catch (Exception)
            {
                streamDead = true;
                return false;
            }
        }

        public void BeginStop()
        {
            running = false;
            streamDead = true;
            try { ackSlots.Release(); } catch (Exception) { }
        }

        public void Stop()
        {
            BeginStop();
            try { stream.Close(); } catch (Exception) { }
            Thread ct = captureThread;
            if (ct != null && ct.IsAlive) { try { ct.Join(1500); } catch (Exception) { } }
            captureThread = null;
            ackThread = null;
        }

        public void Dispose()
        {
            Stop();
            try { ackSlots.Dispose(); } catch (Exception) { }
        }
    }

    /// <summary>
    /// 接收对端舞台视频流，通过 NlvH264Decoder.dll 解码到 CollabFrameStore。
    /// </summary>
    internal sealed class CollabVideoReceiver : IDisposable
    {
        readonly Stream stream;
        readonly CollabFrameStore store;
        readonly int expectedW;
        readonly int expectedH;
        readonly string ownerTag;
        Thread recvThread;
        volatile bool running;

        public event Action<string> Disconnected;

        public CollabVideoReceiver(Stream videoStream, CollabFrameStore frameStore, int w, int h,
            string mediaOwner = "多屏协同")
        {
            stream = videoStream;
            store = frameStore;
            expectedW = w > 0 && w <= 8192 ? w : 1920;
            expectedH = h > 0 && h <= 8192 ? h : 1080;
            ownerTag = string.IsNullOrEmpty(mediaOwner) ? "多屏协同" : mediaOwner;
        }

        public void Start()
        {
            if (running) return;
            running = true;
            recvThread = new Thread(RecvLoop);
            recvThread.IsBackground = true;
            recvThread.Name = "CollabVidRecv";
            recvThread.Start();
        }

        void RecvLoop()
        {
            bool decStarted = false;
            int decW = 0, decH = 0;
            byte[] h264Out = null;
            NativeMediaLock.Slot decSlot = null;
            try
            {
                byte[] hdr = new byte[24];
                while (running)
                {
                    if (CollabProtocol.ReadExact(stream, hdr, 0, 24) < 24) break;
                    if (hdr[0] != (byte)'N' || hdr[1] != (byte)'L' ||
                        hdr[2] != (byte)'V' || hdr[3] != (byte)'V')
                        throw new IOException("协同视频帧头无效");
                    int fw = BitConverter.ToInt32(hdr, 4);
                    int fh = BitConverter.ToInt32(hdr, 8);
                    int len = BitConverter.ToInt32(hdr, 12);
                    int flags = BitConverter.ToInt32(hdr, 20);
                    if (len <= 0 || len > 32 * 1024 * 1024)
                        throw new IOException("协同视频帧长度非法: " + len);
                    // CA-12: 校验远端帧宽高上限 [64, 8192]，防 32 位整数溢出诱发原生越界写
                    if ((fw != 0 && (fw < 64 || fw > 8192)) || (fh != 0 && (fh < 64 || fh > 8192)))
                        throw new IOException("协同视频帧尺寸非法: " + fw + "x" + fh);
                    byte[] data = new byte[len];
                    if (CollabProtocol.ReadExact(stream, data, 0, len) < len) break;

                    if ((flags & 2) != 0)
                    {
                        int tw = fw > 0 ? fw : expectedW;
                        int th = fh > 0 ? fh : expectedH;
                        if (tw < 64 || tw > 8192 || th < 64 || th > 8192)
                            throw new IOException("协同解码尺寸非法: " + tw + "x" + th);
                        long needLong = (long)tw * ((long)th + 32L) * 4L;
                        if (needLong <= 0 || needLong > 256L * 1024L * 1024L)
                            throw new IOException("协同解码缓冲区超限");

                        if (decSlot == null)
                        {
                            string busy;
                            decSlot = NativeMediaLock.TryAcquireDecoder(ownerTag, out busy);
                            if (decSlot == null) throw new Exception("H.264 解码器正被「" + busy + "」占用");
                        }

                        if (!decStarted || decW != tw || decH != th)
                        {
                            lock (NativeMediaLock.DecoderCallLock)
                            {
                                if (decStarted) { try { DisplayVideoDecoder.Stop(); } catch (Exception) { } decStarted = false; }
                                if (!NativeDecoder.Ensure()) throw new Exception("H.264 解码组件释放失败");
                                int dr0 = DisplayVideoDecoder.Start(tw, th);
                                if (dr0 != 0) throw new Exception("H.264 解码器启动失败 rc=" + dr0);
                                decStarted = true;
                                decW = tw;
                                decH = th;
                            }
                        }
                        int need = (int)needLong;
                        if (h264Out == null || h264Out.Length < need) h264Out = new byte[need];
                        int ol, ow, oh, dr;
                        lock (NativeMediaLock.DecoderCallLock)
                            dr = DisplayVideoDecoder.Frame(data, len, h264Out, h264Out.Length, out ol, out ow, out oh);
                        if (dr == 0 && ow > 0 && oh > 0 && ow <= 8192 && oh <= 8192 &&
                            (long)ow * oh * 4 <= h264Out.Length)
                        {
                            int dw = (fw > 0 && fw <= ow) ? fw : ow;
                            int dh = (fh > 0 && fh <= oh) ? fh : oh;
                            store.PublishBgra(h264Out, dw, dh, ow * 4);
                        }
                        SendAck();
                    }
                    else
                    {
                        // PNG (flags bit 4) 或 JPEG (flags == 0)
                        DecodeImageIntoStore(data);
                        SendAck();
                    }
                }
            }
            catch (Exception e)
            {
                if (running) Log.Info("collab video receiver: " + e.Message);
            }
            finally
            {
                if (decStarted)
                {
                    lock (NativeMediaLock.DecoderCallLock)
                    {
                        try { DisplayVideoDecoder.Stop(); } catch (Exception) { }
                    }
                }
                if (decSlot != null) { try { decSlot.Dispose(); } catch (Exception) { } }
                if (running)
                {
                    Action<string> cb = Disconnected;
                    if (cb != null) { try { cb("视频接收通道已断开"); } catch (Exception) { } }
                }
            }
        }

        void DecodeImageIntoStore(byte[] encoded)
        {
            using (MemoryStream ms = new MemoryStream(encoded))
            {
                // CA-12: 先延迟加载仅读图像头尺寸，拦截恶意超大 PNG/JPEG 解压炸弹 OOM
                BitmapDecoder dec = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                if (dec.Frames.Count == 0) return;
                BitmapFrame frame = dec.Frames[0];
                int w = frame.PixelWidth;
                int h = frame.PixelHeight;
                if (w < 1 || h < 1 || w > 8192 || h > 8192 || (long)w * h * 4L > 128L * 1024L * 1024L)
                    throw new IOException("协同补清图像尺寸超限: " + w + "x" + h);

                BitmapSource src = frame;
                if (src.Format != PixelFormats.Bgr32 && src.Format != PixelFormats.Bgra32)
                    src = new FormatConvertedBitmap(src, PixelFormats.Bgr32, null, 0);
                int stride = w * 4;
                byte[] buf = new byte[stride * h];
                src.CopyPixels(buf, stride, 0);
                store.PublishBgra(buf, w, h, stride);
            }
        }

        void SendAck()
        {
            try { stream.WriteByte(1); stream.Flush(); } catch (Exception) { }
        }

        public void BeginStop()
        {
            running = false;
        }

        public void Stop()
        {
            running = false;
            try { stream.Close(); } catch (Exception) { }
            Thread t = recvThread;
            if (t != null && t.IsAlive) { try { t.Join(1200); } catch (Exception) { } }
            recvThread = null;
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
