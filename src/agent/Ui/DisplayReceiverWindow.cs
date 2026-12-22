using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NewLanVncViewer;
using DisplayRfbClient = NewLanVncViewer.RfbClient;

namespace NewLanVnc
{
    /// <summary>
    /// 笔记本端全屏扩展屏接收窗：本地回环 Plain RFB，只解码/显示，不发送任何输入。
    /// 这是独立进程（--display-receiver），不占用受控端主界面/会话助手线程。
    /// </summary>
    internal sealed class DisplayReceiverWindow : Window
    {
        readonly string host;
        readonly int port;
        readonly string password;
        readonly int rx, ry, rw, rh;
        readonly Image image;
        readonly Canvas cursorLayer;
        readonly Image cursorImage;
        readonly Border hint;
        readonly DispatcherTimer renderTimer;
        readonly DispatcherTimer hintTimer;
        DisplayRfbClient client;
        readonly bool videoMode;
        readonly int videoCodec;
        readonly bool videoAck;
        System.Net.Sockets.TcpClient videoTcp;
        WriteableBitmap bitmap;
        WriteableBitmap videoBitmap;
        int bitmapX, bitmapY;
        bool disposed;
        bool remotePointerValid;
        int remotePointerX, remotePointerY;
        int pointerPending;
        int framePending;
        CursorInfo cursorShapeCache;
        // 5.7.0：视频独立光标（A 端小包，60fps；帧内不再烘焙光标）。
        // 5.7.2：不可变快照，视频线程一次发布，UI 线程只读同一版本。
        sealed class VideoCursorState
        {
            public readonly int X, Y, HotspotX, HotspotY;
            public readonly int ShapeW, ShapeH, ShapeVersion;
            public readonly bool Visible;
            public readonly byte[] Pixels;
            public VideoCursorState(int x, int y, int hx, int hy, bool visible,
                int sw, int sh, int version, byte[] pixels)
            {
                X = x; Y = y; HotspotX = hx; HotspotY = hy; Visible = visible;
                ShapeW = sw; ShapeH = sh; ShapeVersion = version; Pixels = pixels;
            }
        }
        volatile VideoCursorState videoCursor;
        BitmapSource videoCursorShape;
        int videoCursorRenderedVersion;
        int videoCursorPending;
        int videoCursorPackets, videoCursorShapes;
        bool videoCursorShownLogged;
        byte[] stillChunkBuf;
        int stillChunkTotal, stillChunkGot, stillChunkFrames;
        readonly Stopwatch renderWatch = new Stopwatch();
        bool hasActivated;
        DateTime shownAt;
        DateTime focusBurstStart;
        int focusBurst;

        const uint ES_CONTINUOUS = 0x80000000;
        const uint ES_SYSTEM_REQUIRED = 0x00000001;
        const uint ES_DISPLAY_REQUIRED = 0x00000002;
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint SetThreadExecutionState(uint flags);

        readonly byte[] videoAuthToken;

