using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;

namespace NewLanVnc.Collab
{
    /// <summary>
    /// 纯逻辑的跨屏边缘路由状态机（与 Win32 钩子解耦，便于单机自动化自检）。
    /// 负责：
    /// 1) 物理鼠标撞向对端边缘 → 进入 RemoteActive（将键鼠转发给对端）
    /// 2) 物理鼠标禁止进入本机隐藏 VDD 舞台（防止鼠标“走丢”）
    /// 3) 对端鼠标控制本机时，撞回对端边缘 → 发送 Leave 归还对端
    /// 4) 防止边缘往返抖动（冷却窗口 + 3px 内缩落点）
    /// </summary>
    internal sealed class KvmEdgeRouter
    {
        public Rectangle PhysicalBounds;
        public Rectangle[] PhysicalMonitors;
        public Rectangle? HiddenVddBounds;
        public CollabEdge PeerEdge;
        public volatile bool CursorInVddByRemoteInject;

        public bool RemoteActive { get; private set; }
        public bool PeerControllingUs { get; private set; }
        public Point ParkPoint { get; private set; }
        public Point LastPhysicalPos { get; private set; }
        public int PeerCursorX { get; private set; }
        public int PeerCursorY { get; private set; }

        long enterCooldownUntilTicks;
        const int EntryInsetPx = 3;
        const int CooldownMs = 140;

        public KvmEdgeRouter(Rectangle physicalBounds, CollabEdge peerEdge)
        {
            PhysicalBounds = physicalBounds;
            PhysicalMonitors = new Rectangle[] { physicalBounds };
            PeerEdge = peerEdge;
            ParkPoint = new Point(
                physicalBounds.Left + physicalBounds.Width / 2,
                physicalBounds.Top + physicalBounds.Height / 2);
            LastPhysicalPos = ParkPoint;
            PeerCursorX = ParkPoint.X;
            PeerCursorY = ParkPoint.Y;
        }

        public void UpdateGeometry(Rectangle physicalBounds, Rectangle? hiddenVddBounds, CollabEdge peerEdge,
            Rectangle[] physicalMonitors = null)
        {
            PhysicalBounds = physicalBounds;
            PhysicalMonitors = (physicalMonitors != null && physicalMonitors.Length > 0)
                ? physicalMonitors
                : new Rectangle[] { physicalBounds };
            HiddenVddBounds = hiddenVddBounds;
            PeerEdge = peerEdge;
            ParkPoint = new Point(
                physicalBounds.Left + physicalBounds.Width / 2,
                physicalBounds.Top + physicalBounds.Height / 2);
        }

        public enum LocalMouseDecision
        {
            PassThrough = 0,
            ClampToPhysical = 1,
            CrossOutToPeer = 2,
            ForwardDeltaToPeer = 3
        }

        public struct LocalMouseResult
        {
            public LocalMouseDecision Decision;
            public Point ClampedPoint;
            public int Dx;
            public int Dy;
            public float NormPos;
        }

        /// <summary>处理本机物理鼠标移动（不含 INJECTED 事件）。</summary>
        public LocalMouseResult OnPhysicalMouseMove(int x, int y, long nowUtcTicks)
        {
            LocalMouseResult r = new LocalMouseResult();

            if (RemoteActive)
            {
                r.Decision = LocalMouseDecision.ForwardDeltaToPeer;
                r.Dx = x - ParkPoint.X;
                r.Dy = y - ParkPoint.Y;
                return r;
            }

            // 1) 若之前远端点击把系统光标移去了隐藏 VDD 舞台，本机一动物理鼠标就立即拉回物理屏。
            if (CursorInVddByRemoteInject && HiddenVddBounds.HasValue && HiddenVddBounds.Value.Contains(x, y))
            {
                CursorInVddByRemoteInject = false;
                r.Decision = LocalMouseDecision.ClampToPhysical;
                r.ClampedPoint = ClampToPhysicalMonitors(LastPhysicalPos);
                return r;
            }
            CursorInVddByRemoteInject = false;

            // 2) CA-06: 优先检测向 PeerEdge 方向的跨屏穿越（包括快速滑过边界进入紧邻隐藏 VDD 区域的越界样本），
            // 并按每块物理显示器实际外轮廓判定，消除异形多屏包围盒死区！
            bool inCooldown = nowUtcTicks < enterCooldownUntilTicks;
            float norm;
            if (!inCooldown && HitPhysicalOuterEdge(x, y, PeerEdge, out norm))
            {
                RemoteActive = true;
                PeerControllingUs = false;
                r.Decision = LocalMouseDecision.CrossOutToPeer;
                r.NormPos = norm;
                return r;
            }

            // 3) 非穿越方向进入隐藏 VDD 或越出物理屏时夹回最近物理显示器。
            if ((HiddenVddBounds.HasValue && HiddenVddBounds.Value.Contains(x, y)) ||
                !IsInsideAnyPhysicalMonitor(x, y))
            {
                Point clamped = ClampToPhysicalMonitors(new Point(x, y));
                LastPhysicalPos = clamped;
                r.Decision = LocalMouseDecision.ClampToPhysical;
                r.ClampedPoint = clamped;
                return r;
            }

            LastPhysicalPos = new Point(x, y);
            r.Decision = LocalMouseDecision.PassThrough;
            return r;
        }

        bool IsInsideAnyPhysicalMonitor(int x, int y)
        {
            Rectangle[] mons = PhysicalMonitors;
            if (mons == null || mons.Length == 0) return PhysicalBounds.Contains(x, y);
            for (int i = 0; i < mons.Length; i++)
            {
                if (mons[i].Contains(x, y)) return true;
            }
            return false;
        }

        Point ClampToPhysicalMonitors(Point p)
        {
            Rectangle[] mons = PhysicalMonitors;
            if (mons == null || mons.Length <= 1) return ClampPoint(p, PhysicalBounds);
            Point best = ClampPoint(p, mons[0]);
            long bestDist = DistSq(p, best);
            for (int i = 1; i < mons.Length; i++)
            {
                Point c = ClampPoint(p, mons[i]);
                long d = DistSq(p, c);
                if (d < bestDist) { bestDist = d; best = c; }
            }
            return best;
        }

        static long DistSq(Point a, Point b)
        {
            long dx = a.X - b.X;
            long dy = a.Y - b.Y;
            return dx * dx + dy * dy;
        }

