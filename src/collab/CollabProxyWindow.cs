using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace NewLanVnc.Collab
{
    /// <summary>
    /// 对端跨屏迁移过来的单个悬浮代理窗（或无焦点弹窗/右键菜单浮层）。
    /// 特性：
    /// 1) 直接从共享舞台帧缓冲（CollabFrameStore）按自身矩形零拷贝裁切渲染；
    /// 2) 弹窗/右键菜单使用 WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW，不抢父窗口焦点；
    /// 3) 本机 IME 中文组词框直接显示在当前屏幕代理窗上，上屏后以 Unicode 文本发给源主机；
    /// 4) 拖着代理窗撞向对端边界时自动触发“无缝拖回原主机”，同时顶部悬停条提供一键送回按钮。
    /// </summary>
    internal sealed class CollabProxyWindow : Window
    {
        const int GWL_EXSTYLE = -20;
        const int WS_EX_TOOLWINDOW = 0x00000080;
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int WM_MOUSEACTIVATE = 0x0021;
        const int MA_NOACTIVATE = 3;
        const int WM_IME_STARTCOMPOSITION = 0x010D;
        const int WM_IME_ENDCOMPOSITION = 0x010E;
        const int WM_MOUSEHWHEEL = 0x020E;

        [DllImport("user32.dll")]
        static extern int GetWindowLongW(IntPtr hwnd, int index);

        [DllImport("user32.dll")]
        static extern int SetWindowLongW(IntPtr hwnd, int index, int value);

        [DllImport("user32.dll")]
        static extern bool GetCursorPos(out POINT pt);

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; }

        readonly ulong remoteHwnd;
        readonly bool isPopup;
        readonly string peerName;
        readonly Action<ulong, int, int, byte, int> onMouse;
        readonly Action<ulong, ushort, ushort, bool, bool> onKey;
        readonly Action<ulong, string> onText;
        readonly Action<ulong, bool> onActivate;
        readonly Action<ulong, byte, int, int, int, int> onAction;
        readonly Action<ulong, CollabEdge, float, int, int, bool> onReturn;
        readonly Func<Rectangle> getPhysicalBounds;
        readonly Func<CollabEdge> getPeerEdge;

        readonly System.Windows.Controls.Image image;
        readonly Border hoverBar;
        readonly TextBlock hoverLabel;
        readonly DispatcherTimer postMoveRefreshTimer;
        WriteableBitmap bitmap;
        HwndSource hwndSource;

        const double ResizeBorderDip = 6.0;
        const int ResizeLeft = 1;
        const int ResizeRight = 2;
        const int ResizeTop = 4;
        const int ResizeBottom = 8;

        int stageX, stageY, stageW, stageH;
        int stageTotalW, stageTotalH;
        int dpiBoostPct;
        Rectangle lastPrimaryBounds;
        int dragStartStageX, dragStartStageY;
        bool leftButtonDownInProxy;
        bool observedMoveWhileDown;
        bool returnTriggeredThisDrag;
        int activeResizeEdge;
        POINT resizeStartCur;
        int resizeStartX, resizeStartY, resizeStartW, resizeStartH;
        int resizeCurX, resizeCurY, resizeCurW, resizeCurH;
        long lastResizeSendTicks;
        long suppressBlitUntilTicks;
        bool imeComposing;
        bool disposed;
        long lastRenderedFrameVersion = -1;
        CollabFrameStore boundStore;

        public ulong RemoteHwnd { get { return remoteHwnd; } }
        public bool IsPopup { get { return isPopup; } }
        public int StageX { get { return stageX; } }
        public int StageY { get { return stageY; } }
        public int StageW { get { return stageW; } }
        public int StageH { get { return stageH; } }
        public IntPtr NativeHandle { get; private set; }
        public bool IsActivelyDragging
        {
            get { return !disposed && !isPopup && leftButtonDownInProxy && observedMoveWhileDown && !returnTriggeredThisDrag; }
        }

        public CollabProxyWindow(
            ulong hwnd,
            bool popup,
            string peerDisplayName,
            Action<ulong, int, int, byte, int> mouseCb,
            Action<ulong, ushort, ushort, bool, bool> keyCb,
            Action<ulong, string> textCb,
            Action<ulong, bool> activateCb,
            Action<ulong, byte, int, int, int, int> actionCb,
            Action<ulong, CollabEdge, float, int, int, bool> returnCb,
            Func<Rectangle> physBoundsProvider,
            Func<CollabEdge> peerEdgeProvider)
        {
            remoteHwnd = hwnd;
            isPopup = popup;
            peerName = string.IsNullOrEmpty(peerDisplayName) ? "对端" : peerDisplayName;
            onMouse = mouseCb;
            onKey = keyCb;
            onText = textCb;
            onActivate = activateCb;
            onAction = actionCb;
            onReturn = returnCb;
            getPhysicalBounds = physBoundsProvider;
            getPeerEdge = peerEdgeProvider;

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.Manual;
            ShowInTaskbar = !popup;
            ShowActivated = !popup;
            Topmost = popup;
            Background = System.Windows.Media.Brushes.Black;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            Focusable = !popup;

            // 允许在代理窗内启用本地中文输入法（候选框直接在当前屏幕弹出）。
            InputMethod.SetIsInputMethodEnabled(this, !popup);

            Grid root = new Grid();
            root.Background = System.Windows.Media.Brushes.Black;
            root.Focusable = !popup;

            image = new System.Windows.Controls.Image();
            image.Stretch = Stretch.Fill;
            image.HorizontalAlignment = HorizontalAlignment.Stretch;
            image.VerticalAlignment = VerticalAlignment.Stretch;
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
            root.Children.Add(image);

            // 1px 细边框：便于一眼区分这是来自对端的协同窗口，几乎不占面积。
            Border frameBorder = new Border();
            frameBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(145, 59, 130, 246));
            frameBorder.BorderThickness = new Thickness(popup ? 0 : 1);
            frameBorder.IsHitTestVisible = false;
            root.Children.Add(frameBorder);

            if (!popup)
            {
                hoverBar = new Border();
                hoverBar.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(228, 22, 27, 34));
                hoverBar.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(180, 59, 130, 246));
                hoverBar.BorderThickness = new Thickness(1);
                hoverBar.CornerRadius = new CornerRadius(0, 0, 8, 8);
                hoverBar.Padding = new Thickness(8, 3, 6, 3);
                hoverBar.HorizontalAlignment = HorizontalAlignment.Center;
                hoverBar.VerticalAlignment = VerticalAlignment.Top;
                hoverBar.Visibility = Visibility.Collapsed;

                StackPanel sp = new StackPanel();
                sp.Orientation = Orientation.Horizontal;
                sp.VerticalAlignment = VerticalAlignment.Center;

                hoverLabel = new TextBlock();
                hoverLabel.Text = "来自 " + peerName;
                hoverLabel.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(226, 232, 240));
                hoverLabel.FontSize = 11.5;
                hoverLabel.FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI");
                hoverLabel.VerticalAlignment = VerticalAlignment.Center;
                hoverLabel.Margin = new Thickness(0, 0, 8, 0);
                sp.Children.Add(hoverLabel);

                Button btnBack = MakeMiniButton("拖回原机", System.Windows.Media.Color.FromRgb(59, 130, 246));
                btnBack.Click += delegate(object s, RoutedEventArgs e)
                {
                    e.Handled = true;
                    TriggerReturn(false);
                };
                sp.Children.Add(btnBack);

                Button btnClose = MakeMiniButton("×", System.Windows.Media.Color.FromRgb(220, 38, 38));
                btnClose.Margin = new Thickness(4, 0, 0, 0);
                btnClose.ToolTip = "关闭远端窗口";
                btnClose.Click += delegate(object s, RoutedEventArgs e)
                {
                    e.Handled = true;
                    if (onAction != null) onAction(remoteHwnd, CollabProtocol.ProxyActionClose, 0, 0, 0, 0);
                };
                sp.Children.Add(btnClose);

                hoverBar.Child = sp;
                hoverBar.MouseLeave += delegate { UpdateHoverBar(999); };
                root.Children.Add(hoverBar);
            }

            Content = root;

            postMoveRefreshTimer = new DispatcherTimer();
            postMoveRefreshTimer.Interval = TimeSpan.FromMilliseconds(160);
            postMoveRefreshTimer.Tick += delegate
            {
                postMoveRefreshTimer.Stop();
                if (disposed || activeResizeEdge != 0) return;
                suppressBlitUntilTicks = 0;
                lastRenderedFrameVersion = -1;
                if (boundStore != null) BlitFromStore(boundStore);
            };

            SourceInitialized += OnSourceInitialized;
            Activated += delegate { if (!disposed && !isPopup && onActivate != null) onActivate(remoteHwnd, true); };
            Deactivated += delegate
            {
                ReleaseHeldInputs();
                if (!disposed && !isPopup && onActivate != null) onActivate(remoteHwnd, false);
            };
            LostKeyboardFocus += delegate { ReleaseHeldInputs(); };
            LostMouseCapture += delegate
            {
                if (disposed) return;
                if (activeResizeEdge != 0) FinishEdgeResize(true);
                else if (heldRemoteButtons.Count > 0) ReleaseHeldInputs();
            };
            StateChanged += OnStateChanged;
            MouseMove += OnMouseMove;
            MouseDown += OnMouseDown;
            MouseUp += OnMouseUp;
            MouseWheel += OnMouseWheel;
            MouseLeave += delegate
            {
                UpdateHoverBar(999);
                if (activeResizeEdge == 0 && Cursor != null) Cursor = null;
            };
            PreviewKeyDown += OnPreviewKeyDown;
            PreviewKeyUp += OnPreviewKeyUp;
            PreviewTextInput += OnPreviewTextInput;
            Closed += delegate
            {
                postMoveRefreshTimer.Stop();
                if (activeResizeEdge != 0) FinishEdgeResize(false);
                ReleaseHeldInputs();
                disposed = true;
                if (hwndSource != null)
                {
                    try { hwndSource.RemoveHook(WndProcHook); } catch (Exception) { }
                    hwndSource = null;
                }
            };
        }

        static Button MakeMiniButton(string text, System.Windows.Media.Color bg)
        {
            Button b = new Button();
            b.Content = text;
            b.FontSize = 11;
            b.FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI");
            b.Foreground = System.Windows.Media.Brushes.White;
            b.Background = new SolidColorBrush(bg);
            b.BorderThickness = new Thickness(0);
            b.Padding = new Thickness(6, 1, 6, 1);
            b.Cursor = Cursors.Hand;
            b.Focusable = false;
            return b;
        }

        void OnSourceInitialized(object sender, EventArgs e)
        {
            WindowInteropHelper helper = new WindowInteropHelper(this);
            NativeHandle = helper.Handle;
            if (isPopup && NativeHandle != IntPtr.Zero)
            {
                int ex = GetWindowLongW(NativeHandle, GWL_EXSTYLE);
                SetWindowLongW(NativeHandle, GWL_EXSTYLE, ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
            }
            hwndSource = HwndSource.FromHwnd(NativeHandle);
            if (hwndSource != null) hwndSource.AddHook(WndProcHook);
        }

        IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_MOUSEACTIVATE && isPopup)
            {
                handled = true;
                return new IntPtr(MA_NOACTIVATE);
            }
            if (msg == WM_IME_STARTCOMPOSITION)
            {
                imeComposing = true;
            }
            else if (msg == WM_IME_ENDCOMPOSITION)
            {
                imeComposing = false;
            }
            else if (msg == WM_MOUSEHWHEEL)
            {
                int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                int sx, sy;
                GetCurrentStageMouse(out sx, out sy);
                if (onMouse != null) onMouse(remoteHwnd, sx, sy, CollabProtocol.MouseHWheel, delta);
                handled = true;
            }
            return IntPtr.Zero;
        }

        readonly Dictionary<ushort, bool> heldRemoteKeys = new Dictionary<ushort, bool>();
        readonly HashSet<byte> heldRemoteButtons = new HashSet<byte>();
        bool applyingRemoteState;

        void ReleaseHeldInputs()
        {
            if (heldRemoteKeys.Count > 0 && onKey != null)
            {
                List<KeyValuePair<ushort, bool>> ks = new List<KeyValuePair<ushort, bool>>(heldRemoteKeys);
                heldRemoteKeys.Clear();
                for (int i = 0; i < ks.Count; i++)
                    onKey(remoteHwnd, ks[i].Key, 0, false, ks[i].Value);
            }
            else heldRemoteKeys.Clear();

            if (heldRemoteButtons.Count > 0 && onMouse != null)
            {
                List<byte> bs = new List<byte>(heldRemoteButtons);
                heldRemoteButtons.Clear();
                int sx = stageX, sy = stageY;
                for (int i = 0; i < bs.Count; i++)
                    onMouse(remoteHwnd, sx, sy, CollabProtocol.MouseUp, bs[i]);
            }
            else heldRemoteButtons.Clear();
            leftButtonDownInProxy = false;
            observedMoveWhileDown = false;
            returnTriggeredThisDrag = false;
            if (IsMouseCaptured) { try { ReleaseMouseCapture(); } catch (Exception) { } }
        }

        void OnStateChanged(object sender, EventArgs e)
        {
            if (disposed || isPopup || onAction == null || applyingRemoteState) return;
            if (WindowState == WindowState.Minimized)
                onAction(remoteHwnd, CollabProtocol.ProxyActionMinimize, 0, 0, 0, 0);
            else if (WindowState == WindowState.Normal)
                onAction(remoteHwnd, CollabProtocol.ProxyActionRestore, 0, 0, 0, 0);
        }

        public void ApplyLayout(StageWindowInfo info, Rectangle localPrimaryBounds, bool forceGeometry = false,
            int totalStageW = 0, int totalStageH = 0)
        {
            if (disposed || info == null) return;
            lastPrimaryBounds = localPrimaryBounds;
            if (totalStageW > 0) stageTotalW = totalStageW;
            if (totalStageH > 0) stageTotalH = totalStageH;

            if (info.IsMinimized && !isPopup)
            {
                if (WindowState != WindowState.Minimized)
                {
                    applyingRemoteState = true;
                    try { WindowState = WindowState.Minimized; }
                    finally { applyingRemoteState = false; }
                }
                return;
            }

            if (WindowState == WindowState.Minimized && !info.IsMinimized)
            {
                applyingRemoteState = true;
                try { WindowState = WindowState.Normal; }
                finally { applyingRemoteState = false; }
            }

            if (leftButtonDownInProxy && (info.X != dragStartStageX || info.Y != dragStartStageY))
            {
                if (Math.Abs(info.X - dragStartStageX) + Math.Abs(info.Y - dragStartStageY) >= 4)
                    observedMoveWhileDown = true;
            }

            bool posChanged = (stageX != info.X || stageY != info.Y);
            bool sizeChanged = (stageW != info.W || stageH != info.H);
            int newBoost = (info.DpiBoostPct >= 125 && info.DpiBoostPct <= 250) ? info.DpiBoostPct : 0;
            bool boostChanged = (dpiBoostPct != newBoost);
            bool geomChanged = forceGeometry || posChanged || sizeChanged || boostChanged;

            // 本地正在边缘拖拽缩放时，不让滞后的远端布局把窗口尺寸抖回旧值
            if (activeResizeEdge != 0)
            {
                stageX = info.X;
                stageY = info.Y;
                stageW = info.W;
                stageH = info.H;
                dpiBoostPct = newBoost;
                return;
            }

            bool hadBitmap = bitmap != null;
            stageX = info.X;
            stageY = info.Y;
            stageW = info.W;
            stageH = info.H;
            dpiBoostPct = newBoost;

            if (!isPopup)
            {
                string titleText = string.IsNullOrEmpty(info.Title)
                    ? ("[" + peerName + "] 协同窗口")
                    : ("[" + peerName + "] " + info.Title);
                if (Title != titleText) Title = titleText;
                Topmost = info.IsTopmost;
            }
            else
            {
                Topmost = true;
            }

            if (geomChanged && stageW > 0 && stageH > 0)
            {
                double sx, sy;
                GetDpiScale(out sx, out sy);
                double scaleX = (stageTotalW > 0 && localPrimaryBounds.Width > 0)
                    ? ((double)localPrimaryBounds.Width / stageTotalW) : 1.0;
                double scaleY = (stageTotalH > 0 && localPrimaryBounds.Height > 0)
                    ? ((double)localPrimaryBounds.Height / stageTotalH) : 1.0;
                double boost = dpiBoostPct >= 125 ? (dpiBoostPct / 100.0) : 1.0;

                if (boost > 1.0)
                {
                    RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                    double dispW = Math.Min(localPrimaryBounds.Width * 0.92, stageW * scaleX * boost);
                    double dispH = Math.Min(localPrimaryBounds.Height * 0.90, stageH * scaleY * boost);
                    double cx = localPrimaryBounds.Left + (stageX + stageW * 0.5) * scaleX;
                    double cy = localPrimaryBounds.Top + (stageY + stageH * 0.5) * scaleY;
                    double pxLeft = Math.Max(localPrimaryBounds.Left, Math.Min(localPrimaryBounds.Right - dispW, cx - dispW * 0.5));
                    double pxTop = Math.Max(localPrimaryBounds.Top, Math.Min(localPrimaryBounds.Bottom - dispH, cy - dispH * 0.5));
                    Left = pxLeft / sx;
                    Top = pxTop / sy;
                    Width = dispW / sx;
                    Height = dispH / sy;
                }
                else
                {
                    RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
                    Left = (localPrimaryBounds.Left + stageX * scaleX) / sx;
                    Top = (localPrimaryBounds.Top + stageY * scaleY) / sy;
                    Width = (stageW * scaleX) / sx;
                    Height = (stageH * scaleY) / sy;
                }

                // 仅平移或尺寸变化且已有清晰旧帧：
                // 绝不拿尚未追上来的旧视频帧按新坐标/新尺寸裁切（那会直接裁到宿主壁纸形成残影，P3-03(c)！），
                // 保持当前窗口画面平滑跟随/拉伸，等新帧追上或超时兜底后再刷新。
                if (!forceGeometry && !boostChanged && (posChanged || sizeChanged) && hadBitmap)
                {
                    SchedulePostMoveRefresh(sizeChanged ? 120 : 160);
                }
                else
                {
                    lastRenderedFrameVersion = -1; // 首次出现或 DPI 补偿变化，强制重绘
                }
            }
        }

        public void SetIconPng(byte[] png)
        {
            int w, h;
            if (disposed || isPopup || !CollabProxyManager.IsSafeIconPng(png, out w, out h)) return;
            try
            {
                using (MemoryStream ms = new MemoryStream(png))
                {
                    BitmapImage bmp = new BitmapImage();
                    bmp.BeginInit();
                    // R3-05-1 / P2-28: 仅在原图大于 64px 时按长边降采样（只缩不放），杜绝 1x512 被反向放大为 64x32768！
                    if (w > 64 || h > 64)
                    {
                        if (w >= h) bmp.DecodePixelWidth = 64;
                        else bmp.DecodePixelHeight = 64;
                    }
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                    Icon = bmp;
                }
            }
            catch (Exception) { }
        }

        void SchedulePostMoveRefresh(int delayMs)
        {
            long until = DateTime.UtcNow.Ticks + TimeSpan.FromMilliseconds(delayMs).Ticks;
            if (until > suppressBlitUntilTicks) suppressBlitUntilTicks = until;
            postMoveRefreshTimer.Stop();
            postMoveRefreshTimer.Interval = TimeSpan.FromMilliseconds(delayMs + 15);
            postMoveRefreshTimer.Start();
        }

        public bool BlitFromStore(CollabFrameStore store)
        {
            if (disposed || store == null || stageW <= 0 || stageH <= 0) return false;
            boundStore = store;
            if (WindowState == WindowState.Minimized) return false;
            if (bitmap != null && (activeResizeEdge != 0 || DateTime.UtcNow.Ticks < suppressBlitUntilTicks))
                return false;
            long v = store.Version;
            if (v <= 0 || v == lastRenderedFrameVersion) return false;
            if (store.CopyCropToBitmap(stageX, stageY, stageW, stageH, ref bitmap))
            {
                if (!ReferenceEquals(image.Source, bitmap))
                    image.Source = bitmap;
                lastRenderedFrameVersion = v;
                return true;
            }
            return false;
        }

        void UpdateHoverBar(double localY)
        {
            if (hoverBar == null) return;
            // P3-03(b): 顶部 0..ResizeBorderDip 留给窗口上边缘缩放热区，不被悬停条抢占；
            // 鼠标略微下移进入 (ResizeBorderDip, ResizeBorderDip+10] 时才展开悬停条。
            bool show = localY > ResizeBorderDip && localY <= ResizeBorderDip + 10;
            if (!show && hoverBar.IsMouseOver && localY > ResizeBorderDip) show = true;
            hoverBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        void GetDpiScale(out double sx, out double sy)
        {
            sx = 1.0; sy = 1.0;
            try
            {
                DpiScale d = VisualTreeHelper.GetDpi(this);
                if (d.DpiScaleX > 0) sx = d.DpiScaleX;
                if (d.DpiScaleY > 0) sy = d.DpiScaleY;
            }
            catch (Exception) { }
        }

        void ToStageCoords(System.Windows.Point dipPos, out int sx, out int sy)
        {
            // 对 DPI 补偿放大后的子窗/对话框，按显示图像比例精确反算回真实舞台坐标，保证点击按钮像素精准命中
            if (dpiBoostPct >= 125 && image.ActualWidth > 1.0 && image.ActualHeight > 1.0 && stageW > 0 && stageH > 0)
            {
                double rx = Math.Max(0.0, Math.Min(1.0, dipPos.X / image.ActualWidth));
                double ry = Math.Max(0.0, Math.Min(1.0, dipPos.Y / image.ActualHeight));
                sx = stageX + (int)Math.Round(rx * stageW);
                sy = stageY + (int)Math.Round(ry * stageH);
                return;
            }

            double scaleX = (stageTotalW > 0 && lastPrimaryBounds.Width > 0)
                ? ((double)lastPrimaryBounds.Width / stageTotalW) : 1.0;
            double scaleY = (stageTotalH > 0 && lastPrimaryBounds.Height > 0)
                ? ((double)lastPrimaryBounds.Height / stageTotalH) : 1.0;

            // 鼠标已捕获（拖动窗口期间）直接按真实系统光标相对主屏坐标映射，彻底消除窗口位移滞后导致的坐标抖动
            POINT cur;
            if (IsMouseCaptured && lastPrimaryBounds.Width > 0 && lastPrimaryBounds.Height > 0 && GetCursorPos(out cur))
            {
                sx = (int)Math.Round((cur.X - lastPrimaryBounds.Left) / scaleX);
                sy = (int)Math.Round((cur.Y - lastPrimaryBounds.Top) / scaleY);
                return;
            }
            double dx, dy;
            GetDpiScale(out dx, out dy);
            sx = stageX + (int)Math.Round(dipPos.X * dx / scaleX);
            sy = stageY + (int)Math.Round(dipPos.Y * dy / scaleY);
        }

        int HitTestResizeEdge(System.Windows.Point p)
        {
            if (isPopup || WindowState != WindowState.Normal) return 0;
            if (hoverBar != null && hoverBar.IsMouseOver) return 0;
            double w = ActualWidth;
            double h = ActualHeight;
            if (w < 40 || h < 40) return 0;
            int edge = 0;
            if (p.X <= ResizeBorderDip) edge |= ResizeLeft;
            else if (p.X >= w - ResizeBorderDip) edge |= ResizeRight;
            if (p.Y <= ResizeBorderDip) edge |= ResizeTop;
            else if (p.Y >= h - ResizeBorderDip) edge |= ResizeBottom;
            return edge;
        }

        static Cursor CursorForResizeEdge(int edge)
        {
            if (edge == 0) return null;
            bool l = (edge & ResizeLeft) != 0;
            bool r = (edge & ResizeRight) != 0;
            bool t = (edge & ResizeTop) != 0;
            bool b = (edge & ResizeBottom) != 0;
            if ((l && t) || (r && b)) return Cursors.SizeNWSE;
            if ((r && t) || (l && b)) return Cursors.SizeNESW;
            if (l || r) return Cursors.SizeWE;
            if (t || b) return Cursors.SizeNS;
            return null;
        }

        void UpdateEdgeResizeDrag()
        {
            POINT cur;
            if (!GetCursorPos(out cur)) return;
            double scaleX = (stageTotalW > 0 && lastPrimaryBounds.Width > 0)
                ? ((double)lastPrimaryBounds.Width / stageTotalW) : 1.0;
            double scaleY = (stageTotalH > 0 && lastPrimaryBounds.Height > 0)
                ? ((double)lastPrimaryBounds.Height / stageTotalH) : 1.0;
            int dx = (int)Math.Round((cur.X - resizeStartCur.X) / scaleX);
            int dy = (int)Math.Round((cur.Y - resizeStartCur.Y) / scaleY);

            int maxW = stageTotalW > 0 ? stageTotalW : (lastPrimaryBounds.Width > 0 ? lastPrimaryBounds.Width : 1920);
            int maxH = stageTotalH > 0 ? stageTotalH : (lastPrimaryBounds.Height > 0 ? lastPrimaryBounds.Height : 1080);
            int minW = Math.Min(320, maxW);
            int minH = Math.Min(200, maxH);

            int nx = resizeStartX;
            int ny = resizeStartY;
            int nw = resizeStartW;
            int nh = resizeStartH;

            if ((activeResizeEdge & ResizeLeft) != 0)
            {
                int right = resizeStartX + resizeStartW;
                nx = Math.Max(0, Math.Min(right - minW, resizeStartX + dx));
                nw = right - nx;
            }
            else if ((activeResizeEdge & ResizeRight) != 0)
            {
                nw = Math.Max(minW, Math.Min(maxW - resizeStartX, resizeStartW + dx));
            }

            if ((activeResizeEdge & ResizeTop) != 0)
            {
                int bottom = resizeStartY + resizeStartH;
                ny = Math.Max(0, Math.Min(bottom - minH, resizeStartY + dy));
                nh = bottom - ny;
            }
            else if ((activeResizeEdge & ResizeBottom) != 0)
            {
                nh = Math.Max(minH, Math.Min(maxH - resizeStartY, resizeStartH + dy));
            }

            resizeCurX = nx; resizeCurY = ny; resizeCurW = nw; resizeCurH = nh;

            double sx, sy;
            GetDpiScale(out sx, out sy);
            Left = (lastPrimaryBounds.Left + nx * scaleX) / sx;
            Top = (lastPrimaryBounds.Top + ny * scaleY) / sy;
            Width = (nw * scaleX) / sx;
            Height = (nh * scaleY) / sy;

            long now = DateTime.UtcNow.Ticks;
            if (onAction != null && (now - lastResizeSendTicks) >= TimeSpan.FromMilliseconds(25).Ticks)
            {
                lastResizeSendTicks = now;
                onAction(remoteHwnd, CollabProtocol.ProxyActionMove, nx, ny, nw, nh);
            }
        }

        void FinishEdgeResize(bool commit)
        {
            int edge = activeResizeEdge;
            activeResizeEdge = 0;
            Cursor = null;
            if (IsMouseCaptured) { try { ReleaseMouseCapture(); } catch (Exception) { } }
            if (edge != 0 && commit && onAction != null && resizeCurW > 0 && resizeCurH > 0)
            {
                stageX = resizeCurX; stageY = resizeCurY; stageW = resizeCurW; stageH = resizeCurH;
                onAction(remoteHwnd, CollabProtocol.ProxyActionMove, resizeCurX, resizeCurY, resizeCurW, resizeCurH);
                SchedulePostMoveRefresh(140);
            }
        }

        void GetCurrentStageMouse(out int sx, out int sy)
        {
            System.Windows.Point p = Mouse.GetPosition(image);
            ToStageCoords(p, out sx, out sy);
        }

        void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (disposed) return;
            if (activeResizeEdge != 0)
            {
                UpdateEdgeResizeDrag();
                return;
            }

            System.Windows.Point p = e.GetPosition(this);
            UpdateHoverBar(p.Y);
            if (hoverBar != null && hoverBar.IsMouseOver)
            {
                if (Cursor != null) Cursor = null;
                return;
            }

            if (!leftButtonDownInProxy && heldRemoteButtons.Count == 0)
            {
                int hitEdge = HitTestResizeEdge(p);
                Cursor want = CursorForResizeEdge(hitEdge);
                if (Cursor != want) Cursor = want;
            }

            int sx, sy;
            ToStageCoords(e.GetPosition(image), out sx, out sy);
            if (onMouse != null) onMouse(remoteHwnd, sx, sy, CollabProtocol.MouseMove, 0);

            // 无缝拖回检测：左键按住拖着代理窗撞向对端所在边缘 → 归还给原主机物理屏！
            if (!isPopup && leftButtonDownInProxy && observedMoveWhileDown && !returnTriggeredThisDrag)
            {
                POINT cur;
                if (GetCursorPos(out cur) && getPhysicalBounds != null && getPeerEdge != null)
                {
                    float norm;
                    if (KvmEdgeRouter.HitEdge(cur.X, cur.Y, getPhysicalBounds(), getPeerEdge(), out norm))
                    {
                        returnTriggeredThisDrag = true;
                        TriggerReturn(true);
                    }
                }
            }
        }

        void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (disposed) return;
            if (hoverBar != null && hoverBar.IsMouseOver) return;

            byte btn = MapMouseButton(e.ChangedButton);
            if (btn == 0) return;

            if (btn == 1 && !isPopup)
            {
                int hitEdge = HitTestResizeEdge(e.GetPosition(this));
                if (hitEdge != 0)
                {
                    POINT cur;
                    if (GetCursorPos(out cur))
                    {
                        activeResizeEdge = hitEdge;
                        resizeStartCur = cur;
                        resizeStartX = resizeCurX = stageX;
                        resizeStartY = resizeCurY = stageY;
                        resizeStartW = resizeCurW = stageW;
                        resizeStartH = resizeCurH = stageH;
                        lastResizeSendTicks = 0;
                        Cursor = CursorForResizeEdge(hitEdge);
                        Focus();
                        try { CaptureMouse(); } catch (Exception) { }
                        e.Handled = true;
                        return;
                    }
                }

                leftButtonDownInProxy = true;
                observedMoveWhileDown = false;
                returnTriggeredThisDrag = false;
                dragStartStageX = stageX;
                dragStartStageY = stageY;
                Focus();
            }

            int sx, sy;
            ToStageCoords(e.GetPosition(image), out sx, out sy);
            heldRemoteButtons.Add(btn);
            if (!isPopup) { try { CaptureMouse(); } catch (Exception) { } }
            if (onMouse != null) onMouse(remoteHwnd, sx, sy, CollabProtocol.MouseDown, btn);
        }

        void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (disposed) return;
            byte btn = MapMouseButton(e.ChangedButton);
            if (btn == 0) return;
            if (btn == 1 && activeResizeEdge != 0)
            {
                FinishEdgeResize(true);
                e.Handled = true;
                return;
            }
            bool wasDragging = (btn == 1 && observedMoveWhileDown);
            if (btn == 1)
            {
                leftButtonDownInProxy = false;
                observedMoveWhileDown = false;
                returnTriggeredThisDrag = false;
            }
            heldRemoteButtons.Remove(btn);
            int sx, sy;
            ToStageCoords(e.GetPosition(image), out sx, out sy);
            if (heldRemoteButtons.Count == 0 && IsMouseCaptured)
            {
                try { ReleaseMouseCapture(); } catch (Exception) { }
            }
            if (onMouse != null) onMouse(remoteHwnd, sx, sy, CollabProtocol.MouseUp, btn);
            if (wasDragging) SchedulePostMoveRefresh(140);
        }

        void OnMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (disposed) return;
            int sx, sy;
            ToStageCoords(e.GetPosition(image), out sx, out sy);
            if (onMouse != null) onMouse(remoteHwnd, sx, sy, CollabProtocol.MouseWheel, e.Delta);
        }

        public void ForceTriggerReturn(bool mouseDown)
        {
            if (disposed || isPopup || returnTriggeredThisDrag) return;
            returnTriggeredThisDrag = true;
            TriggerReturn(mouseDown);
        }

        void TriggerReturn(bool mouseDown)
        {
            if (onReturn == null) return;
            leftButtonDownInProxy = false;
            observedMoveWhileDown = false;
            heldRemoteButtons.Clear();
            if (IsMouseCaptured) { try { ReleaseMouseCapture(); } catch (Exception) { } }
            CollabEdge edge = getPeerEdge != null ? getPeerEdge() : CollabEdge.Left;
            Rectangle phys = getPhysicalBounds != null ? getPhysicalBounds() : new Rectangle(0, 0, 1920, 1080);
            float norm = 0.5f;
            int grabX = Math.Max(40, stageW / 2);
            int grabY = 20;
            POINT cur;
            if (GetCursorPos(out cur))
            {
                if (edge == CollabEdge.Left || edge == CollabEdge.Right)
                    norm = Math.Max(0f, Math.Min(1f, (float)(cur.Y - phys.Top) / Math.Max(1, phys.Height - 1)));
                else
                    norm = Math.Max(0f, Math.Min(1f, (float)(cur.X - phys.Left) / Math.Max(1, phys.Width - 1)));
                // P2-25: 使用 ToStageCoords 换算为舞台像素后再减 stageX/stageY，避免跨分辨率主屏抓点错位
                int absSx, absSy;
                ToStageCoords(Mouse.GetPosition(image), out absSx, out absSy);
                grabX = Math.Max(0, Math.Min(Math.Max(0, stageW - 1), absSx - stageX));
                grabY = Math.Max(0, Math.Min(Math.Max(0, stageH - 1), absSy - stageY));
            }
            onReturn(remoteHwnd, edge, norm, grabX, grabY, mouseDown);
        }

        static byte MapMouseButton(MouseButton b)
        {
            switch (b)
            {
                case MouseButton.Left: return 1;
                case MouseButton.Right: return 2;
                case MouseButton.Middle: return 3;
                case MouseButton.XButton1: return 4;
                case MouseButton.XButton2: return 5;
                default: return 0;
            }
        }

        void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            if (disposed || isPopup || string.IsNullOrEmpty(e.Text)) return;
            // 回车/退格/Tab/Esc 由 PreviewKeyDown 以标准 VK 发送，避免重复。
            if (e.Text.Length == 1 && e.Text[0] < 0x20) return;
            if (onText != null) onText(remoteHwnd, e.Text);
            e.Handled = true;
        }

        void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            HandleKeyEvent(e, true);
        }

        void OnPreviewKeyUp(object sender, KeyEventArgs e)
        {
            HandleKeyEvent(e, false);
        }

        void HandleKeyEvent(KeyEventArgs e, bool down)
        {
            if (disposed || isPopup) return;
            // 本地中文输入法组词期间，让 WPF/IMM32 在本机屏幕弹出选词框并完成组词。
            if (imeComposing || e.Key == Key.ImeProcessed) return;

            Key key = (e.Key == Key.System) ? e.SystemKey : e.Key;
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
            bool win = (Keyboard.Modifiers & ModifierKeys.Windows) != 0;

            // 仅快捷键（Ctrl/Alt/Win）与控制/导航/修饰键走 VK 转发；
            // 普通可打印字符交给 PreviewTextInput 以 Unicode 转发，防止中英文重字。
            if (ShouldForwardAsVirtualKey(key, ctrl, alt, win))
            {
                int vk = KeyInterop.VirtualKeyFromKey(key);
                if (vk > 0 && vk <= 0xFFFF && onKey != null)
                {
                    bool ext = IsExtendedKey(key);
                    if (down) heldRemoteKeys[(ushort)vk] = ext;
                    else heldRemoteKeys.Remove((ushort)vk);
                    onKey(remoteHwnd, (ushort)vk, 0, down, ext);
                    e.Handled = true;
                }
            }
        }

        public static bool ShouldForwardAsVirtualKey(Key key, bool ctrl, bool alt, bool win)
        {
            if (ctrl || alt || win) return true;
            switch (key)
            {
                case Key.Return:
                case Key.Back:
                case Key.Tab:
                case Key.Escape:
                case Key.Delete:
                case Key.Insert:
                case Key.Home:
                case Key.End:
                case Key.PageUp:
                case Key.PageDown:
                case Key.Left:
                case Key.Right:
                case Key.Up:
                case Key.Down:
                case Key.LeftCtrl:
                case Key.RightCtrl:
                case Key.LeftAlt:
                case Key.RightAlt:
                case Key.LeftShift:
                case Key.RightShift:
                case Key.LWin:
                case Key.RWin:
                case Key.Apps:
                case Key.Capital:
                case Key.PrintScreen:
                case Key.Pause:
                    return true;
            }
            if (key >= Key.F1 && key <= Key.F24) return true;
            return false;
        }

        static bool IsExtendedKey(Key k)
        {
            switch (k)
            {
                case Key.Insert:
                case Key.Delete:
                case Key.Home:
                case Key.End:
                case Key.PageUp:
                case Key.PageDown:
                case Key.Left:
                case Key.Right:
                case Key.Up:
                case Key.Down:
                case Key.RightCtrl:
                case Key.RightAlt:
                case Key.LWin:
                case Key.RWin:
                case Key.Apps:
                case Key.Divide:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>单机自检用：直接校验本地 IME 文本提交与位图裁切像素。</summary>
        internal void DebugSimulateImeCommit(string text)
        {
            if (!string.IsNullOrEmpty(text) && onText != null)
                onText(remoteHwnd, text);
        }

        internal bool DebugReadBitmapPixel(int x, int y, out byte b, out byte g, out byte r)
        {
            b = g = r = 0;
            if (bitmap == null || x < 0 || y < 0 || x >= bitmap.PixelWidth || y >= bitmap.PixelHeight)
                return false;
            byte[] px = new byte[4];
            bitmap.CopyPixels(new System.Windows.Int32Rect(x, y, 1, 1), px, 4, 0);
            b = px[0]; g = px[1]; r = px[2];
            return true;
        }
    }

    /// <summary>
    /// 悬浮代理窗管理器（运行在 WPF UI Dispatcher 上）：
    /// 同步对端 StageLayout 列表，按需创建/移动/缩放/置顶/销毁悬浮代理窗与弹窗浮层，
    /// 并合并 60Hz 视频帧刷新。
    /// </summary>
    internal sealed class CollabProxyManager : IDisposable
    {
        readonly Dispatcher dispatcher;
        readonly CollabFrameStore frameStore;
        readonly string peerName;
        readonly Action<ulong, int, int, byte, int> onMouse;
        readonly Action<ulong, ushort, ushort, bool, bool> onKey;
        readonly Action<ulong, string> onText;
        readonly Action<ulong, bool> onActivate;
        readonly Action<ulong, byte, int, int, int, int> onAction;
        readonly Action<ulong, CollabEdge, float, int, int, bool> onReturn;
        readonly Func<Rectangle> getPhysicalBounds;
        readonly Func<CollabEdge> getPeerEdge;

        readonly Dictionary<ulong, CollabProxyWindow> windows = new Dictionary<ulong, CollabProxyWindow>();
        readonly Dictionary<ulong, byte[]> pendingIcons = new Dictionary<ulong, byte[]>();
        readonly object rectLock = new object();
        readonly Dictionary<ulong, Rectangle> latestStageRects = new Dictionary<ulong, Rectangle>();
        int latestStageW;
        int latestStageH;
        int framePending;
        volatile bool disposed;

        public int ProxyCount { get { return windows.Count; } }

        public CollabProxyManager(
            Dispatcher uiDispatcher,
            CollabFrameStore store,
            string peerDisplayName,
            Action<ulong, int, int, byte, int> mouseCb,
            Action<ulong, ushort, ushort, bool, bool> keyCb,
            Action<ulong, string> textCb,
            Action<ulong, bool> activateCb,
            Action<ulong, byte, int, int, int, int> actionCb,
            Action<ulong, CollabEdge, float, int, int, bool> returnCb,
            Func<Rectangle> physBoundsProvider,
            Func<CollabEdge> peerEdgeProvider)
        {
            dispatcher = uiDispatcher;
            frameStore = store;
            peerName = peerDisplayName;
            onMouse = mouseCb;
            onKey = keyCb;
            onText = textCb;
            onActivate = activateCb;
            onAction = actionCb;
            onReturn = returnCb;
            getPhysicalBounds = physBoundsProvider;
            getPeerEdge = peerEdgeProvider;

            if (frameStore != null) frameStore.FrameUpdated += OnFrameUpdated;
        }

        void OnFrameUpdated()
        {
            if (disposed) return;
            if (Interlocked.Exchange(ref framePending, 1) != 0) return;
            try
            {
                dispatcher.BeginInvoke(DispatcherPriority.Render, (Action)delegate
                {
                    Interlocked.Exchange(ref framePending, 0);
                    if (disposed) return;
                    foreach (KeyValuePair<ulong, CollabProxyWindow> kv in windows)
                        kv.Value.BlitFromStore(frameStore);
                });
            }
            catch (Exception)
            {
                Interlocked.Exchange(ref framePending, 0);
            }
        }

        public void ApplyLayout(StageLayoutMsg layout)
        {
            if (disposed || layout == null) return;
            lock (rectLock)
            {
                latestStageW = layout.StageW;
                latestStageH = layout.StageH;
                latestStageRects.Clear();
                for (int i = 0; i < layout.Windows.Count; i++)
                {
                    StageWindowInfo w = layout.Windows[i];
                    if (!w.IsMinimized && w.W > 0 && w.H > 0)
                        latestStageRects[w.Hwnd] = new Rectangle(w.X, w.Y, w.W, w.H);
                }
            }
            try
            {
                dispatcher.BeginInvoke((Action)delegate { ApplyLayoutUi(layout); });
            }
            catch (Exception) { }
        }

        /// <summary>线程安全查询对端某迁入窗口在舞台中的最新矩形（用于跨屏拖窗交接精准对准标题栏）。</summary>
        public bool TryGetProxyStageRect(ulong remoteHwnd, out Rectangle stageRect, out int totalW, out int totalH)
        {
            lock (rectLock)
            {
                totalW = latestStageW;
                totalH = latestStageH;
                return latestStageRects.TryGetValue(remoteHwnd, out stageRect);
            }
        }

        /// <summary>若当前有正在被鼠标拖动的代理窗（且光标快速划出回原机边缘），自动触发拖回原机。</summary>
        public void TryReturnDraggedProxyAsync()
        {
            if (disposed) return;
            try
            {
                dispatcher.BeginInvoke((Action)delegate
                {
                    if (disposed) return;
                    foreach (KeyValuePair<ulong, CollabProxyWindow> kv in windows)
                    {
                        if (kv.Value.IsActivelyDragging)
                        {
                            kv.Value.ForceTriggerReturn(true);
                            break;
                        }
                    }
                });
            }
            catch (Exception) { }
        }

        internal void ApplyLayoutUi(StageLayoutMsg layout)
        {
            if (disposed || layout == null) return;
            Rectangle primary = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            HashSet<ulong> seen = new HashSet<ulong>();

            for (int i = 0; i < layout.Windows.Count; i++)
            {
                StageWindowInfo info = layout.Windows[i];
                seen.Add(info.Hwnd);

                CollabProxyWindow pw;
                if (!windows.TryGetValue(info.Hwnd, out pw))
                {
                    pw = new CollabProxyWindow(
                        info.Hwnd,
                        info.IsPopup,
                        peerName,
                        onMouse,
                        onKey,
                        onText,
                        onActivate,
                        onAction,
                        onReturn,
                        getPhysicalBounds,
                        getPeerEdge);
                    windows[info.Hwnd] = pw;
                    pw.ApplyLayout(info, primary, false, layout.StageW, layout.StageH);
                    byte[] iconPng;
                    if (pendingIcons.TryGetValue(info.Hwnd, out iconPng))
                        pw.SetIconPng(iconPng);
                    pw.Show();
                    lock (winMapLock) { nativeToRemote[pw.NativeHandle] = info.Hwnd; }
                    // CA-20: Show() 后窗口 HWND 已建立，强制按真实显示器 DPI 重算一次尺寸与坐标
                    pw.ApplyLayout(info, primary, true, layout.StageW, layout.StageH);
                    pw.BlitFromStore(frameStore);
                }
                else
                {
                    pw.ApplyLayout(info, primary, false, layout.StageW, layout.StageH);
                    pw.BlitFromStore(frameStore);
                }
            }

            List<ulong> gone = new List<ulong>();
            foreach (ulong k in windows.Keys)
            {
                if (!seen.Contains(k)) gone.Add(k);
            }
            for (int i = 0; i < gone.Count; i++)
            {
                CollabProxyWindow pw = windows[gone[i]];
                windows.Remove(gone[i]);
                pendingIcons.Remove(gone[i]);
                lock (winMapLock) { nativeToRemote.Remove(pw.NativeHandle); }
                try { pw.Close(); } catch (Exception) { }
            }
        }

        readonly object winMapLock = new object();
        readonly Dictionary<IntPtr, ulong> nativeToRemote = new Dictionary<IntPtr, ulong>();

        /// <summary>P2-28 / R3-05-1: 预校验 PNG 签名、IHDR 尺寸与长宽比（<=8:1），拦截大像素与窄高长宽比解码炸弹。</summary>
        internal static bool IsSafeIconPng(byte[] png)
        {
            int w, h;
            return IsSafeIconPng(png, out w, out h);
        }

        internal static bool IsSafeIconPng(byte[] png, out int width, out int height)
        {
            width = 0; height = 0;
            if (png == null || png.Length < 24 || png.Length > 256 * 1024) return false;
            if (png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47 ||
                png[4] != 0x0D || png[5] != 0x0A || png[6] != 0x1A || png[7] != 0x0A)
                return false;
            if (png[12] != (byte)'I' || png[13] != (byte)'H' || png[14] != (byte)'D' || png[15] != (byte)'R')
                return false;
            uint w = ((uint)png[16] << 24) | ((uint)png[17] << 16) | ((uint)png[18] << 8) | png[19];
            uint h = ((uint)png[20] << 24) | ((uint)png[21] << 16) | ((uint)png[22] << 8) | png[23];
            if (w == 0 || h == 0 || w > 512 || h > 512) return false;
            if ((long)w * h > 262144) return false;
            uint maxSide = w >= h ? w : h;
            uint minSide = w >= h ? h : w;
            if (maxSide > minSide * 8) return false;
            width = (int)w;
            height = (int)h;
            return true;
        }

        public void ApplyIcon(ulong hwnd, byte[] png)
        {
            // P2-28: 限制单图标字节上限（<=256KB）、像素尺寸上限（<=512x512）与缓存上限，防止图标炸弹撑爆内存
            if (disposed || !IsSafeIconPng(png)) return;
            try
            {
                dispatcher.BeginInvoke((Action)delegate
                {
                    if (disposed) return;
                    if (!windows.ContainsKey(hwnd) && pendingIcons.Count >= 64) return;
                    pendingIcons[hwnd] = png;
                    CollabProxyWindow pw;
                    if (windows.TryGetValue(hwnd, out pw))
                        pw.SetIconPng(png);
                });
            }
            catch (Exception) { }
        }

        /// <summary>如果前台窗口正好是某个代理窗，返回它的远端 HWND（P2-23: 线程安全只读映射表，供热键线程查询）。</summary>
        public ulong FindProxyByNativeHandle(IntPtr localHwnd)
        {
            if (localHwnd == IntPtr.Zero) return 0;
            lock (winMapLock)
            {
                ulong r;
                return nativeToRemote.TryGetValue(localHwnd, out r) ? r : 0;
            }
        }

        internal CollabProxyWindow DebugGetProxy(ulong remoteHwnd)
        {
            CollabProxyWindow pw;
            return windows.TryGetValue(remoteHwnd, out pw) ? pw : null;
        }

        public void CloseAll()
        {
            if (disposed) return;
            disposed = true;
            if (frameStore != null) frameStore.FrameUpdated -= OnFrameUpdated;
            Action close = delegate
            {
                foreach (KeyValuePair<ulong, CollabProxyWindow> kv in windows)
                {
                    try { kv.Value.Close(); } catch (Exception) { }
                }
                windows.Clear();
                pendingIcons.Clear();
            };
            try
            {
                if (dispatcher.CheckAccess()) close();
                else dispatcher.Invoke(close);
            }
            catch (Exception) { }
        }

        public void Dispose()
        {
            CloseAll();
        }
    }
}