        public DisplayReceiverWindow(string host, int port, string password,
            int rx, int ry, int rw, int rh, bool video, int codec, bool ack, byte[] authToken = null)
        {
            this.host = host;
            this.port = port;
            this.password = password ?? "";
            this.rx = rx;
            this.ry = ry;
            this.rw = rw;
            this.rh = rh;
            this.videoMode = video;
            this.videoCodec = codec;
            this.videoAck = ack;
            this.videoAuthToken = authToken;

            Title = "SpanScreen 扩展屏";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = true;
            Topmost = true;
            Background = Brushes.Black;
            WindowStartupLocation = WindowStartupLocation.Manual;
            FontFamily = new FontFamily("Microsoft YaHei UI");
            FontSize = 13;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            Grid root = new Grid();
            root.Background = Brushes.Black;
            Content = root;

            image = new Image();
            image.Stretch = Stretch.Fill;
            image.HorizontalAlignment = HorizontalAlignment.Stretch;
            image.VerticalAlignment = VerticalAlignment.Stretch;
            image.Focusable = false;
            image.Cursor = Cursors.None;
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            root.Children.Add(image);

            cursorLayer = new Canvas();
            cursorLayer.IsHitTestVisible = false;
            root.Children.Add(cursorLayer);
            cursorImage = new Image();
            cursorImage.Stretch = Stretch.Fill;
            cursorImage.IsHitTestVisible = false;
            RenderOptions.SetBitmapScalingMode(cursorImage, BitmapScalingMode.HighQuality);
            cursorLayer.Children.Add(cursorImage);

            hint = new Border();
            hint.Background = new SolidColorBrush(Color.FromArgb(190, 20, 20, 20));
            hint.CornerRadius = new CornerRadius(4);
            hint.Padding = new Thickness(10, 6, 10, 6);
            hint.Margin = new Thickness(12);
            hint.HorizontalAlignment = HorizontalAlignment.Left;
            hint.VerticalAlignment = VerticalAlignment.Top;
            hint.IsHitTestVisible = false;
            TextBlock hintText = new TextBlock();
            hintText.Text = "主机扩展屏 · 按 Esc 退出 · Alt+Tab 使用本机";
            hintText.Foreground = Brushes.White;
            hintText.FontSize = 13;
            hint.Child = hintText;
            root.Children.Add(hint);

            renderTimer = new DispatcherTimer();
            // 新帧到达立即合并渲染；16ms 定时器只做兜底，不再把上限锁在 30 FPS。
            renderTimer.Interval = TimeSpan.FromMilliseconds(16);
            renderTimer.Tick += RenderTick;
            hintTimer = new DispatcherTimer();
            hintTimer.Interval = TimeSpan.FromSeconds(6);
            hintTimer.Tick += delegate { hintTimer.Stop(); hint.Visibility = Visibility.Collapsed; };

            Loaded += OnLoaded;
            Closed += OnClosed;
            PreviewKeyDown += OnKeyDown;
            Deactivated += delegate
            {
                if (disposed) return;
                // 只有用户确实激活过接收窗，才处理失焦。
                if (!hasActivated) return;
                bool alt = Keyboard.IsKeyDown(Key.LeftAlt) || Keyboard.IsKeyDown(Key.RightAlt);
                bool win = Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin);
                if (alt || win)
                {
                    // 用户主动 Alt+Tab / Win：按提示让出本机桌面。
                    // 刚弹出的 2 秒内不处理，避免启动瞬间的按键误判。
                    if ((DateTime.Now - shownAt).TotalSeconds < 2) return;
                    Topmost = false;
                    WindowState = WindowState.Minimized;
                    Log.Info("display receiver yielded alt=" + alt + " win=" + win);
                    return;
                }
                // 被控端窗口、任务栏、通知等抢焦点不是用户想退出扩展屏；
                // 宽限期内也要抢回，否则接收窗会一直留在后面露出本机桌面。
                DateTime now = DateTime.Now;
                if ((now - focusBurstStart).TotalSeconds > 3)
                {
                    focusBurstStart = now;
                    focusBurst = 0;
                }
                focusBurst++;
                if (focusBurst > 5)
                {
                    // 对方有程序在持续抢焦点：不要和它无限互抢，交还本机。
                    Topmost = false;
                    WindowState = WindowState.Minimized;
                    Log.Info("display receiver focus war, give up");
                    return;
                }
                Log.Info("display receiver deactivated without alt/win, re-activate");
                DispatcherTimer retry = new DispatcherTimer();
                retry.Interval = TimeSpan.FromMilliseconds(150);
                retry.Tick += delegate
                {
                    retry.Stop();
                    if (disposed || IsActive) return;
                    Topmost = true;
                    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                    ApplyBounds();
                    Activate();
                    Log.Info("display receiver reactivated active=" + IsActive);
                };
                retry.Start();
            };
            Activated += delegate
            {
                if (disposed) return;
                hasActivated = true;
                Topmost = true;
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                ApplyBounds();
                hint.Visibility = Visibility.Visible;
                hintTimer.Stop();
                hintTimer.Start();
            };
            SizeChanged += delegate { UpdateCursor(); };
        }

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            shownAt = DateTime.Now;
            ApplyBounds();
            Log.Info("display receiver shown left=" + Left + " top=" + Top +
                " size=" + Width + "x" + Height + " visible=" + IsVisible);
            Activate();
            Focus();
            hintTimer.Start();
            SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED);

            Task.Run(delegate { ConnectWorker(); });
        }

        void ApplyBounds()
        {
            try
            {
                System.Windows.Forms.Screen screen = System.Windows.Forms.Screen.PrimaryScreen;
                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                double sx = dpi.DpiScaleX <= 0 ? 1.0 : dpi.DpiScaleX;
                double sy = dpi.DpiScaleY <= 0 ? 1.0 : dpi.DpiScaleY;
                Left = screen.Bounds.Left / sx;
                Top = screen.Bounds.Top / sy;
                Width = screen.Bounds.Width / sx;
                Height = screen.Bounds.Height / sy;
            }
            catch (Exception) { WindowState = WindowState.Maximized; }
        }

        /// <summary>DN-12: 监听系统 DPI 实时变更并重排接收窗边界，避免修改缩放后画面错位。</summary>
        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            ApplyBounds();
        }

        void ConnectWorker()
        {
            if (videoMode) { VideoWorker(); return; }
            DisplayRfbClient c = null;
            try
            {
                c = new DisplayRfbClient(host, port, password);
                c.Plain = true;
                c.LocalHandshakeToken = videoAuthToken;
                // 接收端区域固定、不中途改分辨率，适合 1 帧请求流水线；
                // 普通查看器保持关闭，避免 DesktopSize/切区域顺序问题。
                c.PipelineEnabled = true;
                c.SetConnectViewRect(rx, ry, rw, rh);
                c.Connect();
                DisplayRfbClient ready = c;
                Dispatcher.BeginInvoke((Action)delegate { Attach(ready); });
            }
            catch (Exception e)
            {
                if (c != null) { try { c.Dispose(); } catch (Exception) { } }
                string msg = e.Message;
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (disposed) return;
                    hint.Visibility = Visibility.Visible;
                    ((TextBlock)hint.Child).Text = "扩展屏连接失败：" + msg + "\n按 Esc 退出";
                });
            }
        }

        /// <summary>
        /// 视频模式：24 字节头 + 负载。5A=JPEG；5B=H.264（flags bit1）或 PNG 静止帧（bit2）。
        /// </summary>
        void VideoWorker()
        {
            System.Net.Sockets.TcpClient tcp = null;
            bool decoder = false;
            NativeMediaLock.Slot decSlot = null;
            byte[] h264Buf = null;
            int h264Frames = 0, stillFrames = 0;
            try
            {
                tcp = new System.Net.Sockets.TcpClient();
                tcp.NoDelay = true;
                tcp.Connect(System.Net.IPAddress.Loopback, port);
                videoTcp = tcp;
                System.Net.Sockets.NetworkStream ns = tcp.GetStream();
                // P2-38: 先出示一次性随机 32 字节握手令牌，防止本地低权进程抢连
                if (videoAuthToken != null && videoAuthToken.Length > 0)
                {
                    ns.Write(videoAuthToken, 0, videoAuthToken.Length);
                    ns.Flush();
                }
                if (videoCodec == 2)
                {
                    string busy;
                    decSlot = NativeMediaLock.TryAcquireDecoder("扩展屏接收", out busy);
                    if (decSlot == null) throw new Exception("H.264 解码器正被「" + busy + "」占用");
                    lock (NativeMediaLock.DecoderCallLock)
                    {
                        if (!NativeDecoder.Ensure()) throw new Exception("H.264 解码组件释放失败");
                        int dr = DisplayVideoDecoder.Start(rw, rh);
                        Log.Info("display video h264 decoder start rc=" + dr + " " + rw + "x" + rh +
                            " ack=" + videoAck);
                        if (dr != 0) throw new Exception("H.264 解码器启动失败 rc=" + dr);
                        decoder = true;
                    }
                }
                byte[] hdr = new byte[24];
                while (!disposed)
                {
                    ReadExact(ns, hdr, hdr.Length);
                    if (hdr[0] != (byte)'N' || hdr[1] != (byte)'L' ||
                        hdr[2] != (byte)'V' || hdr[3] != (byte)'V')
                        throw new Exception("视频帧头无效");
                    int len = BitConverter.ToInt32(hdr, 12);
                    int fw = BitConverter.ToInt32(hdr, 4);
                    int fh = BitConverter.ToInt32(hdr, 8);
                    int flags = BitConverter.ToInt32(hdr, 20);
                    if (len <= 0 || len > 32 * 1024 * 1024) throw new Exception("视频帧长度异常");
                    byte[] data = new byte[len];
                    ReadExact(ns, data, len);

                    if ((flags & 8) != 0)
                    {
                        HandleVideoCursor(data, len);
                        continue;
                    }
                    if ((flags & 16) != 0)
                    {
                        HandleStillChunk(data, len, fw, fh);
                        continue;
                    }
                    if ((flags & 32) != 0)
                    {
                        stillChunkBuf = null;
                        stillChunkTotal = 0;
                        stillChunkGot = 0;
                        continue;
                    }
                    if ((flags & 4) != 0)
                    {
                        stillChunkBuf = null;
                        stillChunkTotal = 0;
                        stillChunkGot = 0;
                        // DN-13: 单张补清 PNG 损坏只跳过并回 ACK，绝不杀死整场扩展屏会话
                        BitmapImage still = null;
                        try { still = DecodeImage(data); }
                        catch (Exception ex) { Log.Info("display video still png decode skip: " + ex.Message); }
                        if (still != null)
                        {
                            if (stillFrames++ == 0)
                                Log.Info("display video first png still " + fw + "x" + fh +
                                    " bytes=" + len);
                            Dispatcher.Invoke((Action)delegate
                            {
                                if (disposed) return;
                                image.Source = still;
                                if (videoAck) Ack(ns);
                            });
                        }
                        else if (videoAck) Ack(ns);
                        continue;
                    }
                    if ((flags & 2) != 0)
                    {
                        // 画面恢复时 A 先发 H.264、后台分块可能在 abort 前刚好凑齐；
                        // 收到新视频就丢弃旧 PNG 半成品，避免反盖新画面。
                        stillChunkBuf = null;
                        stillChunkTotal = 0;
                        stillChunkGot = 0;
                        if (!decoder) throw new Exception("收到 H.264 帧但解码器未启动");
                        if (fw < 64 || fw > 8192 || fh < 64 || fh > 8192)
                            throw new Exception("H.264 帧尺寸异常: " + fw + "x" + fh);
                        // QSV 会把 1080 行补到 1088；多留 32 行，显示时再裁回 fw×fh（使用 long 防溢出）。
                        long needLong = (long)fw * ((long)fh + 32L) * 4L;
                        if (needLong <= 0 || needLong > 256L * 1024L * 1024L)
                            throw new Exception("H.264 输出缓冲区超限");
                        int need = (int)needLong;
                        if (h264Buf == null || h264Buf.Length < need)
                            h264Buf = new byte[need];
                        int ol, ow, oh, dr;
                        lock (NativeMediaLock.DecoderCallLock)
                        {
                            dr = DisplayVideoDecoder.Frame(data, len, h264Buf,
                                h264Buf == null ? 0 : h264Buf.Length, out ol, out ow, out oh);
                        }
                        if (dr == 1) { if (videoAck) Ack(ns); continue; }
                        if (dr != 0) throw new Exception("H.264 解码失败 rc=" + dr +
                            " " + ow + "x" + oh + " cap=" + (h264Buf == null ? 0 : h264Buf.Length));
                        int dw = (fw > 0 && fw <= ow) ? fw : ow;
                        int dh = (fh > 0 && fh <= oh) ? fh : oh;
                        if (h264Frames++ == 0)
                            Log.Info("display video first h264 frame " + dw + "x" + dh +
                                " dec=" + ow + "x" + oh + " bytes=" + len);
                        // 复用 WriteableBitmap：2160×1440 下不再每帧分配 12.4MB 大对象；
                        // Dispatcher.Invoke 等 UI 真正拷完再回 ACK，背压才反映消费速度。
                        Dispatcher.Invoke((Action)delegate
                        {
                            if (disposed) return;
                            if (videoBitmap == null || videoBitmap.PixelWidth != dw ||
                                videoBitmap.PixelHeight != dh)
                                videoBitmap = new WriteableBitmap(dw, dh, 96, 96,
                                    PixelFormats.Bgra32, null);
                            videoBitmap.WritePixels(new Int32Rect(0, 0, dw, dh),
                                h264Buf, ow * 4, 0, 0);
                            image.Source = videoBitmap;
                            if (videoAck) Ack(ns);
                        });
                        continue;
                    }

                    BitmapImage bmp = DecodeImage(data);
                    Dispatcher.Invoke((Action)delegate
                    {
                        if (disposed) return;
                        image.Source = bmp;
                        if (videoAck) Ack(ns);
                    });
                }
            }
            catch (Exception e)
            {
                if (disposed) return;
                string msg = e.Message;
                Log.Info("display video error: " + msg);
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (disposed) return;
                    hint.Visibility = Visibility.Visible;
                    ((TextBlock)hint.Child).Text = "扩展屏视频已断开：" + msg + "\n按 Esc 退出";
                });
            }
            finally
            {
                if (decoder)
                {
                    lock (NativeMediaLock.DecoderCallLock)
                    {
                        try { DisplayVideoDecoder.Stop(); } catch (Exception) { }
                    }
                }
                if (decSlot != null) { try { decSlot.Dispose(); } catch (Exception) { } }
                if (tcp != null) { try { tcp.Close(); } catch (Exception) { } }
            }
        }

        static BitmapImage DecodeImage(byte[] data)
        {
            BitmapImage bmp = new BitmapImage();
            using (System.IO.MemoryStream ms = new System.IO.MemoryStream(data, false))
            {
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
            }
            bmp.Freeze();
            return bmp;
        }

        static void ReadExact(System.IO.Stream s, byte[] buf, int n)
        {
            int got = 0;
            while (got < n)
            {
                int r = s.Read(buf, got, n - got);
                if (r <= 0) throw new Exception("视频连接已关闭");
                got += r;
            }
        }

        static void Ack(System.IO.Stream s)
        {
            try { s.WriteByte(1); } catch (Exception) { }
        }

        void Attach(DisplayRfbClient c)
        {
            if (disposed) { c.Dispose(); return; }
            client = c;
            Log.Info(string.Format("display receiver attached engine={0}x{1} view={2},{3} {4}x{5}",
                c.Width, c.Height, c.ViewX, c.ViewY, c.ViewW, c.ViewH));
            c.Disconnected += delegate(string msg)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (disposed) return;
                    hint.Visibility = Visibility.Visible;
                    ((TextBlock)hint.Child).Text = "扩展屏已断开：" + msg + "\n按 Esc 退出";
                    renderTimer.Stop();
                });
            };
            c.CursorChanged += delegate
            {
                Dispatcher.BeginInvoke((Action)delegate { UpdateCursor(); });
            };
            c.PointerPosChanged += delegate(int px, int py)
            {
                remotePointerX = px;
                remotePointerY = py;
                remotePointerValid = true;
                if (Interlocked.Exchange(ref pointerPending, 1) != 0) return;
                Dispatcher.BeginInvoke((Action)delegate
                {
                    Interlocked.Exchange(ref pointerPending, 0);
                    if (!disposed) UpdateCursor();
                });
            };
            // 收到新帧立即合并渲染：同一时刻只排一次 BeginInvoke，
            // 避免解码线程连发多帧把 UI 队列刷爆。
            c.FrameUpdated += delegate
            {
                if (disposed) return;
                if (Interlocked.Exchange(ref framePending, 1) != 0) return;
                Dispatcher.BeginInvoke(DispatcherPriority.Render, (Action)delegate
                {
                    Interlocked.Exchange(ref framePending, 0);
                    if (!disposed) RenderTick(null, null);
                });
            };
            RecreateBitmap();
            renderTimer.Start();
        }

        void RecreateBitmap()
        {
            if (client == null || client.Framebuffer == null) return;
            int vw = client.ViewW;
            int vh = client.ViewH;
            int vx = client.ViewX;
            int vy = client.ViewY;
            if (vw <= 0 || vh <= 0) return;
            lock (client.Framebuffer.Sync)
            {
                if (bitmap != null && bitmap.PixelWidth == vw && bitmap.PixelHeight == vh &&
                    bitmapX == vx && bitmapY == vy) return;
                bitmap = new WriteableBitmap(vw, vh, 96, 96, PixelFormats.Bgr32, null);
                bitmapX = vx;
                bitmapY = vy;
                image.Source = bitmap;
            }
        }

        void RenderTick(object sender, EventArgs e)
        {
            if (client == null || !client.IsConnected) return;
            Framebuffer fb = client.Framebuffer;
            if (fb == null) return;
            RecreateBitmap();
            if (bitmap == null) return;
            renderWatch.Reset();
            renderWatch.Start();
            lock (fb.Sync)
            {
                System.Collections.Generic.List<Int32Rect> rects = fb.TakeDirty();
                int vx = bitmapX;
                int vy = bitmapY;
                int vw = bitmap.PixelWidth;
                int vh = bitmap.PixelHeight;
                bitmap.Lock();
                try
                {
                    foreach (Int32Rect r in rects)
                    {
                        int x0 = Math.Max(r.X, vx);
                        int y0 = Math.Max(r.Y, vy);
                        int x1 = Math.Min(r.X + r.Width, vx + vw);
                        int y1 = Math.Min(r.Y + r.Height, vy + vh);
                        if (x1 <= x0 || y1 <= y0) continue;
                        Int32Rect src = new Int32Rect(x0, y0, x1 - x0, y1 - y0);
                        Int32Rect dst = new Int32Rect(x0 - vx, y0 - vy, src.Width, src.Height);
                        bitmap.WritePixels(src, fb.DisplayPixels, fb.Width * 4, dst.X, dst.Y);
                        bitmap.AddDirtyRect(dst);
                    }
                }
                finally { bitmap.Unlock(); }
            }
            renderWatch.Stop();
        }

        void HandleStillChunk(byte[] data, int len, int fw, int fh)
        {
            if (len < 16) return;
            int total = BitConverter.ToInt32(data, 0);
            int off = BitConverter.ToInt32(data, 4);
            int n = len - 16;
            if (total <= 0 || total > 32 * 1024 * 1024 || off < 0 || off + n > total)
                return;
            if (off == 0 || stillChunkBuf == null || stillChunkTotal != total)
            {
                stillChunkBuf = new byte[total];
                stillChunkTotal = total;
                stillChunkGot = 0;
            }
            if (off != stillChunkGot) return;
            Buffer.BlockCopy(data, 16, stillChunkBuf, off, n);
            stillChunkGot = off + n;
            if (stillChunkGot < total) return;

            byte[] png = stillChunkBuf;
            stillChunkBuf = null;
            stillChunkTotal = 0;
            stillChunkGot = 0;
            BitmapImage still = null;
            try { still = DecodeImage(png); }
            catch (Exception ex) { Log.Info("display video chunked png decode skip: " + ex.Message); return; }
            if (stillChunkFrames++ == 0)
                Log.Info("display video first chunked png " + fw + "x" + fh +
                    " bytes=" + total);
            Dispatcher.Invoke((Action)delegate
            {
                if (disposed) return;
                image.Source = still;
            });
        }

        void HandleVideoCursor(byte[] data, int len)
        {
            if (len < 32) return;
            if (videoCursorPackets++ == 0)
                Log.Info("display video first cursor len=" + len);
            int kind = BitConverter.ToInt32(data, 0);
            int x = BitConverter.ToInt32(data, 4);
            int y = BitConverter.ToInt32(data, 8);
            bool visible = BitConverter.ToInt32(data, 12) != 0;
            int sw = BitConverter.ToInt32(data, 16);
            int sh = BitConverter.ToInt32(data, 20);
            int hx = BitConverter.ToInt32(data, 24);
            int hy = BitConverter.ToInt32(data, 28);
            VideoCursorState old = videoCursor;
            byte[] px = old == null ? null : old.Pixels;
            int shapeW = old == null ? 0 : old.ShapeW;
            int shapeH = old == null ? 0 : old.ShapeH;
            int hotspotX = old == null ? 0 : old.HotspotX;
            int hotspotY = old == null ? 0 : old.HotspotY;
            int version = old == null ? 0 : old.ShapeVersion;
            if (kind == 1 && sw > 0 && sh > 0 && sw <= 512 && sh <= 512 &&
                len >= 32 + sw * sh * 4)
            {
                if (videoCursorShapes++ == 0)
                    Log.Info("display video first cursor shape " + sw + "x" + sh);
                try
                {
                    byte[] copy = new byte[sw * sh * 4];
                    Buffer.BlockCopy(data, 32, copy, 0, copy.Length);
                    px = copy;
                    shapeW = sw;
                    shapeH = sh;
                    hotspotX = hx;
                    hotspotY = hy;
                    version++;
                }
                catch (Exception) { }
            }
            videoCursor = new VideoCursorState(x, y, hotspotX, hotspotY, visible,
                shapeW, shapeH, version, px);
            if (Interlocked.Exchange(ref videoCursorPending, 1) != 0) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, (Action)delegate
            {
                Interlocked.Exchange(ref videoCursorPending, 0);
                if (!disposed) UpdateVideoCursor();
            });
        }

        void UpdateVideoCursor()
        {
            if (disposed) return;
            VideoCursorState s = videoCursor;
            if (s == null || !s.Visible || rw <= 0 || rh <= 0 ||
                image.ActualWidth <= 0 || image.ActualHeight <= 0)
            {
                cursorLayer.Visibility = Visibility.Collapsed;
                return;
            }
            if (s.Pixels != null && s.ShapeW > 0 && s.ShapeH > 0 &&
                s.ShapeVersion != videoCursorRenderedVersion)
            {
                try
                {
                    WriteableBitmap wb = new WriteableBitmap(s.ShapeW, s.ShapeH,
                        96, 96, PixelFormats.Bgra32, null);
                    wb.WritePixels(new Int32Rect(0, 0, s.ShapeW, s.ShapeH),
                        s.Pixels, s.ShapeW * 4, 0, 0);
                    videoCursorShape = wb;
                    videoCursorRenderedVersion = s.ShapeVersion;
                }
                catch (Exception)
                {
                    videoCursorShape = null;
                    videoCursorRenderedVersion = -1;
                }
            }
            if (videoCursorShape == null || s.ShapeW <= 0 || s.ShapeH <= 0)
            {
                cursorLayer.Visibility = Visibility.Collapsed;
                return;
            }
            double sx = image.ActualWidth / rw;
            double sy = image.ActualHeight / rh;
            if (!ReferenceEquals(cursorImage.Source, videoCursorShape))
                cursorImage.Source = videoCursorShape;
            cursorImage.Width = Math.Max(1, s.ShapeW * sx);
            cursorImage.Height = Math.Max(1, s.ShapeH * sy);
            Point origin = image.TranslatePoint(new Point(0, 0), this);
            Canvas.SetLeft(cursorImage,
                origin.X + s.X * sx - s.HotspotX * sx);
            Canvas.SetTop(cursorImage,
                origin.Y + s.Y * sy - s.HotspotY * sy);
            cursorLayer.Visibility = Visibility.Visible;
            if (!videoCursorShownLogged)
            {
                videoCursorShownLogged = true;
                Log.Info("display video cursor overlay at " +
                    Canvas.GetLeft(cursorImage).ToString("0.0") + "," +
                    Canvas.GetTop(cursorImage).ToString("0.0") + " size=" +
                    cursorImage.Width.ToString("0.0") + "x" +
                    cursorImage.Height.ToString("0.0"));
            }
        }

        void UpdateCursor()
        {
            if (disposed) return;
            if (videoMode) { UpdateVideoCursor(); return; }
            CursorInfo c = client != null ? client.Cursor : null;
            if (c == null || c.Width <= 0 || c.Height <= 0 || bitmap == null ||
                !remotePointerValid)
            {
                HideCursor();
                return;
            }
            int rx0 = remotePointerX - bitmapX;
            int ry0 = remotePointerY - bitmapY;
            if (rx0 < 0 || ry0 < 0 || rx0 >= bitmap.PixelWidth || ry0 >= bitmap.PixelHeight)
            {
                HideCursor();
                return;
            }
            double sx = image.ActualWidth / bitmap.PixelWidth;
            double sy = image.ActualHeight / bitmap.PixelHeight;
            try
            {
                // 只有光标形状真变了才重建 BitmapSource；PointerPos 每动一次都重建
                // 纹理会造成高频闪烁。位置更新只改 Canvas.Left/Top。
                if (!ReferenceEquals(cursorShapeCache, c))
                {
                    BitmapSource bmp = BitmapSource.Create(c.Width, c.Height, 96, 96,
                        PixelFormats.Bgra32, null, c.Bgra, c.Width * 4);
                    bmp.Freeze();
                    cursorImage.Source = bmp;
                    // 引擎光标按主机 96dpi 生成；直接按 DIP 尺寸画，等于跟随笔记本
                    // 自身 DPI 放大（200% 下 32px 光标画成 64 物理像素），不再变小。
                    cursorImage.Width = Math.Max(1, c.Width);
                    cursorImage.Height = Math.Max(1, c.Height);
                    cursorShapeCache = c;
                }
                Point origin = image.TranslatePoint(new Point(0, 0), this);
                Canvas.SetLeft(cursorImage, origin.X + rx0 * sx - c.HotspotX);
                Canvas.SetTop(cursorImage, origin.Y + ry0 * sy - c.HotspotY);
                cursorLayer.Visibility = Visibility.Visible;
            }
            catch (Exception) { cursorShapeCache = null; HideCursor(); }
        }

        void HideCursor()
        {
            cursorLayer.Visibility = Visibility.Collapsed;
        }

        void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        }

        void OnClosed(object sender, EventArgs e)
        {
            disposed = true;
            SetThreadExecutionState(ES_CONTINUOUS);
            renderTimer.Stop();
            hintTimer.Stop();
            if (client != null) { try { client.Dispose(); } catch (Exception) { } }
            if (videoTcp != null) { try { videoTcp.Close(); } catch (Exception) { } }
        }
    }
}