        /// <summary>
        /// 按每块物理显示器的真实外轮廓判定是否撞击/越过 PeerEdge（兼容异形多屏且不被隐藏 VDD 提前吞掉）。
        /// </summary>
        bool HitPhysicalOuterEdge(int x, int y, CollabEdge edge, out float norm)
        {
            Rectangle[] mons = PhysicalMonitors;
            if (mons == null || mons.Length <= 1)
                return HitEdge(x, y, PhysicalBounds, edge, out norm);

            // 找到上次或当前坐标对应的物理显示器，避免异形高低屏在较矮屏底部误撞较高屏的悬空边（CA-06）
            int refY = LastPhysicalPos.Y;
            int refX = LastPhysicalPos.X;
            for (int i = 0; i < mons.Length; i++)
            {
                Rectangle m = mons[i];
                if (!m.Contains(refX, refY) && !m.Contains(x, y)) continue;
                switch (edge)
                {
                    case CollabEdge.Right:
                        if ((y >= m.Top && y < m.Bottom) || (refY >= m.Top && refY < m.Bottom))
                        {
                            if (x >= m.Right - 1 && !HasPhysicalMonitorTouching(mons, i, m.Right + 2, Math.Max(m.Top, Math.Min(m.Bottom - 1, y))))
                            {
                                norm = Clamp01((float)(y - PhysicalBounds.Top) / Math.Max(1, PhysicalBounds.Height - 1));
                                return true;
                            }
                        }
                        break;
                    case CollabEdge.Left:
                        if ((y >= m.Top && y < m.Bottom) || (refY >= m.Top && refY < m.Bottom))
                        {
                            if (x <= m.Left && !HasPhysicalMonitorTouching(mons, i, m.Left - 2, Math.Max(m.Top, Math.Min(m.Bottom - 1, y))))
                            {
                                norm = Clamp01((float)(y - PhysicalBounds.Top) / Math.Max(1, PhysicalBounds.Height - 1));
                                return true;
                            }
                        }
                        break;
                    case CollabEdge.Top:
                        if ((x >= m.Left && x < m.Right) || (refX >= m.Left && refX < m.Right))
                        {
                            if (y <= m.Top && !HasPhysicalMonitorTouching(mons, i, Math.Max(m.Left, Math.Min(m.Right - 1, x)), m.Top - 2))
                            {
                                norm = Clamp01((float)(x - PhysicalBounds.Left) / Math.Max(1, PhysicalBounds.Width - 1));
                                return true;
                            }
                        }
                        break;
                    case CollabEdge.Bottom:
                        if ((x >= m.Left && x < m.Right) || (refX >= m.Left && refX < m.Right))
                        {
                            if (y >= m.Bottom - 1 && !HasPhysicalMonitorTouching(mons, i, Math.Max(m.Left, Math.Min(m.Right - 1, x)), m.Bottom + 2))
                            {
                                norm = Clamp01((float)(x - PhysicalBounds.Left) / Math.Max(1, PhysicalBounds.Width - 1));
                                return true;
                            }
                        }
                        break;
                }
            }
            return HitEdge(x, y, PhysicalBounds, edge, out norm);
        }

        static bool HasPhysicalMonitorTouching(Rectangle[] mons, int selfIdx, int px, int py)
        {
            for (int j = 0; j < mons.Length; j++)
            {
                if (j == selfIdx) continue;
                if (mons[j].Contains(px, py)) return true;
            }
            return false;
        }

        /// <summary>收到对端 KvmLeave（对端光标划回我们这侧）→ 恢复本机控制并定位到真实物理屏内（P2-24 兼容异形多屏）。</summary>
        public Point OnReturnFromPeer(CollabEdge exitEdgeOnPeer, float normPos, long nowUtcTicks)
        {
            RemoteActive = false;
            PeerControllingUs = false;
            enterCooldownUntilTicks = nowUtcTicks + TimeSpan.FromMilliseconds(CooldownMs).Ticks;
            Rectangle targetMon = SelectOuterMonitorForEdge(PeerEdge, normPos);
            Point entry = ClampToPhysicalMonitors(ComputeEntryPoint(targetMon, PeerEdge, normPos, EntryInsetPx));
            LastPhysicalPos = entry;
            return entry;
        }

        /// <summary>紧急释放（Ctrl+Alt+Shift+F12 / 断线）：强制回到 Local。</summary>
        public Point ForceReleaseToLocal(long nowUtcTicks)
        {
            RemoteActive = false;
            PeerControllingUs = false;
            enterCooldownUntilTicks = nowUtcTicks + TimeSpan.FromMilliseconds(CooldownMs).Ticks;
            Point p = ClampPoint(LastPhysicalPos, PhysicalBounds);
            LastPhysicalPos = p;
            return p;
        }

        /// <summary>收到对端 KvmEnter（对端光标进入本机桌面）→ 计算本机真实物理屏内落点（P2-24 兼容异形多屏）。</summary>
        public Point OnPeerEnter(CollabEdge senderExitEdge, float normPos)
        {
            RemoteActive = false;
            PeerControllingUs = true;
            // 对端从它的 senderExitEdge 出去，就从我们面向对端的 PeerEdge 进来；
            // 按真实物理显示器选定面向 PeerEdge 的物理屏，避免异形多屏落入空白死区。
            Rectangle targetMon = SelectOuterMonitorForEdge(PeerEdge, normPos);
            Point entry = ClampToPhysicalMonitors(ComputeEntryPoint(targetMon, PeerEdge, normPos, EntryInsetPx));
            PeerCursorX = entry.X;
            PeerCursorY = entry.Y;
            return entry;
        }

        Rectangle SelectOuterMonitorForEdge(CollabEdge edge, float normPos)
        {
            Rectangle[] mons = PhysicalMonitors;
            if (mons == null || mons.Length <= 1) return PhysicalBounds;

            normPos = Clamp01(normPos);
            // 先找面向 edge 且该方向无相邻物理屏遮挡的外轮廓显示器集合
            List<Rectangle> outer = new List<Rectangle>();
            for (int i = 0; i < mons.Length; i++)
            {
                if (!HasAdjacentMonitorBeyond(mons, i, edge)) outer.Add(mons[i]);
            }
            if (outer.Count == 0) outer.AddRange(mons);
            if (outer.Count == 1) return outer[0];

            // 多块屏并列同一外边时，按垂直于 edge 的轴选最贴合 normPos 的屏
            bool horizEdge = (edge == CollabEdge.Top || edge == CollabEdge.Bottom);
            int refCoord = horizEdge
                ? (PhysicalBounds.Left + (int)Math.Round(normPos * Math.Max(0, PhysicalBounds.Width - 1)))
                : (PhysicalBounds.Top + (int)Math.Round(normPos * Math.Max(0, PhysicalBounds.Height - 1)));
            Rectangle best = outer[0];
            int bestDist = int.MaxValue;
            for (int i = 0; i < outer.Count; i++)
            {
                Rectangle m = outer[i];
                int lo = horizEdge ? m.Left : m.Top;
                int hi = horizEdge ? (m.Right - 1) : (m.Bottom - 1);
                int d = (refCoord < lo) ? (lo - refCoord) : (refCoord > hi ? (refCoord - hi) : 0);
                if (d < bestDist) { bestDist = d; best = m; }
            }
            return best;
        }

