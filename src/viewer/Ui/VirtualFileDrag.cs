using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using ComTypes = System.Runtime.InteropServices.ComTypes;

namespace NewLanVncViewer
{
    /// <summary>
    /// 延迟渲染的虚拟文件 IDataObject：
    /// - FileGroupDescriptorW 提供文件清单（只含名字和大小）；
    /// - FileContents 按 lindex 返回一个 IStream，目标读多少才向被控端要多少。
    /// 这样"松手即落"，不必先把整个文件下载完。
    /// </summary>
    [ComVisible(true)]
    internal sealed class VirtualFileDataObject : ComTypes.IDataObject, IAsyncOperation
    {
        bool asyncMode;

        /// <summary>Shell 询问是否支持异步：是的话它会在后台线程读流，不卡资源管理器 UI。</summary>
        public void SetAsyncMode(bool fDoOpAsync) { asyncMode = fDoOpAsync; }
        public void GetAsyncMode(out bool pfIsOpAsync) { pfIsOpAsync = asyncMode; }

        const uint FD_ATTRIBUTES = 0x4;
        const uint FD_FILESIZE = 0x40;
        const uint FD_UNICODE = 0x8000000;
        const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        const uint GMEM_MOVEABLE = 0x0002;
        const int DATA_E_FORMATETC = unchecked((int)0x80040064);
        const int OLE_E_ADVISENOTSUPPORTED = unchecked((int)0x80040003);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct FILEDESCRIPTORW
        {
            public uint dwFlags;
            public Guid clsid;
            public int sizelX, sizelY, pointlX, pointlY;
            public uint dwFileAttributes;
            public ComTypes.FILETIME ftCreationTime, ftLastAccessTime, ftLastWriteTime;
            public uint nFileSizeHigh, nFileSizeLow;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string cFileName;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern uint RegisterClipboardFormat(string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr GlobalLock(IntPtr mem);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GlobalUnlock(IntPtr mem);

        readonly string[] paths;    // 远端完整路径（读数据用）
        readonly string[] names;    // 显示名/相对路径（描述符用）
        readonly long[] sizes;
        readonly bool[] dirs;
        readonly Func<string, long, int, byte[]> readBlock;
        readonly short fmtDescriptor;
        readonly short fmtContents;

        public VirtualFileDataObject(string[] paths, string[] names, long[] sizes, bool[] dirs,
            Func<string, long, int, byte[]> readBlock)
        {
            this.paths = paths ?? new string[0];
            this.names = names ?? new string[0];
            this.sizes = sizes ?? new long[0];
            this.dirs = dirs ?? new bool[0];
            this.readBlock = readBlock;
            fmtDescriptor = (short)RegisterClipboardFormat("FileGroupDescriptorW");
            fmtContents = (short)RegisterClipboardFormat("FileContents");
        }

        public void GetData(ref ComTypes.FORMATETC format, out ComTypes.STGMEDIUM medium)
        {
            medium = new ComTypes.STGMEDIUM();
            if (format.cfFormat == fmtDescriptor)
            {
                medium = BuildDescriptor();
                return;
            }
            if (format.cfFormat == fmtContents && format.lindex >= 0 && format.lindex < paths.Length)
            {
                // 目录没有内容流：资源管理器对目录项不会读 FileContents，这里显式拒绝更安全
                if (dirs.Length > format.lindex && dirs[format.lindex])
                    throw new COMException("directory", DATA_E_FORMATETC);
                long sz = sizes.Length > format.lindex ? sizes[format.lindex] : 0;
                DragFileStream s = new DragFileStream(paths[format.lindex], sz, readBlock);
                medium.tymed = ComTypes.TYMED.TYMED_ISTREAM;
                medium.unionmember = Marshal.GetComInterfaceForObject(s, typeof(ComTypes.IStream));
                medium.pUnkForRelease = null;
                return;
            }
            throw new COMException("format not supported", DATA_E_FORMATETC);
        }

        ComTypes.STGMEDIUM BuildDescriptor()
        {
            int n = paths.Length;
            int size = Marshal.SizeOf(typeof(FILEDESCRIPTORW));
            IntPtr h = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(4 + n * size));
            if (h == IntPtr.Zero) throw new OutOfMemoryException();
            IntPtr p = GlobalLock(h);
            Marshal.WriteInt32(p, n);
            for (int i = 0; i < n; i++)
            {
                FILEDESCRIPTORW fd = new FILEDESCRIPTORW();
                bool isDir = dirs.Length > i && dirs[i];
                fd.dwFlags = FD_ATTRIBUTES | FD_FILESIZE | FD_UNICODE;
                // 目录必须带 FILE_ATTRIBUTE_DIRECTORY，否则资源管理器会当 0 字节文件
                fd.dwFileAttributes = isDir ? 0x10u : FILE_ATTRIBUTE_NORMAL;
                long len = isDir ? 0 : (sizes.Length > i ? sizes[i] : 0);
                fd.nFileSizeHigh = (uint)(len >> 32);
                fd.nFileSizeLow = (uint)len;
                // 显示名用远端给的相对路径（子目录以 \ 分隔），资源管理器据此重建目录树
                string name = names.Length > i && !string.IsNullOrEmpty(names[i])
                    ? names[i] : (paths[i] ?? "file");
                if (name.Length > 259) name = name.Substring(0, 259);
                fd.cFileName = name;
                Marshal.StructureToPtr(fd, (IntPtr)((long)p + 4 + i * size), false);
            }
            GlobalUnlock(h);
            ComTypes.STGMEDIUM stg = new ComTypes.STGMEDIUM();
            stg.tymed = ComTypes.TYMED.TYMED_HGLOBAL;
            stg.unionmember = h;
            stg.pUnkForRelease = null;
            return stg;
        }

        public void GetDataHere(ref ComTypes.FORMATETC format, ref ComTypes.STGMEDIUM medium)
        {
            throw new COMException("not supported", DATA_E_FORMATETC);
        }

        public int QueryGetData(ref ComTypes.FORMATETC format)
        {
            if (format.cfFormat == fmtDescriptor && format.tymed == ComTypes.TYMED.TYMED_HGLOBAL) return 0;
            if (format.cfFormat == fmtContents && format.lindex >= 0 && format.lindex < paths.Length) return 0;
            return DATA_E_FORMATETC;
        }

        public int GetCanonicalFormatEtc(ref ComTypes.FORMATETC formatIn, out ComTypes.FORMATETC formatOut)
        {
            formatOut = formatIn;
            return 1;   // DATA_S_SAMEFORMATETC
        }

        public ComTypes.IEnumFORMATETC EnumFormatEtc(ComTypes.DATADIR direction)
        {
            if (direction != ComTypes.DATADIR.DATADIR_GET) throw new COMException("only GET", DATA_E_FORMATETC);
            ComTypes.FORMATETC d = new ComTypes.FORMATETC();
            d.cfFormat = fmtDescriptor;
            d.dwAspect = ComTypes.DVASPECT.DVASPECT_CONTENT;
            d.lindex = -1;
            d.tymed = ComTypes.TYMED.TYMED_HGLOBAL;
            ComTypes.FORMATETC c = new ComTypes.FORMATETC();
            c.cfFormat = fmtContents;
            c.dwAspect = ComTypes.DVASPECT.DVASPECT_CONTENT;
            c.lindex = -1;
            c.tymed = ComTypes.TYMED.TYMED_ISTREAM;
            return new FormatEnum(new ComTypes.FORMATETC[] { d, c });
        }

        public int DAdvise(ref ComTypes.FORMATETC pFormatetc, ComTypes.ADVF advf,
            ComTypes.IAdviseSink adviseSink, out int connection)
        {
            connection = 0;
            return OLE_E_ADVISENOTSUPPORTED;
        }

        public void DUnadvise(int connection) { throw new COMException("not supported", OLE_E_ADVISENOTSUPPORTED); }

        public int EnumDAdvise(out ComTypes.IEnumSTATDATA enumAdvise)
        {
            enumAdvise = null;
            return OLE_E_ADVISENOTSUPPORTED;
        }

        public void SetData(ref ComTypes.FORMATETC formatIn, ref ComTypes.STGMEDIUM medium, bool release) { }
    }

