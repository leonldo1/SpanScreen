using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using NewLanVncViewer;

namespace NewLanVnc.Collab
{
    /// <summary>
    /// 跨屏拖拽检测状态机（既支持标准 Win32 标题栏，也通过位置跟随启发式兼容飞书/WorkBuddy/Chrome 等 Electron 自绘标题栏）。
    /// 纯逻辑方法可独立单机自检。
    /// </summary>
    internal sealed class WindowDragTracker
    {
        ulong candidateHwnd;
        Rectangle startWinRect;
        Point startCursor;
        Rectangle lastWinRect;
        Point lastCursor;
        int matchedMoveSamples;
        bool dragging;
        int grabOffsetX;
        int grabOffsetY;

        public bool IsDragging { get { return dragging && candidateHwnd != 0; } }
        public ulong DraggedHwnd { get { return candidateHwnd; } }
        public int GrabOffsetX { get { return grabOffsetX; } }
        public int GrabOffsetY { get { return grabOffsetY; } }

        public void Reset()
        {
            candidateHwnd = 0;
            matchedMoveSamples = 0;
            dragging = false;
            grabOffsetX = 0;
            grabOffsetY = 0;
        }

        /// <summary>
        /// 每次物理鼠标移动或左键变化时喂入当前窗口快照：
        /// 若左键按住且窗口左上角与光标几乎等量位移、同时宽高不变 → 确认正在拖窗。
        /// </summary>
        public void UpdateSample(bool leftDown, int cursorX, int cursorY, ulong topHwnd, Rectangle winRect)
        {
            if (!leftDown || topHwnd == 0 || winRect.Width <= 0 || winRect.Height <= 0)
            {
                Reset();
                return;
            }

            if (candidateHwnd != topHwnd)
            {
                candidateHwnd = topHwnd;
                startWinRect = winRect;
                lastWinRect = winRect;
                startCursor = new Point(cursorX, cursorY);
                lastCursor = startCursor;
                matchedMoveSamples = 0;
                dragging = false;
                grabOffsetX = Math.Max(0, Math.Min(winRect.Width - 1, cursorX - winRect.Left));
                grabOffsetY = Math.Max(0, Math.Min(winRect.Height - 1, cursorY - winRect.Top));
                return;
            }

            int dcx = cursorX - lastCursor.X;
            int dcy = cursorY - lastCursor.Y;
            int dwx = winRect.Left - lastWinRect.Left;
            int dwy = winRect.Top - lastWinRect.Top;

            // 窗口尺寸变化（拉边框缩放，或最大化窗口刚拉脱还原）：重置基准；
            // 持续缩放时每帧都会重置故绝不误判为拖窗，而最大化窗口仅首帧还原一次，后续恒定尺寸拖动可正常识别。
            if (winRect.Width != lastWinRect.Width || winRect.Height != lastWinRect.Height)
            {
                startWinRect = winRect;
                lastWinRect = winRect;
                startCursor = new Point(cursorX, cursorY);
                lastCursor = startCursor;
                matchedMoveSamples = 0;
                dragging = false;
                grabOffsetX = Math.Max(0, Math.Min(winRect.Width - 1, cursorX - winRect.Left));
                grabOffsetY = Math.Max(0, Math.Min(winRect.Height - 1, cursorY - winRect.Top));
                return;
            }

            bool sameSize = (winRect.Width == startWinRect.Width && winRect.Height == startWinRect.Height);

            int totalWinDx = winRect.Left - startWinRect.Left;
            int totalWinDy = winRect.Top - startWinRect.Top;
            int totalCurDx = cursorX - startCursor.X;
            int totalCurDy = cursorY - startCursor.Y;

            // 允许轻微延迟误差（±18px），防止 Electron 异步 SetWindowPos 漏检。
            bool movedWithCursor = sameSize &&
                (Math.Abs(dwx) + Math.Abs(dwy) >= 2) &&
                Math.Abs(dwx - dcx) <= 18 &&
                Math.Abs(dwy - dcy) <= 18;

            bool totalMatches = sameSize &&
                (Math.Abs(totalWinDx) + Math.Abs(totalWinDy) >= 8) &&
                Math.Abs(totalWinDx - totalCurDx) <= 24 &&
                Math.Abs(totalWinDy - totalCurDy) <= 24;

            if (movedWithCursor || totalMatches)
            {
                matchedMoveSamples++;
                if (matchedMoveSamples >= 2 || totalMatches)
                {
                    dragging = true;
                    grabOffsetX = Math.Max(0, Math.Min(winRect.Width - 1, cursorX - winRect.Left));
                    grabOffsetY = Math.Max(0, Math.Min(winRect.Height - 1, cursorY - winRect.Top));
                }
            }

            lastWinRect = winRect;
            lastCursor = new Point(cursorX, cursorY);
        }
    }

    /// <summary>
    /// 本机“后台隐形渲染舞台”（基于现有 VDD 虚拟显示驱动）：
    /// - 启用 VDD 并匹配对端物理分辨率与 DPI；
    /// - 负责把本机窗口迁入舞台、从舞台拉回物理屏、断开时全量复原；
    /// - 枚举并追踪舞台上所有可见应用窗口与弹窗（右键菜单/@弹窗/对话框）的像素精确坐标与 Z 序；
    /// - 提供窗口图标提取与强前台激活（AttachThreadInput）供远程代理窗输入使用。
    /// </summary>
    internal sealed class CollabStage : IDisposable
    {
        const int GWL_STYLE = -16;
        const int GWL_EXSTYLE = -20;
        const uint WS_VISIBLE = 0x10000000;
        const uint WS_DISABLED = 0x08000000;
        const uint WS_POPUP = 0x80000000;
        const uint WS_CHILD = 0x40000000;
        const uint WS_EX_TOOLWINDOW = 0x00000080;
        const uint WS_EX_TOPMOST = 0x00000008;
        const uint WS_EX_TRANSPARENT = 0x00000020;
        const uint WS_EX_NOACTIVATE = 0x08000000;
        const uint WS_EX_APPWINDOW = 0x00040000;