        static bool HasAdjacentMonitorBeyond(Rectangle[] mons, int idx, CollabEdge edge)
        {
            Rectangle a = mons[idx];
            for (int j = 0; j < mons.Length; j++)
            {
                if (j == idx) continue;
                Rectangle b = mons[j];
                switch (edge)
                {
                    case CollabEdge.Right:
                        if (b.Left >= a.Right - 4 && b.Bottom > a.Top && b.Top < a.Bottom) return true;
                        break;
                    case CollabEdge.Left:
                        if (b.Right <= a.Left + 4 && b.Bottom > a.Top && b.Top < a.Bottom) return true;
                        break;
                    case CollabEdge.Top:
                        if (b.Bottom <= a.Top + 4 && b.Right > a.Left && b.Left < a.Right) return true;
                        break;
                    case CollabEdge.Bottom:
                        if (b.Top >= a.Bottom - 4 && b.Right > a.Left && b.Left < a.Right) return true;
                        break;
                }
            }
            return false;
        }

        /// <summary>显式同步对端控制本机时的当前光标坐标（如跨屏拖窗交接对准标题栏落点后调用）。</summary>
        public void SetPeerCursorPos(int x, int y)
        {
            Point p = ClampToPhysicalMonitors(new Point(x, y));
            PeerCursorX = p.X;
            PeerCursorY = p.Y;
        }

        /// <summary>
        /// 处理对端发来的相对鼠标位移（P2-24: 按当前所在真实物理屏外轮廓判离开并夹回真实屏）：
        /// 返回 true 表示仍停留在我们物理屏内（out newX, out newY）；
        /// 返回 false 表示已划出返回对端（out leaveNormPos）。
        /// </summary>
        public bool OnPeerMouseDelta(int dx, int dy, out int newX, out int newY, out float leaveNormPos)
        {
            leaveNormPos = 0.5f;
            int nx = PeerCursorX + dx;
            int ny = PeerCursorY + dy;

            Rectangle[] mons = PhysicalMonitors;
            if (mons != null && mons.Length > 1)
            {
                // 找到当前所在（或最近）物理屏，按其真实外轮廓判定是否越界返回对端
                int curIdx = 0;
                long bestDist = long.MaxValue;
                Point curPt = new Point(PeerCursorX, PeerCursorY);
                for (int i = 0; i < mons.Length; i++)
                {
                    if (mons[i].Contains(PeerCursorX, PeerCursorY)) { curIdx = i; break; }
                    long d = DistSq(curPt, ClampPoint(curPt, mons[i]));
                    if (d < bestDist) { bestDist = d; curIdx = i; }
                }
                Rectangle curMon = mons[curIdx];
                if (!IsInsideAnyPhysicalMonitor(nx, ny) &&
                    CrossedBeyondEdge(nx, ny, curMon, PeerEdge, out leaveNormPos))
                {
                    PeerControllingUs = false;
                    newX = PeerCursorX;
                    newY = PeerCursorY;
                    return false;
                }
                Point clampedMulti = IsInsideAnyPhysicalMonitor(nx, ny)
                    ? new Point(nx, ny)
                    : ClampToPhysicalMonitors(new Point(nx, ny));
                PeerCursorX = clampedMulti.X;
                PeerCursorY = clampedMulti.Y;
                newX = PeerCursorX;
                newY = PeerCursorY;
                return true;
            }

            if (CrossedBeyondEdge(nx, ny, PhysicalBounds, PeerEdge, out leaveNormPos))
            {
                PeerControllingUs = false;
                newX = PeerCursorX;
                newY = PeerCursorY;
                return false;
            }

            Point clamped = ClampPoint(new Point(nx, ny), PhysicalBounds);
            PeerCursorX = clamped.X;
            PeerCursorY = clamped.Y;
            newX = PeerCursorX;
            newY = PeerCursorY;
            return true;
        }

        public static bool HitEdge(int x, int y, Rectangle b, CollabEdge edge, out float norm)
        {
            norm = 0.5f;
            if (b.Width <= 1 || b.Height <= 1) return false;
            switch (edge)
            {
                case CollabEdge.Right:
                    if (x >= b.Right - 1)
                    {
                        norm = Clamp01((float)(y - b.Top) / (b.Height - 1));
                        return true;
                    }
                    return false;
                case CollabEdge.Left:
                    if (x <= b.Left)
                    {
                        norm = Clamp01((float)(y - b.Top) / (b.Height - 1));
                        return true;
                    }
                    return false;
                case CollabEdge.Top:
                    if (y <= b.Top)
                    {
                        norm = Clamp01((float)(x - b.Left) / (b.Width - 1));
                        return true;
                    }
                    return false;
                case CollabEdge.Bottom:
                    if (y >= b.Bottom - 1)
                    {
                        norm = Clamp01((float)(x - b.Left) / (b.Width - 1));
                        return true;
                    }
                    return false;
                default:
                    return false;
            }
        }

        static bool CrossedBeyondEdge(int x, int y, Rectangle b, CollabEdge edge, out float norm)
        {
            norm = 0.5f;
            if (b.Width <= 1 || b.Height <= 1) return false;
            switch (edge)
            {
                case CollabEdge.Right:
                    if (x >= b.Right)
                    {
                        norm = Clamp01((float)(y - b.Top) / (b.Height - 1));
                        return true;
                    }
                    return false;
                case CollabEdge.Left:
                    if (x < b.Left)
                    {
                        norm = Clamp01((float)(y - b.Top) / (b.Height - 1));
                        return true;
                    }
                    return false;
                case CollabEdge.Top:
                    if (y < b.Top)
                    {
                        norm = Clamp01((float)(x - b.Left) / (b.Width - 1));
                        return true;
                    }
                    return false;
                case CollabEdge.Bottom:
                    if (y >= b.Bottom)
                    {
                        norm = Clamp01((float)(x - b.Left) / (b.Width - 1));
                        return true;
                    }
                    return false;
                default:
                    return false;
            }
        }

