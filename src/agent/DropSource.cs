using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace NewLanVnc
{
    /// <summary>
    /// 自实现 IDropSource：Control.DoDragDrop 用的是私有 DropSource，无法从外部取消；
    /// 目标弹确认框时会把 UI 线程永久卡在拖放循环里。这里在 QueryContinueDrag 里
    /// 按超时/取消返回 DRAGDROP_S_CANCEL，让 ole32 的拖放循环真正退出。
    /// </summary>
    [ComImport]
    [Guid("00000121-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDropSource
    {
        // 必须显式按 Win32 BOOL(4 字节) 编组：C# bool 默认是 VARIANT_BOOL(2 字节)，
        // 参数错位会让 ole32 报 0x00000005 "Unexpected parameters"。
        [PreserveSig]
        int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool fEscapePressed, uint grfKeyState);
        [PreserveSig]
        int GiveFeedback(uint dwEffect);
    }

    [ComVisible(true)]
    internal sealed class TimeoutDropSource : IDropSource
    {
        public const int S_OK = 0;
        public const int DRAGDROP_S_DROP = 0x00040100;
        public const int DRAGDROP_S_CANCEL = 0x00040101;
        public const int DRAGDROP_S_USEDEFAULTCURSORS = 0x00040102;

        readonly DateTime started = DateTime.Now;
        readonly int timeoutMs;

        public bool Cancelled { get; private set; }
        public string CancelReason { get; private set; }

        public TimeoutDropSource(int timeoutMs)
        {
            this.timeoutMs = timeoutMs;
        }

        public int QueryContinueDrag(bool escape, uint keys)
        {
            if (escape)
            {
                Cancelled = true;
                CancelReason = "用户按 Esc 取消了拖放";
                return DRAGDROP_S_CANCEL;
            }
            if ((DateTime.Now - started).TotalMilliseconds > timeoutMs)
            {
                Cancelled = true;
                CancelReason = "拖放超时（" + (timeoutMs / 1000) + " 秒）";
                return DRAGDROP_S_CANCEL;
            }
            // OLE asks the source, not the target, when to commit a drop.
            return (keys & 1u) == 0 ? DRAGDROP_S_DROP : S_OK;
        }

        public int GiveFeedback(uint effect)
        {
            return DRAGDROP_S_USEDEFAULTCURSORS;
        }
    }

    internal static class OleDrag
    {
        // 用原始接口指针调用：托管 object + [MarshalAs(Interface)] 会由 CLR 猜接口，
        // WinForms DataObject 的 COM 接口是显式实现的，猜错就会报 0x00000005。
        [DllImport("ole32.dll", ExactSpelling = true, PreserveSig = true)]
        static extern int DoDragDrop(IntPtr dataObject, IntPtr dropSource,
            uint allowedEffects, out uint effect);

        public const uint DROPEFFECT_COPY = 1;

        [DllImport("user32.dll")]
        static extern IntPtr WindowFromPoint(Point p);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);

        /// <summary>
        /// 落点是否在桌面（Progman/WorkerW/桌面图标层）。
        /// 桌面直接复制文件比模拟 OLE 拖放可靠得多。
        /// </summary>
        public static bool IsDesktopAt(int x, int y)
        {
            try
            {
                IntPtr h = WindowFromPoint(new Point(x, y));
                if (h == IntPtr.Zero) return false;
                System.Text.StringBuilder sb = new System.Text.StringBuilder(256);
                GetClassName(h, sb, sb.Capacity);
                string cls = sb.ToString();
                return cls == "Progman" || cls == "WorkerW" ||
                       cls == "SHELLDLL_DefView" || cls == "SysListView32";
            }
            catch (Exception) { return false; }
        }

        const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        const uint MOUSEEVENTF_LEFTUP = 0x0004;

        [DllImport("user32.dll")]
        static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);

        /// <summary>
        /// 程序化拖放必须让系统认为左键是按下的：否则很多目标（桌面/资源管理器）
        /// 不会触发 Drop，DoDragDrop 会一直等到超时。
        /// </summary>
        public static void MouseDown() { mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero); }
        public static void MouseUp() { mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero); }

        const uint MOUSEEVENTF_MOVE = 0x0001;

        /// <summary>相对移动 1px：OLE 拖放要靠 mousemove 才会进入目标窗口。</summary>
        public static void MouseMoveBy(int dx, int dy)
        {
            mouse_event(MOUSEEVENTF_MOVE, (uint)dx, (uint)dy, 0, UIntPtr.Zero);
        }

        const byte VK_ESCAPE = 0x1B;
        const uint KEYEVENTF_KEYUP = 0x0002;

        [DllImport("user32.dll")]
        static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);

        /// <summary>从外部给拖放循环发一次 Esc：目标弹确认框时靠它取消。</summary>
        public static void Escape()
        {
            keybd_event(VK_ESCAPE, 0, 0, UIntPtr.Zero);
            keybd_event(VK_ESCAPE, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        }

        public static bool Copied(int hr, uint effect)
        {
            return hr == TimeoutDropSource.DRAGDROP_S_DROP && (effect & DROPEFFECT_COPY) != 0;
        }

        /// <summary>保留 OLE 的原始 HRESULT 和目标选择的 effect。</summary>
        public static int Do(System.Windows.Forms.DataObject data, TimeoutDropSource source, out uint effect)
        {
            IntPtr pData = IntPtr.Zero;
            IntPtr pSrc = IntPtr.Zero;
            try
            {
                pData = Marshal.GetComInterfaceForObject(data,
                    typeof(System.Runtime.InteropServices.ComTypes.IDataObject));
                pSrc = Marshal.GetComInterfaceForObject(source, typeof(IDropSource));
                return DoDragDrop(pData, pSrc, DROPEFFECT_COPY, out effect);
            }
            finally
            {
                if (pData != IntPtr.Zero) Marshal.Release(pData);
                if (pSrc != IntPtr.Zero) Marshal.Release(pSrc);
            }
        }
    }
}