    /// <summary>FORMATETC 枚举器，资源管理器会问"你支持哪些格式"。</summary>
    internal sealed class FormatEnum : ComTypes.IEnumFORMATETC
    {
        readonly ComTypes.FORMATETC[] items;
        int index;

        public FormatEnum(ComTypes.FORMATETC[] items)
        {
            this.items = items ?? new ComTypes.FORMATETC[0];
        }

        public int Next(int celt, ComTypes.FORMATETC[] rgelt, int[] pceltFetched)
        {
            int n = 0;
            while (n < celt && index < items.Length)
            {
                rgelt[n] = items[index];
                n++;
                index++;
            }
            if (pceltFetched != null && pceltFetched.Length > 0) pceltFetched[0] = n;
            return n == celt ? 0 : 1;   // S_FALSE
        }

        public int Skip(int celt) { index = Math.Min(items.Length, index + celt); return 0; }
        public int Reset() { index = 0; return 0; }
        public void Clone(out ComTypes.IEnumFORMATETC newEnum)
        {
            FormatEnum e = new FormatEnum(items);
            e.index = index;
            newEnum = e;
        }
    }

    /// <summary>按需向被控端要数据的只读流。</summary>
    internal sealed class DragFileStream : ComTypes.IStream
    {
        readonly string path;
        readonly long size;
        readonly Func<string, long, int, byte[]> readBlock;
        long position;

        public DragFileStream(string path, long size, Func<string, long, int, byte[]> readBlock)
        {
            this.path = path;
            this.size = size;
            this.readBlock = readBlock;
        }