        public static Point ComputeEntryPoint(Rectangle b, CollabEdge entryEdge, float norm, int inset)
        {
            norm = Clamp01(norm);
            int x = b.Left + (int)Math.Round(norm * Math.Max(0, b.Width - 1));
            int y = b.Top + (int)Math.Round(norm * Math.Max(0, b.Height - 1));
            switch (entryEdge)
            {
                case CollabEdge.Right: x = b.Right - 1 - inset; break;
                case CollabEdge.Left: x = b.Left + inset; break;
                case CollabEdge.Top: y = b.Top + inset; break;
                case CollabEdge.Bottom: y = b.Bottom - 1 - inset; break;
            }
            return ClampPoint(new Point(x, y), b);
        }

        public static Point ClampPoint(Point p, Rectangle b)
        {
            int x = p.X;
            int y = p.Y;
            if (x < b.Left) x = b.Left;
            if (x >= b.Right) x = b.Right - 1;
            if (y < b.Top) y = b.Top;
            if (y >= b.Bottom) y = b.Bottom - 1;
            return new Point(x, y);
        }

        static float Clamp01(float v)
        {
            if (v < 0f) return 0f;
            if (v > 1f) return 1f;
            return v;
        }
    }

    /// <summary>
    /// 安全的硬件级 SendInput 注入器：
    /// - 鼠标绝对定位使用 MOUSEEVENTF_VIRTUALDESK，确保多屏与后台 VDD 舞台坐标精准命中；
    /// - 跟踪已按下的远端按键/鼠标键，离开或断线时一键全释放，杜绝卡键。
    /// </summary>
    internal sealed class CollabInputInjector
    {
        readonly object lk = new object();
        readonly Dictionary<ushort, bool> heldKeys = new Dictionary<ushort, bool>();
        readonly HashSet<byte> heldButtons = new HashSet<byte>();

        const uint INPUT_MOUSE = 0;
        const uint INPUT_KEYBOARD = 1;

        const uint MOUSEEVENTF_MOVE = 0x0001;
        const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        const uint MOUSEEVENTF_LEFTUP = 0x0004;
        const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
        const uint MOUSEEVENTF_XDOWN = 0x0080;
        const uint MOUSEEVENTF_XUP = 0x0100;
        const uint MOUSEEVENTF_WHEEL = 0x0800;
        const uint MOUSEEVENTF_HWHEEL = 0x01000;
        const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
        const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

        const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        const uint KEYEVENTF_KEYUP = 0x0002;
        const uint KEYEVENTF_UNICODE = 0x0004;

        const int SM_XVIRTUALSCREEN = 76;
        const int SM_YVIRTUALSCREEN = 77;
        const int SM_CXVIRTUALSCREEN = 78;
        const int SM_CYVIRTUALSCREEN = 79;

        [StructLayout(LayoutKind.Sequential)]
        struct INPUT
        {
            public uint type;
            public InputUnion u;
        }

        [StructLayout(LayoutKind.Explicit)]
        struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

        public void MoveAbsolute(int screenX, int screenY)
        {
            int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
            int vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

            int nx = (int)Math.Round(((double)(screenX - vx) * 65535.0) / Math.Max(1, vw - 1));
            int ny = (int)Math.Round(((double)(screenY - vy) * 65535.0) / Math.Max(1, vh - 1));
            if (nx < 0) nx = 0; if (nx > 65535) nx = 65535;
            if (ny < 0) ny = 0; if (ny > 65535) ny = 65535;

            INPUT[] arr = new INPUT[1];
            arr[0].type = INPUT_MOUSE;
            arr[0].u.mi.dx = nx;
            arr[0].u.mi.dy = ny;
            arr[0].u.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
            SendInput(1, arr, Marshal.SizeOf(typeof(INPUT)));
        }

        public void MouseButton(byte button, bool down)
        {
            uint flags = 0;
            uint data = 0;
            switch (button)
            {
                case 1: flags = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP; break;
                case 2: flags = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP; break;
                case 3: flags = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP; break;
                case 4: flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP; data = 1; break;
                case 5: flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP; data = 2; break;
                default: return;
            }
            INPUT[] arr = new INPUT[1];
            arr[0].type = INPUT_MOUSE;
            arr[0].u.mi.mouseData = data;
            arr[0].u.mi.dwFlags = flags;
            // P2-27: 书签更新与 SendInput 放在同一把锁内，防止与 ReleaseAll 交错导致释放后残留按下
            lock (lk)
            {
                if (down) heldButtons.Add(button);
                else heldButtons.Remove(button);
                SendInput(1, arr, Marshal.SizeOf(typeof(INPUT)));
            }
        }

        public void MouseWheel(int delta, bool horizontal)
        {
            INPUT[] arr = new INPUT[1];
            arr[0].type = INPUT_MOUSE;
            arr[0].u.mi.mouseData = unchecked((uint)delta);
            arr[0].u.mi.dwFlags = horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL;
            SendInput(1, arr, Marshal.SizeOf(typeof(INPUT)));
        }

        public void Key(ushort vk, ushort scan, bool down, bool extended)
        {
            if (vk == 0 && scan == 0) return;
            if (scan == 0 && vk != 0) scan = (ushort)MapVirtualKeyW(vk, 0);
            uint flags = 0;
            if (!down) flags |= KEYEVENTF_KEYUP;
            if (extended) flags |= KEYEVENTF_EXTENDEDKEY;
            INPUT[] arr = new INPUT[1];
            arr[0].type = INPUT_KEYBOARD;
            arr[0].u.ki.wVk = vk;
            arr[0].u.ki.wScan = scan;
            arr[0].u.ki.dwFlags = flags;
            lock (lk)
            {
                if (down) heldKeys[vk] = extended;
                else heldKeys.Remove(vk);
                SendInput(1, arr, Marshal.SizeOf(typeof(INPUT)));
            }
        }

        /// <summary>
        /// N05-2 / R3-05-3: 仅当该键确实处于本注入器记录的已按下集合（heldKeys）时才发 KEYUP 并移除，
        /// 既确保目标窗口关闭后能安全抬起防粘键，又彻底杜绝锁存态或恶意对端随意注入任意 KEYUP 干扰本机修饰键。
        /// </summary>
        public bool ReleaseKeyIfHeld(ushort vk, ushort scan, bool extended)
        {
            if (vk == 0) return false;
            lock (lk)
            {
                bool origExt;
                if (!heldKeys.TryGetValue(vk, out origExt)) return false;
                heldKeys.Remove(vk);
                if (scan == 0) scan = (ushort)MapVirtualKeyW(vk, 0);
                uint flags = KEYEVENTF_KEYUP;
                if (origExt || extended) flags |= KEYEVENTF_EXTENDEDKEY;
                INPUT[] arr = new INPUT[1];
                arr[0].type = INPUT_KEYBOARD;
                arr[0].u.ki.wVk = vk;
                arr[0].u.ki.wScan = scan;
                arr[0].u.ki.dwFlags = flags;
                SendInput(1, arr, Marshal.SizeOf(typeof(INPUT)));
                return true;
            }
        }

