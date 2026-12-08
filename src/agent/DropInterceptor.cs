using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows.Forms;

namespace NewLanVnc
{
    /// <summary>
    /// 远端透明 IDropTarget：在光标处铺一个 2x2 的透明置顶窗并注册 OLE 拖放目标，
    /// 只用来"偷看"资源管理器正在拖哪些文件（CF_HDROP），从不真正放下，
    /// 所以远端文件不会被移动/删除。
    /// </summary>
    internal sealed class DropInterceptor : Form, IDropTarget
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct POINTL
        {
            public int x;
            public int y;
        }

        public const int CF_HDROP = 15;
        public const uint DROPEFFECT_NONE = 0;

        [DllImport("ole32.dll")]
        static extern int RegisterDragDrop(IntPtr hwnd, IDropTarget target);

        [DllImport("ole32.dll")]
        static extern int RevokeDragDrop(IntPtr hwnd);

        [DllImport("ole32.dll")]
        static extern void ReleaseStgMedium(ref STGMEDIUM medium);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern uint DragQueryFile(IntPtr hDrop, uint index, System.Text.StringBuilder file, uint length);

        // 必须 Unicode：与上一个重载一致，否则中文长路径会被 ANSI 转换截断
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern uint DragQueryFile(IntPtr hDrop, uint index, IntPtr file, uint length);

        readonly List<string> captured = new List<string>();
        readonly object lk = new object();
        readonly System.Threading.ManualResetEventSlim entered =
            new System.Threading.ManualResetEventSlim(false);

        /// <summary>等 DragEnter 触发：有文件拖进来会立刻返回，不用固定 Sleep(350)。</summary>
        public bool WaitEntered(int ms)
        {
            return entered.Wait(ms);
        }

        public DropInterceptor()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(2, 2);
            Opacity = 0.01;          // 不能用 0：0 时窗口不参与命中测试
            BackColor = Color.Black;
        }

        public string[] Captured
        {
            get { lock (lk) return captured.ToArray(); }
        }

        public void Reset()
        {
            lock (lk) captured.Clear();
        }

        // 不能激活：远端正在 OLE 拖放时激活别的窗会取消拖放
        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000;   // WS_EX_NOACTIVATE
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { RegisterDragDrop(Handle, this); } catch (Exception) { }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            try { RevokeDragDrop(Handle); } catch (Exception) { }
            base.OnHandleDestroyed(e);
        }

        // 显式实现接口，避免与 Control.DragEnter/DragOver/DragLeave 同名冲突
        int IDropTarget.DragEnter(IntPtr dataObj, uint keyState, POINTL pt, ref uint effect)
        {
            // 关键：返回 NONE，源端不会执行 Drop，文件保持原位
            effect = DROPEFFECT_NONE;
            try
            {
                System.Runtime.InteropServices.ComTypes.IDataObject obj =
                    (System.Runtime.InteropServices.ComTypes.IDataObject)Marshal.GetObjectForIUnknown(dataObj);
                FORMATETC fmt = new FORMATETC();
                fmt.cfFormat = CF_HDROP;
                fmt.dwAspect = DVASPECT.DVASPECT_CONTENT;
                fmt.lindex = -1;
                fmt.tymed = TYMED.TYMED_HGLOBAL;
                STGMEDIUM stg;
                try { obj.GetData(ref fmt, out stg); }
                // 同样不要 Release(dataObj)：借用的指针，Release 会过早释放源端对象
                catch (Exception) { return 0; }
                if (stg.unionmember != IntPtr.Zero)
                {
                    IntPtr hDrop = stg.unionmember;
                    uint count = DragQueryFile(hDrop, 0xFFFFFFFF, IntPtr.Zero, 0);
                    for (uint i = 0; i < count; i++)
                    {
                        uint len = DragQueryFile(hDrop, i, IntPtr.Zero, 0);
                        if (len == 0) continue;
                        System.Text.StringBuilder sb = new System.Text.StringBuilder((int)len + 1);
                        if (DragQueryFile(hDrop, i, sb, (uint)sb.Capacity) > 0)
                        {
                            lock (lk) captured.Add(sb.ToString());
                        }
                    }
                    ReleaseStgMedium(ref stg);
                }
                // 唤醒探测方：拿到路径就不用再等
                entered.Set();
                // 不要 Release(dataObj)：这是 OLE 借给我们的指针，
                // GetObjectForIUnknown 生成的 RCW 由 GC 释放，手动 Release 会过早释放源端对象。
            }
            catch (Exception) { }
            return 0;
        }

        int IDropTarget.DragOver(uint keyState, POINTL pt, ref uint effect)
        {
            effect = DROPEFFECT_NONE;
            return 0;
        }

        int IDropTarget.DragLeave()
        {
            return 0;
        }

        int IDropTarget.Drop(IntPtr dataObj, uint keyState, POINTL pt, ref uint effect)
        {
            effect = DROPEFFECT_NONE;
            return 0;
        }

        /// <summary>
        /// 在屏幕坐标 (x,y) 处铺开拦截窗，等 OLE 回调；超时返回空数组。
        /// 调用方负责 Close。
        /// </summary>
        public static DropInterceptor Open(int x, int y)
        {
            DropInterceptor f = new DropInterceptor();
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new Point(x, y);
            f.Show();
            // 微移 1px，触发目标窗口重新做 DragEnter 命中测试
            Cursor.Position = new Point(x + 1, y);
            Cursor.Position = new Point(x, y);
            return f;
        }
    }

    [ComImport]
    [Guid("00000122-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDropTarget
    {
        // 必须 PreserveSig：4 个方法都直接返回 HRESULT，
        // 缺了它 CLR 会按"抛异常 + retval"约定解释，栈/返回值都可能错位。
        [PreserveSig]
        int DragEnter(IntPtr dataObj, uint keyState, DropInterceptor.POINTL pt, ref uint effect);
        [PreserveSig]
        int DragOver(uint keyState, DropInterceptor.POINTL pt, ref uint effect);
        [PreserveSig]
        int DragLeave();
        [PreserveSig]
        int Drop(IntPtr dataObj, uint keyState, DropInterceptor.POINTL pt, ref uint effect);
    }
}