        // ComTypes.IStream 的方法返回 void：错误用 COMException 抛，不能返回 HRESULT
        public void Read(byte[] pv, int cb, IntPtr pcbRead)
        {
            if (pv == null || cb <= 0)
            {
                if (pcbRead != IntPtr.Zero) Marshal.WriteInt32(pcbRead, 0);
                return;
            }
            // Shell 异步读时可能一次要几百 KB~1MB；被控端单次上限 256KB，这里必须分块拼
            const int MaxChunk = 256 * 1024;
            int total = 0;
            while (total < cb)
            {
                int want = Math.Min(MaxChunk, cb - total);
                byte[] data;
                try { data = readBlock(path, position, want); }
                catch (Exception)
                {
                    // 不能静默返回 0 字节：目标会当 EOF，得到半截文件还不报错
                    throw new COMException("远端读取失败", unchecked((int)0x8003001E));   // STG_E_READFAULT
                }
                if (data == null) throw new COMException("远端读取失败", unchecked((int)0x8003001E));
                if (data.Length == 0) break;                     // 文件尾
                int n = Math.Min(cb - total, data.Length);
                Buffer.BlockCopy(data, 0, pv, total, n);
                total += n;
                position += n;
                if (data.Length < want) break;                   // 已读到末尾
            }
            if (pcbRead != IntPtr.Zero) Marshal.WriteInt32(pcbRead, total);
        }

        public void Write(byte[] pv, int cb, IntPtr pcbWritten)
        {
            if (pcbWritten != IntPtr.Zero) Marshal.WriteInt32(pcbWritten, 0);
            throw new COMException("read only", unchecked((int)0x80030001));
        }

        public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
        {
            long np;
            if (dwOrigin == 0) np = dlibMove;
            else if (dwOrigin == 1) np = position + dlibMove;
            else np = Math.Max(0, dlibMove);
            position = Math.Max(0, np);
            if (plibNewPosition != IntPtr.Zero) Marshal.WriteInt64(plibNewPosition, position);
        }

        public void SetSize(long libNewSize) { }

        public void CopyTo(ComTypes.IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten)
        {
            throw new COMException("not supported", unchecked((int)0x80030001));
        }

        public void Commit(int grfCommitFlags) { }
        public void Revert() { }
        public void LockRegion(long libOffset, long cb, int dwLockType) { }
        public void UnlockRegion(long libOffset, long cb, int dwLockType) { }

        public void Stat(out ComTypes.STATSTG pstatstg, int grfStatFlag)
        {
            pstatstg = new ComTypes.STATSTG();
            pstatstg.type = 2;          // STGTY_STREAM
            pstatstg.cbSize = size;     // 远端提供的大小，不能查本地磁盘
            pstatstg.grfMode = 0;
        }

        public void Clone(out ComTypes.IStream ppstm)
        {
            DragFileStream c = new DragFileStream(path, size, readBlock);
            c.position = position;
            ppstm = c;
        }
    }

    /// <summary>
    /// 异步操作接口（Windows Shell）：实现后 Shell 会在后台线程读 IStream，
    /// 大文件/慢网络时资源管理器的"正在复制"对话框不会卡住。
    /// </summary>
    [ComImport]
    [Guid("3d8b0590-f691-11d2-8ea9-006097df5bd4")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAsyncOperation
    {
        void SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool fDoOpAsync);
        void GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool pfIsOpAsync);
    }

    [ComImport]
    [Guid("00000121-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDropSourceWpf
    {
        [PreserveSig] int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool escape, uint keys);
        [PreserveSig] int GiveFeedback(uint effect);
    }

    [ComVisible(true)]
    internal sealed class TimeoutDropSourceWpf : IDropSourceWpf
    {
        const int S_OK = 0;
        const int DRAGDROP_S_CANCEL = 0x00040101;
        const int DRAGDROP_S_USEDEFAULTCURSORS = 0x00040102;
        readonly DateTime started = DateTime.Now;
        public bool Cancelled { get; private set; }

        public int QueryContinueDrag(bool escape, uint keys)
        {
            if (escape || (DateTime.Now - started).TotalSeconds > 120)
            {
                Cancelled = true;
                return DRAGDROP_S_CANCEL;
            }
            return S_OK;
        }

        public int GiveFeedback(uint effect) { return DRAGDROP_S_USEDEFAULTCURSORS; }
    }

    internal static class OleDragWpf
    {
        [DllImport("ole32.dll", ExactSpelling = true, PreserveSig = true)]
        static extern int DoDragDrop(IntPtr dataObject, IntPtr dropSource, uint effects, out uint effect);

        public static int Do(object data, TimeoutDropSourceWpf source, out uint effect)
        {
            IntPtr pData = IntPtr.Zero;
            IntPtr pSrc = IntPtr.Zero;
            try
            {
                pData = Marshal.GetComInterfaceForObject(data, typeof(ComTypes.IDataObject));
                pSrc = Marshal.GetComInterfaceForObject(source, typeof(IDropSourceWpf));
                return DoDragDrop(pData, pSrc, 1, out effect);   // 1 = DROPEFFECT_COPY
            }
            finally
            {
                if (pData != IntPtr.Zero) Marshal.Release(pData);
                if (pSrc != IntPtr.Zero) Marshal.Release(pSrc);
            }
        }
    }
}