        /// <summary>注入已组词完成的中文/Unicode 文本（支持代理对 Emoji）。</summary>
        public void UnicodeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            INPUT[] arr = new INPUT[text.Length * 2];
            int idx = 0;
            for (int i = 0; i < text.Length; i++)
            {
                ushort ch = (ushort)text[i];
                arr[idx].type = INPUT_KEYBOARD;
                arr[idx].u.ki.wVk = 0;
                arr[idx].u.ki.wScan = ch;
                arr[idx].u.ki.dwFlags = KEYEVENTF_UNICODE;
                idx++;
                arr[idx].type = INPUT_KEYBOARD;
                arr[idx].u.ki.wVk = 0;
                arr[idx].u.ki.wScan = ch;
                arr[idx].u.ki.dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;
                idx++;
            }
            SendInput((uint)arr.Length, arr, Marshal.SizeOf(typeof(INPUT)));
        }

        public void ReleaseAll()
        {
            lock (lk)
            {
                if (heldButtons.Count > 0)
                {
                    List<byte> btns = new List<byte>(heldButtons);
                    heldButtons.Clear();
                    for (int i = 0; i < btns.Count; i++)
                    {
                        uint flags = 0; uint data = 0;
                        switch (btns[i])
                        {
                            case 1: flags = MOUSEEVENTF_LEFTUP; break;
                            case 2: flags = MOUSEEVENTF_RIGHTUP; break;
                            case 3: flags = MOUSEEVENTF_MIDDLEUP; break;
                            case 4: flags = MOUSEEVENTF_XUP; data = 1; break;
                            case 5: flags = MOUSEEVENTF_XUP; data = 2; break;
                        }
                        if (flags != 0)
                        {
                            INPUT[] arr = new INPUT[1];
                            arr[0].type = INPUT_MOUSE;
                            arr[0].u.mi.mouseData = data;
                            arr[0].u.mi.dwFlags = flags;
                            SendInput(1, arr, Marshal.SizeOf(typeof(INPUT)));
                        }
                    }
                }
                if (heldKeys.Count > 0)
                {
                    List<KeyValuePair<ushort, bool>> keys = new List<KeyValuePair<ushort, bool>>(heldKeys);
                    heldKeys.Clear();
                    for (int i = 0; i < keys.Count; i++)
                    {
                        ushort vk = keys[i].Key;
                        ushort scan = vk != 0 ? (ushort)MapVirtualKeyW(vk, 0) : (ushort)0;
                        uint flags = KEYEVENTF_KEYUP | (keys[i].Value ? KEYEVENTF_EXTENDEDKEY : 0u);
                        INPUT[] arr = new INPUT[1];
                        arr[0].type = INPUT_KEYBOARD;
                        arr[0].u.ki.wVk = vk;
                        arr[0].u.ki.wScan = scan;
                        arr[0].u.ki.dwFlags = flags;
                        SendInput(1, arr, Marshal.SizeOf(typeof(INPUT)));
                    }
                }
            }
        }