        const uint SWP_NOSIZE = 0x0001;
        const uint SWP_NOMOVE = 0x0002;
        const uint SWP_NOZORDER = 0x0004;
        const uint SWP_NOACTIVATE = 0x0010;
        const uint SWP_SHOWWINDOW = 0x0040;
        const uint SWP_ASYNCWINDOWPOS = 0x4000;

        const int SW_RESTORE = 9;
        const int SW_MINIMIZE = 6;
        const int SW_MAXIMIZE = 3;
        const int SW_SHOWNOACTIVATE = 4;

        const uint WM_CLOSE = 0x0010;
        const uint WM_CANCELMODE = 0x001F;
        const uint WM_GETICON = 0x007F;
        const int ICON_BIG = 1;
        const int ICON_SMALL = 0;
        const int ICON_SMALL2 = 2;
        const int GCLP_HICON = -14;
        const int GCLP_HICONSM = -34;

        const uint GW_OWNER = 4;
        const uint GA_ROOT = 2;

        const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        const int DWMWA_CLOAKED = 14;

        delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; }

        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern bool IsWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        static extern bool IsIconic(IntPtr hwnd);

        [DllImport("user32.dll")]
        static extern bool IsZoomed(IntPtr hwnd);

        [DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowTextW(IntPtr hwnd, StringBuilder sb, int max);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassNameW(IntPtr hwnd, StringBuilder sb, int max);

        [DllImport("user32.dll")]
        static extern int GetWindowLongW(IntPtr hwnd, int nIndex);

        [DllImport("user32.dll")]
        static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        static extern bool BringWindowToTop(IntPtr hwnd);

        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        static extern bool ShowWindowAsync(IntPtr hwnd, int cmd);

        [DllImport("user32.dll")]
        static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam,
            uint flags, uint timeoutMs, out IntPtr result);

        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        [DllImport("user32.dll")]
        static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        static extern IntPtr WindowFromPoint(POINT pt);

        [DllImport("user32.dll")]
        static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

        [DllImport("user32.dll")]
        static extern bool ClientToScreen(IntPtr hwnd, ref POINT pt);

        [DllImport("user32.dll")]
        static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        static extern uint GetDpiForSystem();

        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
        static extern IntPtr GetClassLongPtr64(IntPtr hwnd, int index);

        [DllImport("user32.dll", EntryPoint = "GetClassLongW")]
        static extern uint GetClassLong32(IntPtr hwnd, int index);

