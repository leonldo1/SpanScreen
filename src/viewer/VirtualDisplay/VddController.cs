using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace NewLanVncViewer
{
    /// <summary>
    /// 内置 VDD 的检测、命名管道控制和显示模式调整。
    /// 注意：VDD 源码会把 SETDISPLAYCOUNT 0 夹成 1，不能用它清屏；
    /// 退出/崩溃清理必须禁用或移除虚拟显示设备。
    /// </summary>
    internal static class VddController
    {
        public const string PipeName = "MTTVirtualDisplayPipe";
        static Guid DisplayClassGuid =
            new Guid("4D36E968-E325-11CE-BFC1-08002BE10318");

        const uint DIGCF_PRESENT = 0x00000002;
        const uint SPDRP_HARDWAREID = 0x00000001;

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVINFO_DATA
        {
            public int cbSize;
            public Guid ClassGuid;
            public int DevInst;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator,
            IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex,
            ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiGetDeviceRegistryProperty(IntPtr deviceInfoSet,
            ref SP_DEVINFO_DATA deviceInfoData, uint property, out uint propertyRegDataType,
            byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        public static bool IsDevicePresent()
        {
            IntPtr set = SetupDiGetClassDevs(ref DisplayClassGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT);
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return false;
            try
            {
                SP_DEVINFO_DATA data = new SP_DEVINFO_DATA();
                data.cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
                {
                    string[] ids = ReadHardwareIds(set, ref data);
                    foreach (string id in ids)
                        if (id.Equals(VddPackage.HardwareId, StringComparison.OrdinalIgnoreCase) ||
                            id.StartsWith(VddPackage.HardwareId + "\\", StringComparison.OrdinalIgnoreCase))
                            return true;
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return false;
        }

        static string[] ReadHardwareIds(IntPtr set, ref SP_DEVINFO_DATA data)
        {
            uint type, need;
            byte[] buf = new byte[1024];
            if (!SetupDiGetDeviceRegistryProperty(set, ref data, SPDRP_HARDWAREID, out type,
                buf, (uint)buf.Length, out need))
                return new string[0];
            string text = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(need, (uint)buf.Length));
            return text.Split(new char[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        }

        public static bool Ping()
        {
            try
            {
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(".",
                    PipeName, PipeDirection.InOut))
                {
                    pipe.Connect(1500);
                    byte[] cmd = Encoding.Unicode.GetBytes("PING");
                    pipe.Write(cmd, 0, cmd.Length);
                    pipe.Flush();
                    byte[] reply = new byte[64];
                    int n = pipe.Read(reply, 0, reply.Length);
                    string text = n > 0 ? Encoding.Unicode.GetString(reply, 0, n).TrimEnd('\0') : "";
                    return text.StartsWith("PONG", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception) { return false; }
        }

        /// <summary>仅用于诊断/开一块屏；0 会被驱动夹成 1，不能当清屏命令。</summary>
        public static bool SendDisplayCount(int count)
        {
            try
            {
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(".",
                    PipeName, PipeDirection.InOut))
                {
                    pipe.Connect(1500);
                    byte[] cmd = Encoding.Unicode.GetBytes("SETDISPLAYCOUNT " + count);
                    pipe.Write(cmd, 0, cmd.Length);
                    pipe.Flush();
                    return true;
                }
            }
            catch (Exception) { return false; }
        }

        public static string[] GetScreens()
        {
            List<string> list = new List<string>();
            foreach (Screen s in Screen.AllScreens)
                list.Add(string.Format("{0} primary={1} {2}", s.DeviceName, s.Primary, s.Bounds));
            return list.ToArray();
        }

        public struct DisplayDevice
        {
            public string Name;
            public string String;
            public string Id;
            public int StateFlags;
            public bool Attached { get { return (StateFlags & 1) != 0; } }
        }

        public static DisplayDevice[] EnumDisplays()
        {
            List<DisplayDevice> list = new List<DisplayDevice>();
            for (uint i = 0; ; i++)
            {
                DISPLAY_DEVICE dd = new DISPLAY_DEVICE();
                dd.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
                if (!EnumDisplayDevices(null, i, ref dd, 0)) break;
                DisplayDevice d = new DisplayDevice();
                d.Name = dd.DeviceName;
                d.String = dd.DeviceString;
                d.Id = dd.DeviceID;
                d.StateFlags = dd.StateFlags;
                list.Add(d);
            }
            return list.ToArray();
        }

        /// <summary>精确匹配内置 MttVDD 虚拟显示设备，避免泛化匹配 "virtual display" 误伤 Parsec/Sunshine/Spacedesk（DN-08）。</summary>
        internal static bool IsMttVddDevice(string name, string desc, string id)
        {
            string all = ((name ?? "") + "|" + (desc ?? "") + "|" + (id ?? "")).ToLowerInvariant();
            return all.Contains("mttvdd") || all.Contains("mtt1337") || all.Contains("vdd by mtt");
        }

        public static DisplayDevice? FindVddDevice()
        {
            DisplayDevice? fallback = null;
            foreach (DisplayDevice d in EnumDisplays())
            {
                if (!IsMttVddDevice(d.Name, d.String, d.Id)) continue;
                if (d.Attached) return d;       // 优先当前真正挂载的那一个，避免旧实例抢先
                if (fallback == null) fallback = d;
            }
            return fallback;
        }

        public static DisplayDevice? FindVddDisplay()
        {
            foreach (DisplayDevice d in EnumDisplays())
            {
                if (!d.Attached) continue;
                if (IsMttVddDevice(d.Name, d.String, d.Id))
                    return d;
            }
            return null;
        }

        public static System.Drawing.Rectangle? GetVddBounds()
        {
            DisplayDevice? d = FindVddDisplay();
            if (d == null) return null;
            // Screen.AllScreens 在显示变更后可能仍返回缓存的旧模式（实测 Place 后
            // 仍读到 800×600）；EnumDisplaySettings 直接读当前 DEVMODE，实时准确。
            DEVMODE dm = new DEVMODE();
            dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            if (EnumDisplaySettings(d.Value.Name, ENUM_CURRENT_SETTINGS, ref dm) &&
                dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0)
                return new System.Drawing.Rectangle(dm.dmPositionX, dm.dmPositionY,
                    dm.dmPelsWidth, dm.dmPelsHeight);
            foreach (Screen s in Screen.AllScreens)
            {
                if (string.Equals(s.DeviceName, d.Value.Name, StringComparison.OrdinalIgnoreCase))
                    return s.Bounds;
            }
            return null;
        }

        /// <summary>返回 VDD 显示器的有效 DPI（96/120/144/192…）；失败返回 0。</summary>
        public static int GetVddDpi()
        {
            // 扩展流程跑在后台线程；该线程的 DPI 上下文可能是 system-aware，
            // GetDpiForMonitor 会把 200% 的 VDD 虚拟化成 96。显式切到 PerMonitorV2
            // 再查，才能看到真实的 192dpi。
            IntPtr old = IntPtr.Zero;
            try { old = SetThreadDpiAwarenessContext(new IntPtr(-4)); }
            catch (Exception) { }
            try
            {
                System.Drawing.Rectangle? b = GetVddBounds();
                if (b == null) return 0;
                POINT pt = new POINT();
                pt.X = b.Value.Left + b.Value.Width / 2;
                pt.Y = b.Value.Top + b.Value.Height / 2;
                IntPtr mon = MonitorFromPoint(pt, 2); // MONITOR_DEFAULTTONEAREST
                if (mon == IntPtr.Zero) return 0;
                uint dx, dy;
                if (GetDpiForMonitor(mon, 0, out dx, out dy) != 0) return 0;
                return (int)dx;
            }
            catch (Exception) { return 0; }
            finally
            {
                if (old != IntPtr.Zero)
                {
                    try { SetThreadDpiAwarenessContext(old); } catch (Exception) { }
                }
            }
        }

        /// <summary>
        /// 在目标分辨率下把 VDD 设到指定 DPI：必须先排到支持该缩放的分辨率，
        /// 再 SET_DPI_SCALE；若 VDD 异步回到 800×600，最多重试 3 次。
        /// </summary>
        public static bool PrepareNativeDpi(int width, int height, int dpiPercent,
            out int resultPercent)
        {
            resultPercent = 0;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                bool placed = PlaceRightOfPrimary(width, height);
                System.Threading.Thread.Sleep(250);
                bool set = DisplayConfigApi.SetVddDpiPercent(dpiPercent);
                System.Threading.Thread.Sleep(300);
                int dpi = GetVddDpi();
                int pct = dpi > 0 ? (int)Math.Round(dpi * 100.0 / 96.0) : 0;
                resultPercent = pct;
                System.Drawing.Rectangle? b = GetVddBounds();
                bool sizeOk = b != null && b.Value.Width == width && b.Value.Height == height;
                Log.Write(string.Format(
                    "extension dpi attempt={0} placed={1} set={2} pct={3} size={4}x{5}",
                    attempt, placed, set, pct,
                    b != null ? b.Value.Width : 0, b != null ? b.Value.Height : 0));
                if (sizeOk && Math.Abs(pct - dpiPercent) <= 30) return true;
                System.Threading.Thread.Sleep(150);
            }
            return false;
        }

        /// <summary>
        /// 转成 RFB 桌面坐标：Windows 的虚拟屏可能从负坐标开始（左侧有副屏），
        /// 而 TightVNC 的 RFB 视口原点在最左侧/最上方，必须减去 VirtualScreen.Left/Top。
        /// </summary>
        public static System.Drawing.Rectangle? GetVddRfbBounds()
        {
            System.Drawing.Rectangle? b = GetVddBounds();
            if (b == null) return null;
            System.Drawing.Rectangle r = b.Value;
            r.X -= SystemInformation.VirtualScreen.Left;
            r.Y -= SystemInformation.VirtualScreen.Top;
            return r;
        }

        /// <summary>
        /// 若设备节点 ROOT\MTTVDD\0000 已安装但处于被禁用状态（FindVddDevice()==null），
        /// 尝试自动重新启用唤醒（管理员下静默唤醒，非管理员按 allowElevationPrompt 决定是否拉起 UAC）。
        /// </summary>
        public static bool EnsureDeviceEnabledForUse(bool allowElevationPrompt, out string error)
        {
            error = "";
            if (!IsDevicePresent()) return false;
            if (FindVddDevice() != null) return true;

            Log.Write("vdd device present but disabled/detached, attempting reload");
            if (VddInstaller.IsAdmin)
            {
                if (VddInstaller.Reload(out error)) return true;
                return FindVddDevice() != null;
            }
            if (allowElevationPrompt)
            {
                if (VddElevation.Reload(out error)) return true;
                return FindVddDevice() != null;
            }
            error = "虚拟显示设备当前处于禁用状态（请在设备管理器启用 Virtual Display Driver，或以管理员身份重试）";
            return false;
        }

        /// <summary>
        /// 启动/解锁时自动清扫无主的残留 MttVDD 幽灵副屏：
        /// 仅在桌面确实挂载着 MttVDD 且能成功拿到排他租约（证明全机没有任何活跃扩展屏/协同/应用共享会话）
        /// 时才执行分离清屏，绝不误伤正在使用虚拟屏的正常会话。
        /// </summary>
        public static bool CleanupOrphanedDisplay()
        {
            try
            {
                if (FindVddDisplay() == null) return false;
                string busy;
                using (VddLease lease = VddLease.TryAcquire("启动残留清理", out busy))
                {
                    if (lease == null) return false; // 另一会话正合法占用虚拟屏
                    if (FindVddDisplay() == null) return false;
                    bool ok = DisableDisplay();
                    Log.Write("vdd orphan display cleanup ok=" + ok);
                    return ok;
                }
            }
            catch (Exception e)
            {
                Log.Write("vdd orphan cleanup err: " + e.Message);
                return false;
            }
        }

        /// <summary>确保虚拟屏处于启用状态（驱动已安装的前提下），并把指定分辨率排到右侧。</summary>
        public static bool EnsureDisplay(int width, int height, int seconds)
        {
            if (FindVddDisplay() != null) return true;
            // 第一次退出后设备可能还在，只是被 ChangeDisplaySettingsEx 从拓扑里 detach；
            // ChangeDisplaySettingsEx 对 detach 的间接显示返回 -1，先用 CCD 挂回。
            if (FindVddDevice() != null)
            {
                DisplayConfigApi.ReattachVdd();
                if (FindVddDisplay() != null) return true;
                if (PlaceRightOfPrimary(width, height)) return true;
            }
            SendDisplayCount(1);
            DateTime end = DateTime.Now.AddSeconds(Math.Max(2, seconds));
            while (DateTime.Now < end)
            {
                if (FindVddDisplay() != null) return true;
                System.Threading.Thread.Sleep(400);
            }
            return FindVddDevice() != null && PlaceRightOfPrimary(width, height);
        }

        static void TryExtendTopology()
        {
            try
            {
                string exe = System.IO.Path.Combine(Environment.SystemDirectory, "DisplaySwitch.exe");
                if (!System.IO.File.Exists(exe)) return;
                using (NativeProcess p = NativeProcess.Start(exe, "/extend"))
                    p.WaitForExit(5000);
                System.Threading.Thread.Sleep(800);
            }
            catch (Exception e) { Log.Write("display extend: " + e.Message); }
        }

        /// <summary>
        /// 禁用虚拟屏前，把落在 VDD 区域（含最小化窗口的还原位置）的普通窗口迁回主屏。
        /// Windows 不会自动修正已保存的 rcNormalPosition，否则关掉扩展屏后点任务栏
        /// 会把 e-mobile/Electron 等窗口还原到已消失的坐标。
        /// </summary>
        static void MoveWindowsOffVdd()
        {
            try
            {
                System.Drawing.Rectangle? vb = GetVddBounds();
                if (vb == null) return;
                System.Drawing.Rectangle vdd = vb.Value;
                System.Drawing.Rectangle work = Screen.PrimaryScreen.WorkingArea;
                uint self = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
                int moved = 0;
                EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                {
                    try
                    {
                        if (!IsWindowVisible(hWnd)) return true;
                        uint pid;
                        GetWindowThreadProcessId(hWnd, out pid);
                        if (pid == self) return true;
                        if ((GetWindowLong(hWnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0)
                            return true;
                        if (GetWindowTextLength(hWnd) == 0) return true;

                        WINDOWPLACEMENT wp = new WINDOWPLACEMENT();
                        wp.length = (uint)Marshal.SizeOf(typeof(WINDOWPLACEMENT));
                        if (!GetWindowPlacement(hWnd, ref wp)) return true;
                        RECT nr = wp.rcNormalPosition;
                        RECT wr;
                        GetWindowRect(hWnd, out wr);
                        bool onVdd = Intersects(nr, vdd) ||
                            (wp.showCmd != SW_SHOWMINIMIZED && Intersects(wr, vdd));
                        if (!onVdd) return true;

                        int tw = Math.Min(Math.Max(320, nr.Right - nr.Left), work.Width - 160);
                        int th = Math.Min(Math.Max(240, nr.Bottom - nr.Top), work.Height - 160);
                        int tx = work.Left + Math.Max(0, (work.Width - tw) / 2);
                        int ty = work.Top + Math.Max(0, (work.Height - th) / 2);
                        if (wp.showCmd == SW_SHOWMAXIMIZED)
                        {
                            wp.rcNormalPosition = new RECT { Left = work.Left, Top = work.Top,
                                Right = work.Right, Bottom = work.Bottom };
                            SetWindowPlacement(hWnd, ref wp);
                        }
                        else if (wp.showCmd == SW_SHOWMINIMIZED)
                        {
                            wp.rcNormalPosition = new RECT { Left = tx, Top = ty,
                                Right = tx + tw, Bottom = ty + th };
                            SetWindowPlacement(hWnd, ref wp);
                        }
                        else
                        {
                            SetWindowPos(hWnd, IntPtr.Zero, tx, ty, tw, th,
                                SWP_NOZORDER | SWP_NOACTIVATE);
                        }
                        moved++;
                    }
                    catch (Exception) { }
                    return true;
                }, IntPtr.Zero);
                Log.Write("vdd move windows off vdd count=" + moved);
            }
            catch (Exception e) { Log.Write("vdd move windows: " + e.Message); }
        }

        static bool Intersects(RECT r, System.Drawing.Rectangle b)
        {
            return r.Left < b.Right && r.Right > b.Left && r.Top < b.Bottom && r.Bottom > b.Top;
        }

        /// <summary>尽量把 VDD 显示路径关掉（窗口会回到主屏）；必须同时校验提交步返回码与实际拔屏结果（DN-06）。</summary>
        public static bool DisableDisplay()
        {
            DisplayDevice? found = FindVddDisplay();
            if (found == null) return true;
            MoveWindowsOffVdd();
            DEVMODE dm = new DEVMODE();
            dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            dm.dmPositionX = 0;
            dm.dmPositionY = 0;
            dm.dmPelsWidth = 0;
            dm.dmPelsHeight = 0;
            dm.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT;
            int rc = ChangeDisplaySettingsEx(found.Value.Name, ref dm, IntPtr.Zero,
                CDS_UPDATEREGISTRY | CDS_NORESET, IntPtr.Zero);
            int rc2 = -1;
            if (rc == DISP_CHANGE_SUCCESSFUL)
                rc2 = ChangeDisplaySettingsEx(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
            bool detached = false;
            if (rc == DISP_CHANGE_SUCCESSFUL && rc2 == DISP_CHANGE_SUCCESSFUL)
            {
                for (int i = 0; i < 6; i++)
                {
                    if (FindVddDisplay() == null) { detached = true; break; }
                    System.Threading.Thread.Sleep(80);
                }
            }
            Log.Write("vdd disable display " + found.Value.Name + " rc=" + rc + " commit=" + rc2 + " detached=" + detached);
            return detached;
        }

        /// <summary>把 VDD 显示放到主屏右侧，并设置指定物理分辨率（DN-12: 实时读取 EnumDisplaySettings，避免 Screen.AllScreens 陈旧缓存重叠）。</summary>
        public static bool PlaceRightOfPrimary(int width, int height)
        {
            DisplayDevice? found = FindVddDisplay();
            if (found == null) found = FindVddDevice();
            if (found == null) return false;
            int left = 0;
            bool foundAny = false;
            foreach (DisplayDevice d in EnumDisplays())
            {
                if (!d.Attached) continue;
                if (string.Equals(d.Name, found.Value.Name, StringComparison.OrdinalIgnoreCase))
                    continue;
                DEVMODE cur = new DEVMODE();
                cur.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
                if (EnumDisplaySettings(d.Name, ENUM_CURRENT_SETTINGS, ref cur) && cur.dmPelsWidth > 0)
                {
                    int right = cur.dmPositionX + cur.dmPelsWidth;
                    if (!foundAny || right > left) { left = right; foundAny = true; }
                }
            }
            if (!foundAny)
            {
                foreach (Screen s in Screen.AllScreens)
                {
                    if (string.Equals(s.DeviceName, found.Value.Name, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (s.Bounds.Right > left) left = s.Bounds.Right;
                }
            }

            DEVMODE dm = new DEVMODE();
            dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            dm.dmPositionX = left;
            dm.dmPositionY = 0;
            dm.dmPelsWidth = width;
            dm.dmPelsHeight = height;
            dm.dmDisplayFrequency = 60;
            dm.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
            int rc = ChangeDisplaySettingsEx(found.Value.Name, ref dm, IntPtr.Zero,
                CDS_UPDATEREGISTRY, IntPtr.Zero);
            if (rc != DISP_CHANGE_SUCCESSFUL)
            {
                // 被 detach 的 IddCx 显示有时不接受带刷新率的模式，先只提交位置+分辨率。
                dm.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT;
                rc = ChangeDisplaySettingsEx(found.Value.Name, ref dm, IntPtr.Zero,
                    CDS_UPDATEREGISTRY, IntPtr.Zero);
            }
            if (rc != DISP_CHANGE_SUCCESSFUL)
            {
                DisplayConfigApi.ReattachVdd();
                rc = ChangeDisplaySettingsEx(found.Value.Name, ref dm, IntPtr.Zero,
                    CDS_UPDATEREGISTRY, IntPtr.Zero);
            }
            if (rc != DISP_CHANGE_SUCCESSFUL)
            {
                // 新显示器有时默认落在“复制”拓扑；先用系统自带 DisplaySwitch 切扩展，再重试。
                TryExtendTopology();
                rc = ChangeDisplaySettingsEx(found.Value.Name, ref dm, IntPtr.Zero,
                    CDS_UPDATEREGISTRY, IntPtr.Zero);
            }
            if (rc != DISP_CHANGE_SUCCESSFUL)
            {
                // 最后只提交位置，让 Windows 用当前模式挂回桌面，再单独设分辨率。
                dm.dmFields = DM_POSITION;
                rc = ChangeDisplaySettingsEx(found.Value.Name, ref dm, IntPtr.Zero,
                    CDS_UPDATEREGISTRY, IntPtr.Zero);
                if (rc == DISP_CHANGE_SUCCESSFUL)
                {
                    dm.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT;
                    rc = ChangeDisplaySettingsEx(found.Value.Name, ref dm, IntPtr.Zero,
                        CDS_UPDATEREGISTRY, IntPtr.Zero);
                }
            }
            Log.Write(string.Format("vdd place {0} {1}x{2}+{3}+0 rc={4}",
                found.Value.Name, width, height, left, rc));
            if (rc == DISP_CHANGE_SUCCESSFUL) DisplayConfigApi.CaptureVddPath();
            return rc == DISP_CHANGE_SUCCESSFUL;
        }

        // ---- Win32 display API ----

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool EnumDisplayDevices(string device, uint devNum,
            ref DISPLAY_DEVICE displayDevice, uint flags);

        const int ENUM_CURRENT_SETTINGS = -1;
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool EnumDisplaySettings(string deviceName, int modeNum,
            ref DEVMODE devMode);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion;
            public short dmDriverVersion;
            public short dmSize;
            public short dmDriverExtra;
            public int dmFields;
            public int dmPositionX;
            public int dmPositionY;
            public int dmDisplayOrientation;
            public int dmDisplayFixedOutput;
            public short dmColor;
            public short dmDuplex;
            public short dmYResolution;
            public short dmTTOption;
            public short dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel;
            public int dmPelsWidth;
            public int dmPelsHeight;
            public int dmDisplayFlags;
            public int dmDisplayFrequency;
            public int dmICMMethod;
            public int dmICMIntent;
            public int dmMediaType;
            public int dmDitherType;
            public int dmReserved1;
            public int dmReserved2;
            public int dmPanningWidth;
            public int dmPanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int ChangeDisplaySettingsEx(string deviceName, ref DEVMODE devMode,
            IntPtr hwnd, uint flags, IntPtr param);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int ChangeDisplaySettingsEx(string deviceName, IntPtr devMode,
            IntPtr hwnd, uint flags, IntPtr param);

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct WINDOWPLACEMENT
        {
            public uint length, flags, showCmd;
            public POINT ptMinPosition, ptMaxPosition;
            public RECT rcNormalPosition;
        }

        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowTextLength(IntPtr hWnd);
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")]
        static extern int GetWindowLong(IntPtr hWnd, int index);
        [DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")]
        static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT placement);
        [DllImport("user32.dll")]
        static extern bool SetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT placement);
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y,
            int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

        [DllImport("shcore.dll")]
        static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType,
            out uint dpiX, out uint dpiY);

        [DllImport("user32.dll")]
        static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

        const int DM_POSITION = 0x00000020;
        const int DM_PELSWIDTH = 0x00080000;
        const int DM_PELSHEIGHT = 0x00100000;
        const int DM_DISPLAYFREQUENCY = 0x00400000;
        const uint CDS_UPDATEREGISTRY = 0x00000001;
        const uint CDS_NORESET = 0x10000000;
        const int DISP_CHANGE_SUCCESSFUL = 0;
        const int GWL_EXSTYLE = -20;
        const int WS_EX_TOOLWINDOW = 0x80;
        const uint SWP_NOZORDER = 0x0004;
        const uint SWP_NOACTIVATE = 0x0010;
        const uint SW_SHOWMINIMIZED = 2;
        const uint SW_SHOWMAXIMIZED = 3;
    }

    /// <summary>
    /// 跨进程虚拟显示器（ROOT\MTTVDD\0000）排他租约锁（VS-03）：
    /// 基于文件写独占锁（FileShare.Read），天然跨线程安全、跨进程互斥，且进程崩溃时由 Windows 内核自动释放。
    /// 防止扩展屏、多屏协同与 AI 应用共享三模块互拆虚拟显示器或误把隔离窗口踢回物理主屏。
    /// </summary>
    internal sealed class VddLease : IDisposable
    {
        static readonly object ProcessLock = new object();
        static string InProcessOwner;

        readonly FileStream lockStream;
        readonly string ownerName;
        bool released;

        VddLease(FileStream fs, string owner)
        {
            lockStream = fs;
            ownerName = owner;
        }

        static string LeaseFilePath
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "NewLanVNC");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "vdd.lease");
            }
        }

        public static VddLease TryAcquire(string owner, out string busyReason)
        {
            busyReason = null;
            string who = string.IsNullOrEmpty(owner) ? "其他会话" : owner;
            lock (ProcessLock)
            {
                if (!string.IsNullOrEmpty(InProcessOwner))
                {
                    busyReason = "虚拟显示器正被「" + InProcessOwner + "」占用，请先结束该会话后再试";
                    return null;
                }
                try
                {
                    string path = LeaseFilePath;
                    FileStream fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                    try
                    {
                        fs.SetLength(0);
                        byte[] info = Encoding.UTF8.GetBytes(who);
                        fs.Write(info, 0, info.Length);
                        fs.Flush();
                    }
                    catch (Exception) { }
                    InProcessOwner = who;
                    return new VddLease(fs, who);
                }
                catch (IOException)
                {
                    string holder = ReadHolder();
                    busyReason = "虚拟显示器正被「" + (string.IsNullOrEmpty(holder) ? "另一 SpanScreen 会话" : holder) +
                        "」占用，请先结束该会话后再试";
                    return null;
                }
                catch (Exception e)
                {
                    // P2-34: 严禁 fail-open 退化为进程内放行（目录/只读文件/ACL 故障时会导致多进程互拆活跃虚拟屏）
                    busyReason = "无法获取虚拟显示器租约锁文件（已拒绝以防冲突）：" + e.Message;
                    return null;
                }
            }
        }

        static string ReadHolder()
        {
            try
            {
                using (FileStream fs = new FileStream(LeaseFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                    return (sr.ReadToEnd() ?? "").Trim();
            }
            catch (Exception) { return null; }
        }

        public void Dispose()
        {
            lock (ProcessLock)
            {
                if (released) return;
                released = true;
                if (string.Equals(InProcessOwner, ownerName, StringComparison.Ordinal))
                    InProcessOwner = null;
                try { if (lockStream != null) lockStream.Dispose(); } catch (Exception) { }
                try { File.Delete(LeaseFilePath); } catch (Exception) { }
            }
        }
    }

    /// <summary>
    /// 进程级原生媒体管线（NlvDxgiCapture.dll / NlvH264Decoder.dll）排他锁与全局序列化锁（CA-07 / DN-01）：
    /// 两份 C++ DLL 在重编前均为模块全局状态，所有 C# 调用方必须先获取槽位并在同一静态锁内调用 P/Invoke，
    /// 彻底消除单进程下扩展屏 / 多屏协同 / 应用共享并发互踩导致的原生 UAF 闪退。
    /// </summary>
    internal static class NativeMediaLock
    {
        public static readonly object CaptureCallLock = new object();
        public static readonly object DecoderCallLock = new object();

        static readonly object SlotLock = new object();
        static string captureOwner;
        static string decoderOwner;

        public static bool IsDecoderBusy
        {
            get { lock (SlotLock) return decoderOwner != null; }
        }

        public sealed class Slot : IDisposable
        {
            readonly bool isCapture;
            readonly string owner;
            bool released;
            internal Slot(bool capture, string who) { isCapture = capture; owner = who; }
            public void Dispose()
            {
                lock (SlotLock)
                {
                    if (released) return;
                    released = true;
                    if (isCapture)
                    {
                        if (string.Equals(captureOwner, owner, StringComparison.Ordinal)) captureOwner = null;
                    }
                    else
                    {
                        if (string.Equals(decoderOwner, owner, StringComparison.Ordinal)) decoderOwner = null;
                    }
                }
            }
        }

        public static Slot TryAcquireCapture(string owner, out string busyOwner)
        {
            busyOwner = null;
            lock (SlotLock)
            {
                if (captureOwner != null) { busyOwner = captureOwner; return null; }
                captureOwner = owner ?? "capture";
                return new Slot(true, captureOwner);
            }
        }

        public static Slot TryAcquireDecoder(string owner, out string busyOwner)
        {
            busyOwner = null;
            lock (SlotLock)
            {
                if (decoderOwner != null) { busyOwner = decoderOwner; return null; }
                decoderOwner = owner ?? "decoder";
                return new Slot(false, decoderOwner);
            }
        }
    }
}