        public int HeldKeyCount
        {
            get { lock (lk) return heldKeys.Count + heldButtons.Count; }
        }
    }

    /// <summary>
    /// 专用消息循环线程上的低级键鼠钩子（WH_MOUSE_LL + WH_KEYBOARD_LL）。
    /// 回调内绝不做网络阻塞 I/O，只通过事件把轻量结构体交给外层异步发送队列。
    /// </summary>
    internal sealed class CollabKvmHooks : IDisposable
    {
        const int WH_KEYBOARD_LL = 13;
        const int WH_MOUSE_LL = 14;
        const int WM_QUIT = 0x0012;
        const uint WM_INPUT = 0x00FF;
        const uint RIM_TYPEMOUSE = 0;
        const uint RID_INPUT = 0x10000003;
        const uint RIDEV_INPUTSINK = 0x00000100;
        const ushort MOUSE_MOVE_ABSOLUTE = 0x0001;
        static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);

        const int WM_MOUSEMOVE = 0x0200;
        const int WM_LBUTTONDOWN = 0x0201;
        const int WM_LBUTTONUP = 0x0202;
        const int WM_RBUTTONDOWN = 0x0204;
        const int WM_RBUTTONUP = 0x0205;
        const int WM_MBUTTONDOWN = 0x0207;
        const int WM_MBUTTONUP = 0x0208;
        const int WM_MOUSEWHEEL = 0x020A;
        const int WM_XBUTTONDOWN = 0x020B;
        const int WM_XBUTTONUP = 0x020C;
        const int WM_MOUSEHWHEEL = 0x020E;

        const int WM_KEYDOWN = 0x0100;
        const int WM_KEYUP = 0x0101;
        const int WM_SYSKEYDOWN = 0x0104;
        const int WM_SYSKEYUP = 0x0105;

        const uint LLMHF_INJECTED = 0x00000001;
        const uint LLMHF_LOWER_IL_INJECTED = 0x00000002;
        const uint LLKHF_EXTENDED = 0x00000001;
        const uint LLKHF_LOWER_IL_INJECTED = 0x00000002;
        const uint LLKHF_INJECTED = 0x00000010;

        const ushort VK_CONTROL = 0x11;
        const ushort VK_LCONTROL = 0xA2;
        const ushort VK_RCONTROL = 0xA3;
        const ushort VK_MENU = 0x12;
        const ushort VK_LMENU = 0xA4;
        const ushort VK_RMENU = 0xA5;
        const ushort VK_SHIFT = 0x10;
        const ushort VK_LSHIFT = 0xA0;
        const ushort VK_RSHIFT = 0xA1;
        const ushort VK_F12 = 0x7B;
        const ushort VK_PAUSE = 0x13;
        const ushort VK_LEFT = 0x25;
        const ushort VK_UP = 0x26;
        const ushort VK_RIGHT = 0x27;
        const ushort VK_DOWN = 0x28;

        delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
        delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WNDCLASSEXW
        {
            public uint cbSize;
            public uint style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public IntPtr hDevice;
            public IntPtr wParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int x, y; }

        [StructLayout(LayoutKind.Sequential)]
        struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr SetWindowsHookExW(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("user32.dll")]
        static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint min, uint max);

        [DllImport("user32.dll")]
        static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        static extern IntPtr DispatchMessageW(ref MSG lpMsg);

        [DllImport("user32.dll")]
        static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName,
            uint dwStyle, int x, int y, int nWidth, int nHeight,
            IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, byte[] pData, ref uint pcbSize, uint cbSizeHeader);

        readonly KvmEdgeRouter router;
        readonly object routerLock = new object();
        readonly Dictionary<ushort, bool> remoteForwardedKeys = new Dictionary<ushort, bool>();
        readonly HashSet<byte> remoteForwardedButtons = new HashSet<byte>();
        bool carriedLeftAcross;
        Thread hookThread;
        uint hookThreadId;
        IntPtr mouseHook;
        IntPtr kbdHook;
        HookProc mouseProc;
        HookProc kbdProc;
        WndProcDelegate rawWndProc;
        IntPtr rawHwnd;
        string rawClassName;
        volatile bool rawInputRegistered;
        bool seenRealRawDevice;
        byte[] rawBuf = new byte[128];
        volatile bool running;
        volatile bool physicalLeftDown;
        readonly ManualResetEvent started = new ManualResetEvent(false);

        public event Action<CollabEdge, float, bool> CrossedOutToPeer;
        public event Action<int, int> ForwardMouseDelta;
        public event Action<byte, bool> ForwardMouseButton;
        public event Action<int, bool> ForwardMouseWheel;
        public event Action<ushort, ushort, bool, bool> ForwardKey;
        public event Action EmergencyRelease;
        public event Action PushWindowHotkey;
        public event Action<int, int, bool> LocalPhysicalMouseActivity;

        public KvmEdgeRouter Router { get { return router; } }
        public object RouterLock { get { return routerLock; } }
        public bool PhysicalLeftDown { get { return physicalLeftDown; } }

        public CollabKvmHooks(KvmEdgeRouter edgeRouter)
        {
            router = edgeRouter;
        }

        public bool Start()
        {
            if (running) return true;
            running = true;
            started.Reset();
            hookThread = new Thread(HookThreadMain);
            hookThread.IsBackground = true;
            hookThread.Name = "CollabKvmHooks";
            hookThread.Start();
            started.WaitOne(3000);
            return mouseHook != IntPtr.Zero && kbdHook != IntPtr.Zero;
        }

        void HookThreadMain()
        {
            hookThreadId = GetCurrentThreadId();
            mouseProc = OnMouseHook;
            kbdProc = OnKeyboardHook;
            IntPtr mod = GetModuleHandleW(null);
            SetupRawMouseInput(mod);
            mouseHook = SetWindowsHookExW(WH_MOUSE_LL, mouseProc, mod, 0);
            kbdHook = SetWindowsHookExW(WH_KEYBOARD_LL, kbdProc, mod, 0);
            started.Set();

            try
            {
                MSG msg;
                while (running && GetMessageW(out msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }
            catch (Exception) { }
            finally
            {
                if (mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(mouseHook); mouseHook = IntPtr.Zero; }
                if (kbdHook != IntPtr.Zero) { UnhookWindowsHookEx(kbdHook); kbdHook = IntPtr.Zero; }
                TeardownRawMouseInput(mod);
            }
        }

        void SetupRawMouseInput(IntPtr hInst)
        {
            try
            {
                rawWndProc = OnRawWindowMessage;
                rawClassName = "SpanScreenCollabRaw_" + hookThreadId + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                WNDCLASSEXW wc = new WNDCLASSEXW();
                wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEXW));
                wc.lpfnWndProc = rawWndProc;
                wc.hInstance = hInst;
                wc.lpszClassName = rawClassName;
                if (RegisterClassExW(ref wc) == 0) { rawClassName = null; return; }

                rawHwnd = CreateWindowExW(0, rawClassName, "", 0, 0, 0, 0, 0,
                    HWND_MESSAGE, IntPtr.Zero, hInst, IntPtr.Zero);
                if (rawHwnd == IntPtr.Zero)
                {
                    UnregisterClassW(rawClassName, hInst);
                    rawClassName = null;
                    return;
                }

                RAWINPUTDEVICE[] devs = new RAWINPUTDEVICE[1];
                devs[0].usUsagePage = 0x01; // Generic Desktop Controls
                devs[0].usUsage = 0x02;     // Mouse
                devs[0].dwFlags = RIDEV_INPUTSINK;
                devs[0].hwndTarget = rawHwnd;
                rawInputRegistered = RegisterRawInputDevices(devs, 1, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE)));
            }
            catch (Exception)
            {
                rawInputRegistered = false;
            }
        }

        void TeardownRawMouseInput(IntPtr hInst)
        {
            rawInputRegistered = false;
            if (rawHwnd != IntPtr.Zero)
            {
                try { DestroyWindow(rawHwnd); } catch (Exception) { }
                rawHwnd = IntPtr.Zero;
            }
            if (!string.IsNullOrEmpty(rawClassName))
            {
                try { UnregisterClassW(rawClassName, hInst); } catch (Exception) { }
                rawClassName = null;
            }
        }

        IntPtr OnRawWindowMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_INPUT && running)
            {
                try
                {
                    bool isRemote;
                    lock (routerLock) isRemote = router.RemoteActive;
                    if (isRemote)
                    {
                        uint headerSize = (uint)Marshal.SizeOf(typeof(RAWINPUTHEADER));
                        uint cbSize = 0;
                        if (GetRawInputData(lParam, RID_INPUT, null, ref cbSize, headerSize) == 0 &&
                            cbSize > 0 && cbSize <= 4096)
                        {
                            if (rawBuf.Length < cbSize) rawBuf = new byte[cbSize];
                            uint read = GetRawInputData(lParam, RID_INPUT, rawBuf, ref cbSize, headerSize);
                            int dx, dy;
                            bool hasDev;
                            if (read != 0xFFFFFFFFu &&
                                TryParseRawMouseDelta(rawBuf, (int)read, (int)headerSize, IntPtr.Size,
                                    out dx, out dy, out hasDev))
                            {
                                if (hasDev) seenRealRawDevice = true;
                                if (hasDev || !seenRealRawDevice)
                                {
                                    Action<int, int> cb = ForwardMouseDelta;
                                    if (cb != null) cb(dx, dy);
                                }
                            }
                        }
                    }
                }
                catch (Exception) { }
            }
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        /// <summary>
        /// 解析 Win32 RAWINPUT 字节缓冲中的相对鼠标位移（独立于 OS 光标位置，彻底免疫 SendInput(MOVE_ABSOLUTE) 互抢）。
        /// 纯静态方法供单机自检验证 x86/x64 偏移。
        /// </summary>
        internal static bool TryParseRawMouseDelta(byte[] buf, int bytesRead, int headerSize, int ptrSize,
            out int dx, out int dy, out bool hasDevice)
        {
            dx = 0; dy = 0; hasDevice = false;
            if (buf == null || headerSize < 16 || bytesRead < headerSize + 20 || buf.Length < headerSize + 20)
                return false;
            uint dwType = BitConverter.ToUInt32(buf, 0);
            if (dwType != RIM_TYPEMOUSE) return false;
            hasDevice = (ptrSize == 8)
                ? (BitConverter.ToInt64(buf, 8) != 0L)
                : (BitConverter.ToInt32(buf, 8) != 0);
            ushort usFlags = BitConverter.ToUInt16(buf, headerSize);
            if ((usFlags & MOUSE_MOVE_ABSOLUTE) != 0) return false;
            dx = BitConverter.ToInt32(buf, headerSize + 12);
            dy = BitConverter.ToInt32(buf, headerSize + 16);
            return dx != 0 || dy != 0;
        }

        /// <summary>跨屏拖窗交接时本机已主动补发 LEFTUP 结束本地拖放，清除滞留标志避免松手时重复放行。</summary>
        public void MarkLocalLeftReleased()
        {
            lock (routerLock) carriedLeftAcross = false;
        }

        IntPtr OnMouseHook(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && running)
            {
                try
                {
                    MSLLHOOKSTRUCT info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                    // 远程注入的事件必须放行，才能命中后台 VDD 舞台或驱动本机桌面。
                    if ((info.flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) != 0)
                        return CallNextHookEx(mouseHook, nCode, wParam, lParam);

                    int msg = wParam.ToInt32();
                    if (msg == WM_LBUTTONDOWN) physicalLeftDown = true;
                    else if (msg == WM_LBUTTONUP) physicalLeftDown = false;

                    if (msg == WM_MOUSEMOVE)
                    {
                        KvmEdgeRouter.LocalMouseResult res;
                        CollabEdge peerEdge;
                        Point park;
                        lock (routerLock)
                        {
                            res = router.OnPhysicalMouseMove(info.pt.x, info.pt.y, DateTime.UtcNow.Ticks);
                            peerEdge = router.PeerEdge;
                            park = router.ParkPoint;
                        }

                        if (res.Decision == KvmEdgeRouter.LocalMouseDecision.PassThrough)
                        {
                            Action<int, int, bool> act = LocalPhysicalMouseActivity;
                            if (act != null) act(info.pt.x, info.pt.y, physicalLeftDown);
                            return CallNextHookEx(mouseHook, nCode, wParam, lParam);
                        }
                        if (res.Decision == KvmEdgeRouter.LocalMouseDecision.ClampToPhysical)
                        {
                            SetCursorPos(res.ClampedPoint.X, res.ClampedPoint.Y);
                            return new IntPtr(1);
                        }
                        if (res.Decision == KvmEdgeRouter.LocalMouseDecision.CrossOutToPeer)
                        {
                            // 启用 Raw Input 时不再把光标硬拽回屏幕中央 ParkPoint，防止拖窗瞬间跳回屏中且避免与舞台注入抢光标
                            if (!rawInputRegistered) SetCursorPos(park.X, park.Y);
                            // CA-09: 若按住左键拖窗跨屏，对端会代按左键，此处登记 button 1 与 carry 标记，
                            // 确保松手时把 MouseUp 转发给对端防卡键。
                            if (physicalLeftDown)
                            {
                                lock (routerLock)
                                {
                                    remoteForwardedButtons.Add(1);
                                    carriedLeftAcross = true;
                                }
                            }
                            Action<CollabEdge, float, bool> cb = CrossedOutToPeer;
                            if (cb != null) cb(peerEdge, res.NormPos, physicalLeftDown);
                            return new IntPtr(1);
                        }
                        if (res.Decision == KvmEdgeRouter.LocalMouseDecision.ForwardDeltaToPeer)
                        {
                            // Raw Input 模式下直接拦截物理移动，由 WM_INPUT 独立上报真实相对位移，
                            // 绝不调用 SetCursorPos(park)，从而与对端操作本机舞台代理窗的 SendInput 零冲突！
                            if (rawInputRegistered) return new IntPtr(1);
                            if (res.Dx != 0 || res.Dy != 0)
                            {
                                SetCursorPos(park.X, park.Y);
                                if (Math.Abs(res.Dx) <= 400 && Math.Abs(res.Dy) <= 400)
                                {
                                    Action<int, int> cb = ForwardMouseDelta;
                                    if (cb != null) cb(res.Dx, res.Dy);
                                }
                            }
                            return new IntPtr(1);
                        }
                    }

                    bool isRemote;
                    lock (routerLock) isRemote = router.RemoteActive;
                    if (isRemote)
                    {
                        byte btn = 0;
                        bool down = false;
                        if (msg == WM_LBUTTONDOWN) { btn = 1; down = true; }
                        else if (msg == WM_LBUTTONUP) { btn = 1; down = false; }
                        else if (msg == WM_RBUTTONDOWN) { btn = 2; down = true; }
                        else if (msg == WM_RBUTTONUP) { btn = 2; down = false; }
                        else if (msg == WM_MBUTTONDOWN) { btn = 3; down = true; }
                        else if (msg == WM_MBUTTONUP) { btn = 3; down = false; }
                        else if (msg == WM_XBUTTONDOWN || msg == WM_XBUTTONUP)
                        {
                            int xb = (int)((info.mouseData >> 16) & 0xFFFF);
                            btn = xb == 2 ? (byte)5 : (byte)4;
                            down = (msg == WM_XBUTTONDOWN);
                        }
                        if (btn != 0)
                        {
                            // CA-09: 若鼠标键是在切入远端前就已在本机按住的，抬起时放行给本机防卡键；
                            // 拖窗跨屏（carriedLeftAcross）松手时同时转发给对端并放行给本机。
                            bool shouldForward = true;
                            bool alsoPassLocal = false;
                            lock (routerLock)
                            {
                                if (down) remoteForwardedButtons.Add(btn);
                                else
                                {
                                    if (btn == 1 && carriedLeftAcross)
                                    {
                                        carriedLeftAcross = false;
                                        remoteForwardedButtons.Remove(1);
                                        shouldForward = true;
                                        alsoPassLocal = true;
                                    }
                                    else if (!remoteForwardedButtons.Remove(btn))
                                    {
                                        shouldForward = false;
                                    }
                                }
                            }
                            if (shouldForward)
                            {
                                Action<byte, bool> cb = ForwardMouseButton;
                                if (cb != null) cb(btn, down);
                                if (!alsoPassLocal) return new IntPtr(1);
                            }
                            return CallNextHookEx(mouseHook, nCode, wParam, lParam);
                        }
                        if (msg == WM_MOUSEWHEEL || msg == WM_MOUSEHWHEEL)
                        {
                            int delta = (short)((info.mouseData >> 16) & 0xFFFF);
                            Action<int, bool> cb = ForwardMouseWheel;
                            if (cb != null) cb(delta, msg == WM_MOUSEHWHEEL);
                            return new IntPtr(1);
                        }
                    }
                    else if (msg == WM_LBUTTONDOWN || msg == WM_LBUTTONUP)
                    {
                        Action<int, int, bool> act = LocalPhysicalMouseActivity;
                        if (act != null) act(info.pt.x, info.pt.y, physicalLeftDown);
                    }
                }
                catch (Exception) { }
            }
            return CallNextHookEx(mouseHook, nCode, wParam, lParam);
        }

        bool emergencyHotkeyHeld;

        IntPtr OnKeyboardHook(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && running)
            {
                try
                {
                    KBDLLHOOKSTRUCT info = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                    if ((info.flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0)
                        return CallNextHookEx(kbdHook, nCode, wParam, lParam);

                    int msg = wParam.ToInt32();
                    bool down = (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN);
                    ushort vk = (ushort)info.vkCode;
                    ushort scan = (ushort)info.scanCode;
                    bool ext = (info.flags & LLKHF_EXTENDED) != 0;

                    // R3-05-2: 紧急热键松手时复位边沿状态，避免按住自动重复把锁存来回切回解锁
                    if (!down && (vk == VK_F12 || vk == VK_PAUSE))
                        emergencyHotkeyHeld = false;

                    // 全局紧急释放热键：Ctrl+Alt+Shift+F12 或 Ctrl+Alt+Pause（仅上升沿触发一次）
                    if (down && IsCtrlDown() && IsAltDown() &&
                        ((vk == VK_F12 && IsShiftDown()) || vk == VK_PAUSE))
                    {
                        if (!emergencyHotkeyHeld)
                        {
                            emergencyHotkeyHeld = true;
                            Point p;
                            lock (routerLock) p = router.ForceReleaseToLocal(DateTime.UtcNow.Ticks);
                            SetCursorPos(p.X, p.Y);
                            Action cb = EmergencyRelease;
                            if (cb != null) cb();
                        }
                        return new IntPtr(1);
                    }

                    // 全局一键推送/拉回窗口热键：Ctrl+Alt+方向键（与对端方位一致）
                    if (down && IsCtrlDown() && IsAltDown() && !IsShiftDown())
                    {
                        CollabEdge peerEdge;
                        bool remote;
                        lock (routerLock) { peerEdge = router.PeerEdge; remote = router.RemoteActive; }
                        if (!remote && MatchesEdgeKey(vk, peerEdge))
                        {
                            Action cb = PushWindowHotkey;
                            if (cb != null) cb();
                            return new IntPtr(1);
                        }
                    }

                    bool isRemote;
                    lock (routerLock) isRemote = router.RemoteActive;
                    if (isRemote)
                    {
                        // CA-09: 切入远端前在本机已按下的修饰键，抬起时放行给本机避免本机键位永久卡死
                        bool shouldForward = true;
                        lock (routerLock)
                        {
                            if (down) remoteForwardedKeys[vk] = ext;
                            else if (!remoteForwardedKeys.Remove(vk)) shouldForward = false;
                        }
                        if (shouldForward)
                        {
                            Action<ushort, ushort, bool, bool> cb = ForwardKey;
                            if (cb != null) cb(vk, scan, down, ext);
                            return new IntPtr(1);
                        }
                        return CallNextHookEx(kbdHook, nCode, wParam, lParam);
                    }
                }
                catch (Exception) { }
            }
            return CallNextHookEx(kbdHook, nCode, wParam, lParam);
        }

        /// <summary>切回本机或断开时向对端补发所有已转发但未松开的按键/鼠标键抬起帧（CA-09）。</summary>
        public void ReleaseAllRemoteForwarded()
        {
            List<KeyValuePair<ushort, bool>> keys;
            List<byte> btns;
            lock (routerLock)
            {
                keys = new List<KeyValuePair<ushort, bool>>(remoteForwardedKeys);
                btns = new List<byte>(remoteForwardedButtons);
                remoteForwardedKeys.Clear();
                remoteForwardedButtons.Clear();
                carriedLeftAcross = false;
            }
            Action<byte, bool> bcb = ForwardMouseButton;
            if (bcb != null)
            {
                for (int i = 0; i < btns.Count; i++) bcb(btns[i], false);
            }
            Action<ushort, ushort, bool, bool> kcb = ForwardKey;
            if (kcb != null)
            {
                for (int i = 0; i < keys.Count; i++) kcb(keys[i].Key, 0, false, keys[i].Value);
            }
        }

        static bool MatchesEdgeKey(ushort vk, CollabEdge edge)
        {
            if (edge == CollabEdge.Right && vk == VK_RIGHT) return true;
            if (edge == CollabEdge.Left && vk == VK_LEFT) return true;
            if (edge == CollabEdge.Top && vk == VK_UP) return true;
            if (edge == CollabEdge.Bottom && vk == VK_DOWN) return true;
            return false;
        }

        static bool IsCtrlDown()
        {
            return (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0
                || (GetAsyncKeyState(VK_LCONTROL) & 0x8000) != 0
                || (GetAsyncKeyState(VK_RCONTROL) & 0x8000) != 0;
        }

        static bool IsAltDown()
        {
            return (GetAsyncKeyState(VK_MENU) & 0x8000) != 0
                || (GetAsyncKeyState(VK_LMENU) & 0x8000) != 0
                || (GetAsyncKeyState(VK_RMENU) & 0x8000) != 0;
        }

        static bool IsShiftDown()
        {
            return (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0
                || (GetAsyncKeyState(VK_LSHIFT) & 0x8000) != 0
                || (GetAsyncKeyState(VK_RSHIFT) & 0x8000) != 0;
        }

        public void PositionCursor(Point p)
        {
            try { SetCursorPos(p.X, p.Y); } catch (Exception) { }
        }

        public void Stop()
        {
            running = false;
            uint tid = hookThreadId;
            if (tid != 0)
            {
                try { PostThreadMessageW(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero); } catch (Exception) { }
            }
            Thread t = hookThread;
            if (t != null && t.IsAlive)
            {
                try { t.Join(1000); } catch (Exception) { }
            }
            hookThread = null;
            hookThreadId = 0;
        }

        public void Dispose()
        {
            Stop();
            try { started.Dispose(); } catch (Exception) { }
        }
    }
}