        [DllImport("dwmapi.dll")]
        static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);

        [DllImport("dwmapi.dll")]
        static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);

        readonly object lk = new object();
        readonly Dictionary<ulong, Rectangle> originalRects = new Dictionary<ulong, Rectangle>();
        readonly HashSet<ulong> migratedSet = new HashSet<ulong>();
        readonly HashSet<ulong> migratedPids = new HashSet<ulong>();
        readonly HashSet<ulong> sentIcons = new HashSet<ulong>();
        readonly uint selfPid = (uint)Process.GetCurrentProcess().Id;

        NativeProcess watchdog;
        bool vddOwned;
        VddLease vddLease;
        public bool Active { get; private set; }
        public Rectangle StageBounds { get; private set; }
        public Rectangle PhysicalBounds { get; private set; }
        public Rectangle[] PhysicalMonitors { get; private set; }
        public int StageDpiPct { get; private set; }
        public string StatusHint { get; private set; }

        public CollabStage()
        {
            PhysicalMonitors = ComputePhysicalMonitors(null);
            PhysicalBounds = ComputePhysicalBounds(null);
            StatusHint = "";
        }

        /// <summary>
        /// 尝试启用后台 VDD 舞台（匹配对端物理分辨率与 DPI）。
        /// 若设备未装驱动、被其他模式租约占用（VS-03）或启用失败，返回 false 但不抛异常。
        /// </summary>
        public bool Start(int peerW, int peerH, int peerDpi, bool allowInstallPrompt, out string error,
            string leaseOwner = "多屏协同")
        {
            error = "";
            StatusHint = "";
            try
            {
                // VS-03: 跨进程虚拟屏排他租约，防止扩展屏/协同/应用共享互拆 VDD
                string leaseErr;
                vddLease = VddLease.TryAcquire(leaseOwner, out leaseErr);
                if (vddLease == null)
                {
                    error = string.IsNullOrEmpty(leaseErr) ? "虚拟显示器正被其他会话占用" : leaseErr;
                    PhysicalMonitors = ComputePhysicalMonitors(null);
                    PhysicalBounds = ComputePhysicalBounds(null);
                    return false;
                }

                if (!VddController.IsDevicePresent())
                {
                    if (!allowInstallPrompt)
                    {
                        error = "本机尚未安装虚拟显示驱动（VDD），当前仅启用双向键鼠与剪贴板协同";
                        CleanupVddOnly();
                        PhysicalMonitors = ComputePhysicalMonitors(null);
                        PhysicalBounds = ComputePhysicalBounds(null);
                        return false;
                    }
                    bool reboot;
                    string instErr;
                    if (!VddElevation.Install(out instErr, out reboot))
                    {
                        error = "VDD 驱动安装未完成（" + instErr + "），已降级为键鼠协同";
                        CleanupVddOnly();
                        PhysicalMonitors = ComputePhysicalMonitors(null);
                        PhysicalBounds = ComputePhysicalBounds(null);
                        return false;
                    }
                }
                else
                {
                    // 若虚拟显示设备曾被手动禁用，尝试自动重新启用唤醒
                    string wakeErr;
                    if (!VddController.EnsureDeviceEnabledForUse(allowInstallPrompt, out wakeErr))
                    {
                        error = string.IsNullOrEmpty(wakeErr) ? "虚拟显示设备未启用" : wakeErr;
                        CleanupVddOnly();
                        PhysicalMonitors = ComputePhysicalMonitors(null);
                        PhysicalBounds = ComputePhysicalBounds(null);
                        return false;
                    }
                }

                // DN-06 原则：先挂看门狗再激活虚拟显示器，避免初始化阶段崩溃残留幽灵副屏。
                try
                {
                    string self = Process.GetCurrentProcess().MainModule.FileName;
                    watchdog = NativeProcess.Start(self, "--vdd-watchdog " + selfPid);
                }
                catch (Exception) { }

                int targetW = peerW >= 640 && peerW <= 7680 ? peerW : 1920;
                int targetH = peerH >= 480 && peerH <= 4320 ? peerH : 1080;
                int targetDpi = peerDpi >= 100 && peerDpi <= 300 ? peerDpi : 100;

                bool prepared = false;
                int actualStageDpi = 100;
                if (VddController.EnsureDisplay(targetW, targetH, 8))
                {
                    vddOwned = true;
                    int pct;
                    if (VddController.PrepareNativeDpi(targetW, targetH, targetDpi, out pct))
                    {
                        prepared = true;
                        actualStageDpi = pct >= 100 ? pct : targetDpi;
                    }
                    else
                    {
                        int logW = targetDpi >= 125 ? Math.Max(640, targetW * 100 / targetDpi) : targetW;
                        int logH = targetDpi >= 125 ? Math.Max(480, targetH * 100 / targetDpi) : targetH;
                        DisplayConfigApi.SetVddDpiPercent(100);
                        Thread.Sleep(200);
                        if (VddController.EnsureDisplay(logW, logH, 6) &&
                            VddController.PlaceRightOfPrimary(logW, logH))
                        {
                            prepared = true;
                            actualStageDpi = 100;
                            StatusHint = "后台舞台已使用逻辑分辨率";
                        }
                    }
                }

                if (!prepared)
                {
                    error = "无法挂载后台虚拟舞台，已降级为键鼠协同";
                    CleanupVddOnly();
                    PhysicalMonitors = ComputePhysicalMonitors(null);
                    PhysicalBounds = ComputePhysicalBounds(null);
                    return false;
                }

                Rectangle? vb = VddController.GetVddBounds();
                if (vb == null || vb.Value.Width < 320 || vb.Value.Height < 200)
                {
                    error = "读取虚拟舞台区域失败";
                    CleanupVddOnly();
                    PhysicalMonitors = ComputePhysicalMonitors(null);
                    PhysicalBounds = ComputePhysicalBounds(null);
                    return false;
                }

                StageBounds = vb.Value;
                StageDpiPct = actualStageDpi;
                PhysicalMonitors = ComputePhysicalMonitors(StageBounds);
                PhysicalBounds = ComputePhysicalBounds(StageBounds);

                Active = true;
                Log.Info(string.Format("collab stage active stage={0} phys={1}", StageBounds, PhysicalBounds));
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                CleanupVddOnly();
                PhysicalMonitors = ComputePhysicalMonitors(null);
                PhysicalBounds = ComputePhysicalBounds(null);
                return false;
            }
        }

        /// <summary>单机自检用：无须真实 VDD，直接配置虚拟几何进行迁移/布局逻辑验证。</summary>
        internal void ConfigureSyntheticForTest(Rectangle phys, Rectangle stage)
        {
            PhysicalBounds = phys;
            PhysicalMonitors = new Rectangle[] { phys };
            StageBounds = stage;
            Active = true;
            vddOwned = false;
        }

        public static Rectangle[] ComputePhysicalMonitors(Rectangle? excludeVdd)
        {
            List<Rectangle> list = new List<Rectangle>();
            try
            {
                foreach (Screen s in Screen.AllScreens)
                {
                    if (excludeVdd.HasValue && RectMostlyEquals(s.Bounds, excludeVdd.Value))
                        continue;
                    list.Add(s.Bounds);
                }
            }
            catch (Exception) { }
            if (list.Count == 0)
            {
                try { list.Add(Screen.PrimaryScreen.Bounds); }
                catch (Exception) { list.Add(new Rectangle(0, 0, 1920, 1080)); }
            }
            return list.ToArray();
        }

        public static Rectangle ComputePhysicalBounds(Rectangle? excludeVdd)
        {
            Rectangle union = Rectangle.Empty;
            try
            {
                foreach (Screen s in Screen.AllScreens)
                {
                    if (excludeVdd.HasValue && RectMostlyEquals(s.Bounds, excludeVdd.Value))
                        continue;
                    union = union.IsEmpty ? s.Bounds : Rectangle.Union(union, s.Bounds);
                }
            }
            catch (Exception) { }
            if (union.IsEmpty)
            {
                try { union = Screen.PrimaryScreen.Bounds; }
                catch (Exception) { union = new Rectangle(0, 0, 1920, 1080); }
            }
            return union;
        }

        static bool RectMostlyEquals(Rectangle a, Rectangle b)
        {
            return Math.Abs(a.Left - b.Left) <= 4 && Math.Abs(a.Top - b.Top) <= 4 &&
                   Math.Abs(a.Width - b.Width) <= 8 && Math.Abs(a.Height - b.Height) <= 8;
        }

        /// <summary>查找可用于跨屏拖拽/推送的顶层窗口（排除桌面、任务栏和 SpanScreen 自身）。</summary>
        public IntPtr GetDraggableWindowAt(int screenX, int screenY, out Rectangle rect)
        {
            rect = Rectangle.Empty;
            POINT pt; pt.X = screenX; pt.Y = screenY;
            IntPtr h = WindowFromPoint(pt);
            if (h == IntPtr.Zero) return IntPtr.Zero;
            IntPtr root = GetAncestor(h, GA_ROOT);
            if (root == IntPtr.Zero) root = h;
            if (!IsMigratableAppWindow(root)) return IntPtr.Zero;
            rect = GetVisualBounds(root);
            return root;
        }

        public IntPtr GetForegroundMigratableWindow()
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return IntPtr.Zero;
            IntPtr root = GetAncestor(fg, GA_ROOT);
            if (root != IntPtr.Zero) fg = root;
            return IsMigratableAppWindow(fg) ? fg : IntPtr.Zero;
        }

        public bool IsMigratableAppWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd)) return false;
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            if (pid == selfPid) return false;
            if (IsCloaked(hwnd)) return false;

            int style = GetWindowLongW(hwnd, GWL_STYLE);
            int ex = GetWindowLongW(hwnd, GWL_EXSTYLE);
            if (((uint)style & WS_CHILD) != 0) return false;
            if (((uint)style & WS_DISABLED) != 0) return false;
            if (((uint)ex & WS_EX_TRANSPARENT) != 0) return false;
            if (((uint)ex & WS_EX_TOOLWINDOW) != 0 && ((uint)ex & WS_EX_APPWINDOW) == 0) return false;

            string cls = GetClassName(hwnd);
            if (IsShellClass(cls)) return false;

            Rectangle r = GetVisualBounds(hwnd);
            if (r.Width < 80 || r.Height < 50) return false;
            return true;
        }

        /// <summary>
        /// 把指定窗口迁入后台 VDD 舞台（使其从本机物理屏消失，但在舞台上继续 60fps 硬件渲染）。
        /// </summary>
        public bool MoveWindowToStage(IntPtr hwnd, int targetStageX, int targetStageY, out Rectangle placedRelative)
        {
            placedRelative = Rectangle.Empty;
            if (!Active || hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;

            Rectangle orig = GetVisualBounds(hwnd);
            if (orig.Width <= 0 || orig.Height <= 0) return false;

            // 取消正在进行的本机拖拽循环（若有）。
            try { PostMessageW(hwnd, WM_CANCELMODE, IntPtr.Zero, IntPtr.Zero); } catch (Exception) { }

            if (IsZoomed(hwnd) || IsIconic(hwnd))
            {
                ShowWindowAsync(hwnd, SW_RESTORE);
                Thread.Sleep(40);
                orig = GetVisualBounds(hwnd);
            }

            int w = Math.Min(Math.Max(200, orig.Width), StageBounds.Width);
            int h = Math.Min(Math.Max(140, orig.Height), StageBounds.Height);
            int sx = Math.Max(0, Math.Min(StageBounds.Width - w, targetStageX));
            int sy = Math.Max(0, Math.Min(StageBounds.Height - h, targetStageY));

            ulong key = (ulong)hwnd.ToInt64();
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            lock (lk)
            {
                if (!originalRects.ContainsKey(key)) originalRects[key] = orig;
                migratedSet.Add(key);
                if (pid != 0) migratedPids.Add(pid);
                sentIcons.Remove(key);
            }

            // 补偿 Win10 DWM 隐形阴影边框（GetWindowRect 与 DWMWA_EXTENDED_FRAME_BOUNDS 的差值）
            RECT wr;
            int padL = 0, padT = 0, padW = 0, padH = 0;
            if (GetWindowRect(hwnd, out wr))
            {
                Rectangle vis = GetVisualBounds(hwnd);
                padL = vis.Left - wr.Left;
                padT = vis.Top - wr.Top;
                padW = (wr.Right - wr.Left) - vis.Width;
                padH = (wr.Bottom - wr.Top) - vis.Height;
            }

            SetWindowPos(hwnd, IntPtr.Zero,
                StageBounds.Left + sx - padL,
                StageBounds.Top + sy - padT,
                w + padW, h + padH,
                SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_ASYNCWINDOWPOS);

            placedRelative = new Rectangle(sx, sy, w, h);
            return true;
        }

        /// <summary>P2-26: 判断指定窗口是否属于当前受管舞台迁移集合（或其同进程位于舞台上的弹出子窗）。</summary>
        public bool IsManagedStageWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
            ulong key = (ulong)hwnd.ToInt64();
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            lock (lk)
            {
                if (migratedSet.Contains(key)) return true;
                if (pid != 0 && migratedPids.Contains(pid))
                {
                    if (Active && StageBounds.Width > 0)
                    {
                        // N05-3: 与 CaptureStageLayout 发布条件完全对齐（与舞台交集 >= 12x12），
                        // 避免同进程弹出子窗中心略偏出舞台时被键盘白名单误丢弃（“能点不能打字”）。
                        Rectangle r = GetVisualBounds(hwnd);
                        Rectangle inter = Rectangle.Intersect(r, StageBounds);
                        if (inter.Width >= 12 && inter.Height >= 12) return true;
                    }
                }
            }
            return false;
        }

        /// <summary>把指定窗口从后台舞台拉回本机物理主屏（CA-20: 清理孤儿 migratedPids 并补偿 DWM 隐形阴影边框）。</summary>
        public bool ReturnWindowFromStage(IntPtr hwnd, int? targetPhysX, int? targetPhysY, bool requireManaged = true)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
            if (requireManaged && !IsManagedStageWindow(hwnd)) return false;
            ulong key = (ulong)hwnd.ToInt64();
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            Rectangle orig;
            bool hadOrig;
            lock (lk)
            {
                hadOrig = originalRects.TryGetValue(key, out orig);
                originalRects.Remove(key);
                migratedSet.Remove(key);
                sentIcons.Remove(key);
                if (pid != 0)
                {
                    bool anySamePid = false;
                    foreach (ulong other in migratedSet)
                    {
                        uint opid;
                        GetWindowThreadProcessId(new IntPtr(unchecked((long)other)), out opid);
                        if (opid == pid) { anySamePid = true; break; }
                    }
                    if (!anySamePid) migratedPids.Remove(pid);
                }
            }

            Rectangle cur = GetVisualBounds(hwnd);
            int w = cur.Width > 80 ? cur.Width : (hadOrig ? orig.Width : 900);
            int h = cur.Height > 60 ? cur.Height : (hadOrig ? orig.Height : 620);

            Rectangle work = Screen.PrimaryScreen.WorkingArea;
            if (w > work.Width) w = work.Width;
            if (h > work.Height) h = work.Height;

            int x = targetPhysX.HasValue
                ? targetPhysX.Value
                : (hadOrig && PhysicalBounds.IntersectsWith(orig) ? orig.Left : work.Left + (work.Width - w) / 2);
            int y = targetPhysY.HasValue
                ? targetPhysY.Value
                : (hadOrig && PhysicalBounds.IntersectsWith(orig) ? orig.Top : work.Top + (work.Height - h) / 2);

            if (x < work.Left) x = work.Left;
            if (x + w > work.Right) x = Math.Max(work.Left, work.Right - w);
            if (y < work.Top) y = work.Top;
            if (y + h > work.Bottom) y = Math.Max(work.Top, work.Bottom - h);

            // CA-20: 与 MoveWindowToStage 对称补偿 DWM 隐形阴影边框，避免每次往返缩水 14x7px
            RECT wr;
            int padL = 0, padT = 0, padW = 0, padH = 0;
            if (GetWindowRect(hwnd, out wr) && cur.Width > 0 && cur.Height > 0)
            {
                padL = cur.Left - wr.Left;
                padT = cur.Top - wr.Top;
                padW = (wr.Right - wr.Left) - cur.Width;
                padH = (wr.Bottom - wr.Top) - cur.Height;
            }

            if (IsIconic(hwnd)) ShowWindowAsync(hwnd, SW_RESTORE);
            SetWindowPos(hwnd, IntPtr.Zero, x - padL, y - padT, w + padW, h + padH, SWP_SHOWWINDOW | SWP_ASYNCWINDOWPOS);
            ForceForeground(hwnd);
            return true;
        }

        /// <summary>将所有舞台上的迁移窗口一键归还到本机物理屏。</summary>
        public int RestoreAllWindows()
        {
            List<IntPtr> toReturn = new List<IntPtr>();
            lock (lk)
            {
                foreach (ulong key in migratedSet)
                    toReturn.Add(new IntPtr(unchecked((long)key)));
            }
            if (Active && StageBounds.Width > 0)
            {
                EnumWindows(delegate(IntPtr hwnd, IntPtr lp)
                {
                    if (!IsMigratableAppWindow(hwnd)) return true;
                    Rectangle r = GetVisualBounds(hwnd);
                    if (IntersectsCenter(r, StageBounds) && !toReturn.Contains(hwnd))
                        toReturn.Add(hwnd);
                    return true;
                }, IntPtr.Zero);
            }

            int restored = 0;
            for (int i = 0; i < toReturn.Count; i++)
            {
                if (ReturnWindowFromStage(toReturn[i], null, null, false)) restored++;
            }
            lock (lk)
            {
                migratedSet.Clear();
                migratedPids.Clear();
                originalRects.Clear();
                sentIcons.Clear();
            }
            return restored;
        }

        /// <summary>同步来自对端代理窗的置顶/激活请求（P2-26: 仅限已迁入舞台的受管窗口）。</summary>
        public void ActivateStageWindow(ulong hwndVal, bool activate)
        {
            IntPtr hwnd = new IntPtr(unchecked((long)hwndVal));
            if (hwnd == IntPtr.Zero || !IsManagedStageWindow(hwnd)) return;
            if (activate)
            {
                if (IsIconic(hwnd)) ShowWindowAsync(hwnd, SW_RESTORE);
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                ForceForeground(hwnd);
            }
        }

        /// <summary>应用来自对端代理窗的最小化/最大化/还原/关闭/移动动作（P2-26: 严格限制已迁入受管窗口）。</summary>
        public void ApplyProxyAction(ulong hwndVal, byte action, int stageX, int stageY, int w, int h)
        {
            IntPtr hwnd = new IntPtr(unchecked((long)hwndVal));
            if (hwnd == IntPtr.Zero || !IsManagedStageWindow(hwnd)) return;
            if (!Active && action != CollabProtocol.ProxyActionRestore) return;
            switch (action)
            {
                case CollabProtocol.ProxyActionRestore:
                    ShowWindowAsync(hwnd, SW_RESTORE);
                    break;
                case CollabProtocol.ProxyActionMinimize:
                    ShowWindowAsync(hwnd, SW_MINIMIZE);
                    break;
                case CollabProtocol.ProxyActionMaximize:
                    ShowWindowAsync(hwnd, SW_MAXIMIZE);
                    break;
                case CollabProtocol.ProxyActionClose:
                    PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    break;
                case CollabProtocol.ProxyActionMove:
                    if (Active && w > 40 && h > 40 && StageBounds.Width > 80 && StageBounds.Height > 60)
                    {
                        if (IsZoomed(hwnd)) ShowWindowAsync(hwnd, SW_RESTORE);
                        // CA-02: 严禁越界移动把舞台窗口推回宿主物理主屏
                        int cw = Math.Max(160, Math.Min(w, StageBounds.Width));
                        int ch = Math.Max(120, Math.Min(h, StageBounds.Height));
                        int cx = Math.Max(0, Math.Min(StageBounds.Width - cw, stageX));
                        int cy = Math.Max(0, Math.Min(StageBounds.Height - ch, stageY));
                        // 补偿 Win10/11 DWM 隐形阴影边框，使缩放后的视觉矩形与代理窗尺寸像素对齐
                        RECT wr;
                        int padL = 0, padT = 0, padW = 0, padH = 0;
                        if (GetWindowRect(hwnd, out wr))
                        {
                            Rectangle vis = GetVisualBounds(hwnd);
                            if (vis.Width > 0 && vis.Height > 0)
                            {
                                padL = vis.Left - wr.Left;
                                padT = vis.Top - wr.Top;
                                padW = (wr.Right - wr.Left) - vis.Width;
                                padH = (wr.Bottom - wr.Top) - vis.Height;
                            }
                        }
                        SetWindowPos(hwnd, IntPtr.Zero,
                            StageBounds.Left + cx - padL, StageBounds.Top + cy - padT,
                            cw + padW, ch + padH, SWP_NOACTIVATE | SWP_NOZORDER | SWP_ASYNCWINDOWPOS);
                    }
                    break;
            }
        }

        /// <summary>
        /// 计算子窗/系统对话框在跨 DPI 舞台上的补偿缩放倍率（纯逻辑，供单机自检）：
        /// 例如主机主屏 100% DPI 而后台舞台 200% DPI 时，Electron 打开的 Win32 通用文件框（#32770）
        /// 常按 100% 系统 DPI 渲染（标题栏高 ~31px 而非 ~62px），在 200% 笔记本上会缩小为一半。
        /// 实测标题栏高度或 GetDpiForWindow 低于舞台 DPI 时自动返回补偿倍率（如 200），否则返回 0。
        /// </summary>
        internal static int ComputePopupDpiBoostPct(bool isPopup, string className,
            int stageDpiPct, int hostSysDpiPct, int winDpiPct, int captionHeightPx)
        {
            if (!isPopup || stageDpiPct < 125) return 0;
            if (hostSysDpiPct < 100) hostSysDpiPct = 100;
            int boost = 0;
            if (winDpiPct >= 90 && winDpiPct < stageDpiPct - 15)
            {
                boost = (int)Math.Round(stageDpiPct * 100.0 / winDpiPct);
            }
            else if (string.Equals(className, "#32770", StringComparison.Ordinal) &&
                stageDpiPct >= hostSysDpiPct + 25)
            {
                int maxUnscaledCaption = (int)Math.Round(36.0 * hostSysDpiPct / 100.0);
                if (captionHeightPx >= 18 && captionHeightPx <= maxUnscaledCaption)
                    boost = (int)Math.Round(stageDpiPct * 100.0 / hostSysDpiPct);
            }
            if (boost < 125) return 0;
            if (boost > 250) boost = 250;
            return boost;
        }

        static int ReadHostSystemDpiPct()
        {
            try { int pct = (int)Math.Round(GetDpiForSystem() * 100.0 / 96.0); return pct >= 100 ? pct : 100; }
            catch (Exception) { return 100; }
        }

        static int ReadWindowDpiPct(IntPtr hwnd)
        {
            try
            {
                uint d = GetDpiForWindow(hwnd);
                return d >= 72 ? (int)Math.Round(d * 100.0 / 96.0) : 0;
            }
            catch (Exception) { return 0; }
        }

        static int MeasureCaptionHeight(IntPtr hwnd, Rectangle visualBounds)
        {
            try
            {
                POINT pt; pt.X = 0; pt.Y = 0;
                if (ClientToScreen(hwnd, ref pt))
                    return pt.Y - visualBounds.Top;
            }
            catch (Exception) { }
            return 0;
        }

        /// <summary>
        /// 舞台窗口白名单判定（纯逻辑，供单机自检）：
        /// 仅允许已显式迁入舞台的窗口（isTracked）或其同进程附属菜单/弹窗（isTrackedPid）；
        /// 严禁收录任何 WS_EX_TRANSPARENT 鼠标穿透覆盖层（如企业屏幕水印 TFollowDesktopClass）、
        /// Shell 类窗口或未迁入进程的第三方浮层，彻底杜绝把主机整屏壁纸误投成对端全屏置顶代理窗！
        /// </summary>
        internal static bool ShouldIncludeStageWindow(bool isTracked, bool isTrackedPid,
            uint style, uint exStyle, string className)
        {
            if (IsShellClass(className)) return false;
            if ((exStyle & WS_EX_TRANSPARENT) != 0) return false;
            if (!isTracked && !isTrackedPid) return false;
            if (!isTracked && (style & WS_DISABLED) != 0) return false;
            return true;
        }

        /// <summary>
        /// 枚举舞台上所有可见顶层窗口（按 Z 序从顶到底），包含应用主窗和同进程的右键菜单/@浮层/弹窗。
        /// </summary>
        public StageLayoutMsg CaptureStageLayout(out List<ulong> needIconHwnds)
        {
            List<ulong> iconQueue = new List<ulong>();
            needIconHwnds = iconQueue;
            StageLayoutMsg msg = new StageLayoutMsg();
            msg.StageW = StageBounds.Width;
            msg.StageH = StageBounds.Height;
            if (!Active || StageBounds.Width <= 0 || StageBounds.Height <= 0) return msg;

            // 未主动迁入任何应用窗口时直接返回空布局，确保对端 100% 保留原生桌面不被任何后台浮层遮挡。
            bool anyMigrated;
            lock (lk) anyMigrated = migratedSet.Count > 0;
            if (!anyMigrated) return msg;

            IntPtr fg = GetForegroundWindow();
            List<ulong> aliveMigrated = new List<ulong>();
            ushort z = 0;

            EnumWindows(delegate(IntPtr hwnd, IntPtr lp)
            {
                if (!IsWindowVisible(hwnd) || IsCloaked(hwnd)) return true;
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == selfPid) return true;

                string cls = GetClassName(hwnd);
                if (IsShellClass(cls)) return true;

                ulong key = (ulong)hwnd.ToInt64();
                bool isTracked;
                bool isTrackedPid;
                lock (lk)
                {
                    isTracked = migratedSet.Contains(key);
                    isTrackedPid = migratedPids.Contains(pid);
                }

                if (!isTracked && !isTrackedPid) return true;

                int style = GetWindowLongW(hwnd, GWL_STYLE);
                int ex = GetWindowLongW(hwnd, GWL_EXSTYLE);
                if (!ShouldIncludeStageWindow(isTracked, isTrackedPid, unchecked((uint)style), unchecked((uint)ex), cls))
                    return true;

                bool iconic = IsIconic(hwnd);
                Rectangle vis = GetVisualBounds(hwnd);

                if (iconic)
                {
                    if (!isTracked) return true;
                    aliveMigrated.Add(key);
                    StageWindowInfo minInfo = new StageWindowInfo();
                    minInfo.Hwnd = key;
                    minInfo.X = 0; minInfo.Y = 0; minInfo.W = 0; minInfo.H = 0;
                    minInfo.Flags = CollabProtocol.WinFlagMinimized;
                    minInfo.ZOrder = z++;
                    minInfo.Title = GetTitle(hwnd);
                    msg.Windows.Add(minInfo);
                    return true;
                }

                if (vis.Width < 16 || vis.Height < 16) return true;
                Rectangle inter = Rectangle.Intersect(vis, StageBounds);
                if (inter.Width < 12 || inter.Height < 12) return true;

                IntPtr owner = GetWindow(hwnd, GW_OWNER);
                bool isPopup = cls == "#32768"
                    || (owner != IntPtr.Zero)
                    || ((ex & (int)WS_EX_TOOLWINDOW) != 0 && (ex & (int)WS_EX_APPWINDOW) == 0)
                    || ((ex & (int)WS_EX_NOACTIVATE) != 0)
                    || (((uint)style & WS_POPUP) != 0 && !isTracked);

                if (isTracked) aliveMigrated.Add(key);

                StageWindowInfo info = new StageWindowInfo();
                info.Hwnd = key;
                info.X = inter.Left - StageBounds.Left;
                info.Y = inter.Top - StageBounds.Top;
                info.W = inter.Width;
                info.H = inter.Height;
                info.OwnerHwnd = owner == IntPtr.Zero ? 0UL : (ulong)owner.ToInt64();
                info.ZOrder = z++;
                info.Title = GetTitle(hwnd);

                uint flags = 0;
                if (isPopup) flags |= CollabProtocol.WinFlagPopup;
                if ((ex & (int)WS_EX_TOPMOST) != 0) flags |= CollabProtocol.WinFlagTopmost;
                if (IsZoomed(hwnd)) flags |= CollabProtocol.WinFlagMaximized;
                if (hwnd == fg) flags |= CollabProtocol.WinFlagActive;
                if (isPopup && StageDpiPct >= 125)
                {
                    int winDpi = ReadWindowDpiPct(hwnd);
                    int capH = string.Equals(cls, "#32770", StringComparison.Ordinal) ? MeasureCaptionHeight(hwnd, vis) : 0;
                    int boost = ComputePopupDpiBoostPct(true, cls, StageDpiPct, ReadHostSystemDpiPct(), winDpi, capH);
                    if (boost >= 125 && boost <= 250)
                        flags |= ((uint)boost << CollabProtocol.WinFlagDpiBoostShift) & CollabProtocol.WinFlagDpiBoostMask;
                }
                info.Flags = flags;
                msg.Windows.Add(info);

                if (!isPopup)
                {
                    lock (lk)
                    {
                        if (!sentIcons.Contains(key))
                        {
                            sentIcons.Add(key);
                            iconQueue.Add(key);
                        }
                    }
                }
                return true;
            }, IntPtr.Zero);

            // 自动清理已关闭的迁移窗口记录
            lock (lk)
            {
                List<ulong> dead = new List<ulong>();
                foreach (ulong k in migratedSet)
                {
                    IntPtr h = new IntPtr(unchecked((long)k));
                    if (!IsWindow(h)) dead.Add(k);
                }
                for (int i = 0; i < dead.Count; i++)
                {
                    migratedSet.Remove(dead[i]);
                    originalRects.Remove(dead[i]);
                    sentIcons.Remove(dead[i]);
                }
            }

            return msg;
        }

        public static byte[] ExtractWindowIconPng(ulong hwndVal)
        {
            IntPtr hwnd = new IntPtr(unchecked((long)hwndVal));
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return null;
            try
            {
                IntPtr hIcon = IntPtr.Zero;
                IntPtr res;
                if (SendMessageTimeoutW(hwnd, WM_GETICON, new IntPtr(ICON_BIG), IntPtr.Zero, 2, 120, out res) != IntPtr.Zero)
                    hIcon = res;
                if (hIcon == IntPtr.Zero &&
                    SendMessageTimeoutW(hwnd, WM_GETICON, new IntPtr(ICON_SMALL2), IntPtr.Zero, 2, 120, out res) != IntPtr.Zero)
                    hIcon = res;
                if (hIcon == IntPtr.Zero &&
                    SendMessageTimeoutW(hwnd, WM_GETICON, new IntPtr(ICON_SMALL), IntPtr.Zero, 2, 120, out res) != IntPtr.Zero)
                    hIcon = res;
                if (hIcon == IntPtr.Zero) hIcon = GetClassIcon(hwnd, GCLP_HICON);
                if (hIcon == IntPtr.Zero) hIcon = GetClassIcon(hwnd, GCLP_HICONSM);
                if (hIcon == IntPtr.Zero) return null;

                using (Icon ic = Icon.FromHandle(hIcon))
                using (Bitmap bmp = ic.ToBitmap())
                using (MemoryStream ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    return ms.ToArray();
                }
            }
            catch (Exception) { return null; }
        }

        static IntPtr GetClassIcon(IntPtr hwnd, int index)
        {
            if (IntPtr.Size == 8) return GetClassLongPtr64(hwnd, index);
            return new IntPtr(unchecked((int)GetClassLong32(hwnd, index)));
        }

        public static void ForceForeground(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
            try
            {
                IntPtr curFg = GetForegroundWindow();
                if (curFg == hwnd) return;
                uint curTid = GetCurrentThreadId();
                uint fgPid;
                uint fgTid = curFg != IntPtr.Zero ? GetWindowThreadProcessId(curFg, out fgPid) : 0;
                bool attached = false;
                if (fgTid != 0 && fgTid != curTid)
                    attached = AttachThreadInput(curTid, fgTid, true);
                try
                {
                    BringWindowToTop(hwnd);
                    SetForegroundWindow(hwnd);
                }
                finally
                {
                    if (attached) AttachThreadInput(curTid, fgTid, false);
                }
            }
            catch (Exception) { }
        }

        public static Rectangle GetVisualBounds(IntPtr hwnd)
        {
            RECT r;
            if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out r, Marshal.SizeOf(typeof(RECT))) == 0)
            {
                if (r.Right > r.Left && r.Bottom > r.Top)
                    return new Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            }
            if (GetWindowRect(hwnd, out r))
                return new Rectangle(r.Left, r.Top, Math.Max(0, r.Right - r.Left), Math.Max(0, r.Bottom - r.Top));
            return Rectangle.Empty;
        }

        static bool IsCloaked(IntPtr hwnd)
        {
            int cloaked = 0;
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0)
                return cloaked != 0;
            return false;
        }

        static bool IntersectsCenter(Rectangle win, Rectangle area)
        {
            int cx = win.Left + win.Width / 2;
            int cy = win.Top + win.Height / 2;
            return area.Contains(cx, cy);
        }

        static string GetTitle(IntPtr hwnd)
        {
            StringBuilder sb = new StringBuilder(256);
            GetWindowTextW(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        static string GetClassName(IntPtr hwnd)
        {
            StringBuilder sb = new StringBuilder(128);
            GetClassNameW(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        static bool IsShellClass(string cls)
        {
            if (string.IsNullOrEmpty(cls)) return false;
            return cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd"
                || cls == "Shell_SecondaryTrayWnd" || cls == "NotifyIconOverflowWindow"
                || cls == "Windows.UI.Core.CoreWindow" || cls == "EdgeUiInputTopWndClass";
        }

        void CleanupVddOnly()
        {
            bool disabled = true;
            if (vddOwned)
            {
                vddOwned = false;
                try { disabled = VddController.DisableDisplay(); } catch (Exception) { disabled = false; }
            }
            if (disabled)
            {
                try { if (watchdog != null) watchdog.Kill(); } catch (Exception) { }
            }
            if (watchdog != null) { try { watchdog.Dispose(); } catch (Exception) { } watchdog = null; }
            if (vddLease != null) { try { vddLease.Dispose(); } catch (Exception) { } vddLease = null; }
        }

        public void Stop()
        {
            try { RestoreAllWindows(); } catch (Exception) { }
            Active = false;
            CleanupVddOnly();
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
