using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Drawing;
using System.Windows.Forms;

namespace NewLanVnc
{
    internal static class ChatProtocol
    {
        // v1 = 不支持续传（当前发布版本）；v2 = 只比文件名+大小的不安全续传（已废弃）；
        // v3 = 内容哈希续传（V5.2 再启用）。宣告 1 让旧版不向 .part 追加。
        public const int Version = 1;

        /// <summary>本版是否参与断点续传；false 时既不等待/发送 Resume，也不追加旧残片。</summary>
        public static readonly bool ResumeSupported = false;
        public const byte TypeOpen = 0x01;
        public const byte TypeAccept = 0x02;
        public const byte TypeClose = 0x03;
        public const byte TypeInvite = 0x04;
        public const byte TypeText = 0x10;
        public const byte TypeFileBegin = 0x20;
        public const byte TypeFileChunk = 0x21;
        public const byte TypeFileEnd = 0x22;
        public const byte TypeFileCancel = 0x23;
        public const byte TypeFileAck = 0x24;
        public const byte TypeFileError = 0x25;
        public const byte TypeFileResume = 0x26;
        public const byte TypeFileDrop = 0x27;       // [id u32][x i32][y i32]：拖到远程画面的落点
        public const byte TypeFileDropResult = 0x28; // [id u32][result u8][msg...]：拖放结果
        public const byte TypeShellOpen = 0x29;      // [kind u8][utf8 地址]：在远端打开浏览器/资源管理器
        public const byte TypeFileRelPath = 0x2A;    // [id u32][utf8 相对路径]：递归传目录时的目标子路径
        public const byte TypeDragOutProbe = 0x2B;   // 空载荷：控制端请求探测"远端正在拖什么"
        public const byte TypeDragOutFiles = 0x2C;   // [count u16] + 每个 [len u16][utf8 路径]
        public const byte TypeFilePull = 0x2D;       // [count u16] + 每个 [len u16][utf8 远端完整路径]
        public const byte TypeFileRead = 0x2E;       // [id u32][offset u64][len u32][utf8 路径]：按偏移读块
        public const byte TypeFileReadResult = 0x2F; // [id u32][offset u64][data]
        public const byte TypePing = 0x30;
        public const byte TypePong = 0x31;
        public const byte TypeMakeDir = 0x33;        // [utf8 相对目录]：拖文件夹时先建目录树（含空目录）
        public const int MaxFrame = 1024 * 1024;
        public const int ChunkSize = 64 * 1024;
        public const long MaxFileSize = 4L * 1024 * 1024 * 1024;
    }

    internal static class ChatFrames
    {
        public static bool Read(Stream s, out byte type, out byte[] payload)
        {
            type = 0;
            payload = null;
            byte[] h = new byte[5];
            if (ReadExact(s, h, 0, 5) < 5) return false;
            int len = (h[1] << 24) | (h[2] << 16) | (h[3] << 8) | h[4];
            if (len < 0 || len > ChatProtocol.MaxFrame) throw new IOException("聊天帧长度非法");
            payload = len == 0 ? new byte[0] : new byte[len];
            if (len > 0 && ReadExact(s, payload, 0, len) < len) return false;
            type = h[0];
            return true;
        }

        public static void Write(Stream s, byte type, byte[] payload, object lk)
        {
            int len = payload == null ? 0 : payload.Length;
            byte[] head = new byte[5];
            head[0] = type;
            head[1] = (byte)(len >> 24);
            head[2] = (byte)(len >> 16);
            head[3] = (byte)(len >> 8);
            head[4] = (byte)len;
            lock (lk)
            {
                s.Write(head, 0, 5);
                if (len > 0) s.Write(payload, 0, len);
                s.Flush();
            }
        }

        public static int ReadExact(Stream s, byte[] buf, int off, int len)
        {
            int total = 0;
            while (total < len)
            {
                int n = s.Read(buf, off + total, len - total);
                if (n <= 0) return total;
                total += n;
            }
            return total;
        }

        public static int GetU32(byte[] b, int off)
        {
            return (b[off] << 24) | (b[off + 1] << 16) | (b[off + 2] << 8) | b[off + 3];
        }

        public static int GetU16(byte[] b, int off)
        {
            return (b[off] << 8) | b[off + 1];
        }

        public static long GetU64(byte[] b, int off)
        {
            long v = 0;
            for (int i = 0; i < 8; i++) v = (v << 8) | b[off + i];
            return v;
        }

        public static byte[] BuildOpen(string name)
        {
            byte[] n = Encoding.UTF8.GetBytes(name ?? "");
            byte[] b = new byte[2 + n.Length];
            b[0] = (byte)(ChatProtocol.Version >> 8);
            b[1] = (byte)ChatProtocol.Version;
            n.CopyTo(b, 2);
            return b;
        }

        public static byte[] BuildAccept()
        {
            return new byte[] { (byte)(ChatProtocol.Version >> 8), (byte)ChatProtocol.Version };
        }

        public static byte[] BuildClose(byte reason)
        {
            return new byte[] { reason };
        }

        public static byte[] BuildResume(int id, long offset)
        {
            byte[] b = new byte[12];
            b[0] = (byte)(id >> 24); b[1] = (byte)(id >> 16); b[2] = (byte)(id >> 8); b[3] = (byte)id;
            for (int i = 0; i < 8; i++) b[4 + i] = (byte)(offset >> (56 - i * 8));
            return b;
        }

        public static byte[] BuildFileBegin(int id, byte kind, string name, long size)
        {
            byte[] n = Encoding.UTF8.GetBytes(name ?? "");
            byte[] b = new byte[4 + 1 + 2 + n.Length + 8];
            b[0] = (byte)(id >> 24); b[1] = (byte)(id >> 16); b[2] = (byte)(id >> 8); b[3] = (byte)id;
            b[4] = kind;
            b[5] = (byte)(n.Length >> 8); b[6] = (byte)n.Length;
            n.CopyTo(b, 7);
            int p = 7 + n.Length;
            for (int i = 0; i < 8; i++) b[p + i] = (byte)(size >> (56 - i * 8));
            return b;
        }

        public static byte[] BuildFileChunk(int id, byte[] data, int count)
        {
            byte[] b = new byte[4 + count];
            b[0] = (byte)(id >> 24); b[1] = (byte)(id >> 16); b[2] = (byte)(id >> 8); b[3] = (byte)id;
            Buffer.BlockCopy(data, 0, b, 4, count);
            return b;
        }

        public static byte[] BuildU32(int id)
        {
            return new byte[] { (byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id };
        }

        public static byte[] BuildAck(int id, long received)
        {
            byte[] b = new byte[12];
            b[0] = (byte)(id >> 24); b[1] = (byte)(id >> 16); b[2] = (byte)(id >> 8); b[3] = (byte)id;
            for (int i = 0; i < 8; i++) b[4 + i] = (byte)(received >> (56 - i * 8));
            return b;
        }

        /// <summary>落点：x/y 用 i32（副屏在主屏左/上时是负数）。</summary>
        public static byte[] BuildDrop(int id, int x, int y)
        {
            byte[] b = new byte[12];
            b[0] = (byte)(id >> 24); b[1] = (byte)(id >> 16); b[2] = (byte)(id >> 8); b[3] = (byte)id;
            b[4] = (byte)(x >> 24); b[5] = (byte)(x >> 16); b[6] = (byte)(x >> 8); b[7] = (byte)x;
            b[8] = (byte)(y >> 24); b[9] = (byte)(y >> 16); b[10] = (byte)(y >> 8); b[11] = (byte)y;
            return b;
        }

        /// <summary>结果：0=成功、1=目标拒收、2=超时、3=失败。</summary>
        /// <summary>kind 0=浏览器，1=资源管理器。</summary>
        /// <summary>相对路径用 / 分隔，由接收端拼接并做安全检查。</summary>
        public static byte[] BuildRelPath(int id, string rel)
        {
            byte[] r = Encoding.UTF8.GetBytes(rel ?? "");
            byte[] b = new byte[4 + r.Length];
            b[0] = (byte)(id >> 24); b[1] = (byte)(id >> 16); b[2] = (byte)(id >> 8); b[3] = (byte)id;
            r.CopyTo(b, 4);
            return b;
        }

        /// <summary>按偏移读取远端文件块（用于延迟渲染拖放的 IStream）。</summary>
        public static byte[] BuildFileRead(int id, long offset, int len, string path)
        {
            byte[] p = Encoding.UTF8.GetBytes(path ?? "");
            byte[] b = new byte[4 + 8 + 4 + p.Length];
            b[0] = (byte)(id >> 24); b[1] = (byte)(id >> 16); b[2] = (byte)(id >> 8); b[3] = (byte)id;
            for (int i = 0; i < 8; i++) b[4 + i] = (byte)(offset >> (56 - i * 8));
            b[12] = (byte)(len >> 24); b[13] = (byte)(len >> 16); b[14] = (byte)(len >> 8); b[15] = (byte)len;
            p.CopyTo(b, 16);
            return b;
        }

        public static byte[] BuildFileReadResult(int id, long offset, byte[] data, int count)
        {
            byte[] b = new byte[4 + 8 + count];
            b[0] = (byte)(id >> 24); b[1] = (byte)(id >> 16); b[2] = (byte)(id >> 8); b[3] = (byte)id;
            for (int i = 0; i < 8; i++) b[4 + i] = (byte)(offset >> (56 - i * 8));
            if (count > 0) Buffer.BlockCopy(data, 0, b, 12, count);
            return b;
        }

        /// <summary>请被控端把这些路径发过来（用于反向拖拽的拉取）。</summary>
        public static byte[] BuildFilePull(string[] paths)
        {
            int count = paths == null ? 0 : paths.Length;
            int size = 2;
            for (int i = 0; i < count; i++)
                size += 2 + Encoding.UTF8.GetByteCount(paths[i] ?? "");
            byte[] b = new byte[size];
            b[0] = (byte)(count >> 8);
            b[1] = (byte)count;
            int p = 2;
            for (int i = 0; i < count; i++)
            {
                byte[] n = Encoding.UTF8.GetBytes(paths[i] ?? "");
                b[p++] = (byte)(n.Length >> 8);
                b[p++] = (byte)n.Length;
                n.CopyTo(b, p); p += n.Length;
            }
            return b;
        }

        /// <summary>
        /// 远端拖拽清单：[count u16] + 每个 [len u16][utf8 相对路径][size u64][flags u8]。
        /// 目录的 flags=1、size=0；相对路径用于重建目录树。
        /// </summary>
        public static byte[] BuildDragOutFiles(string[] relPaths, long[] sizes, bool[] dirs, string[] fullPaths)
        {
            int count = relPaths == null ? 0 : relPaths.Length;
            int size = 2;
            for (int i = 0; i < count; i++)
                size += 2 + Encoding.UTF8.GetByteCount(relPaths[i] ?? "") + 8 + 1
                    + 2 + Encoding.UTF8.GetByteCount(fullPaths != null && i < fullPaths.Length ? (fullPaths[i] ?? "") : "");
            byte[] b = new byte[size];
            b[0] = (byte)(count >> 8);
            b[1] = (byte)count;
            int p = 2;
            for (int i = 0; i < count; i++)
            {
                byte[] n = Encoding.UTF8.GetBytes(relPaths[i] ?? "");
                b[p++] = (byte)(n.Length >> 8);
                b[p++] = (byte)n.Length;
                n.CopyTo(b, p); p += n.Length;
                long len = dirs != null && i < dirs.Length && dirs[i] ? 0
                    : (sizes != null && i < sizes.Length ? sizes[i] : 0);
                for (int k = 0; k < 8; k++) b[p++] = (byte)(len >> (56 - k * 8));
                b[p++] = (byte)(dirs != null && i < dirs.Length && dirs[i] ? 1 : 0);
                byte[] f = Encoding.UTF8.GetBytes(
                    fullPaths != null && i < fullPaths.Length ? (fullPaths[i] ?? "") : "");
                b[p++] = (byte)(f.Length >> 8);
                b[p++] = (byte)f.Length;
                f.CopyTo(b, p); p += f.Length;
            }
            return b;
        }

        public static byte[] BuildShellOpen(byte kind, string target)
        {
            byte[] t = Encoding.UTF8.GetBytes(target ?? "");
            byte[] b = new byte[1 + t.Length];
            b[0] = kind;
            t.CopyTo(b, 1);
            return b;
        }

        public static byte[] BuildDropResult(int id, byte result, string message)
        {
            byte[] m = Encoding.UTF8.GetBytes(message ?? "");
            byte[] b = new byte[5 + m.Length];
            b[0] = (byte)(id >> 24); b[1] = (byte)(id >> 16); b[2] = (byte)(id >> 8); b[3] = (byte)id;
            b[4] = result;
            m.CopyTo(b, 5);
            return b;
        }

        public static byte[] BuildError(int id, string message)
        {
            byte[] m = Encoding.UTF8.GetBytes(message ?? "");
            byte[] b = new byte[4 + m.Length];
            b[0] = (byte)(id >> 24); b[1] = (byte)(id >> 16); b[2] = (byte)(id >> 8); b[3] = (byte)id;
            m.CopyTo(b, 4);
            return b;
        }
    }

    internal static class ChatFiles
    {
        static string StripBidiAndControls(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = null;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool bad = (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069')
                    || c == '\u200E' || c == '\u200F' || c == '\u061C' || c < 0x20;
                if (bad)
                {
                    if (sb == null) { sb = new StringBuilder(s.Length); sb.Append(s, 0, i); }
                }
                else if (sb != null) sb.Append(c);
            }
            return sb == null ? s : sb.ToString();
        }

        static bool IsReservedDeviceName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string stem = name;
            int dot = stem.IndexOf('.');
            if (dot >= 0) stem = stem.Substring(0, dot);
            stem = stem.Trim().ToUpperInvariant();
            switch (stem)
            {
                case "CON": case "PRN": case "AUX": case "NUL":
                case "COM1": case "COM2": case "COM3": case "COM4": case "COM5":
                case "COM6": case "COM7": case "COM8": case "COM9":
                case "LPT1": case "LPT2": case "LPT3": case "LPT4": case "LPT5":
                case "LPT6": case "LPT7": case "LPT8": case "LPT9":
                    return true;
                default:
                    return false;
            }
        }

        public static string SafeName(string name)
        {
            // P3-04(e): 移除 RLO 等 Unicode 双向欺骗控制符与低位控制符
            name = StripBidiAndControls(name ?? "");
            name = Path.GetFileName(name);
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            // AG-05: 同时剥离交错的尾随空格和点号（如 "payload.exe. ."），防止绕过后缀校验。
            name = name.Trim().TrimEnd('.', ' ');
            if (name.Length == 0) name = "file";
            if (name.Length > 180)
            {
                string ext = Path.GetExtension(name);
                if (ext.Length > 20) ext = "";
                name = name.Substring(0, 180 - ext.Length) + ext;
                // P1-06: 超长截断后必须再次剥离尾随点号与空格，防止截出 "...exe " 绕过高危确认
                name = name.Trim().TrimEnd('.', ' ');
                if (name.Length == 0) name = "file";
            }
            if (IsReservedDeviceName(name)) name = "_" + name;
            return name;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool WriteFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        /// <summary>UI-12 / P2-19: 为网络接收落盘的文件写入 NTFS Zone.Identifier (MOTW, ZoneId=3)，并校验写结果。</summary>
        public static bool ApplyMarkOfTheWeb(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return false;
            IntPtr h = IntPtr.Zero;
            try
            {
                const uint GENERIC_WRITE = 0x40000000;
                const uint CREATE_ALWAYS = 2;
                const uint FILE_ATTRIBUTE_NORMAL = 0x80;
                h = CreateFileW(filePath + ":Zone.Identifier", GENERIC_WRITE, 0, IntPtr.Zero,
                    CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
                if (h == IntPtr.Zero || h == new IntPtr(-1))
                {
                    Log.Info("MOTW open failed (err=" + Marshal.GetLastWin32Error() + "): " + Path.GetFileName(filePath));
                    return false;
                }
                byte[] content = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
                uint written;
                bool ok = WriteFile(h, content, (uint)content.Length, out written, IntPtr.Zero)
                    && written == (uint)content.Length;
                if (!ok)
                    Log.Info("MOTW write incomplete (err=" + Marshal.GetLastWin32Error() + "): " + Path.GetFileName(filePath));
                return ok;
            }
            catch (Exception e)
            {
                Log.Info("MOTW exception: " + e.Message);
                return false;
            }
            finally
            {
                if (h != IntPtr.Zero && h != new IntPtr(-1))
                {
                    try { CloseHandle(h); } catch (Exception) { }
                }
            }
        }

        /// <summary>
        /// 把对端给的相对目录安全拼到 root 下：拒绝盘符/UNC/ADS/控制字符，
        /// 规范化后必须仍在 root 目录内。返回 null 表示拒绝。
        /// </summary>
        public static string SafeJoinUnder(string root, string rel)
        {
            try
            {
                string rootFull = Path.GetFullPath(root);
                if (string.IsNullOrEmpty(rel)) return rootFull;
                rel = rel.Replace('/', '\\');
                for (int i = 0; i < rel.Length; i++)
                    if (rel[i] < 0x20 || rel[i] == '\0') return null;
                if (Path.IsPathRooted(rel)) return null;   // 盘符、\server、以 \ 开头
                if (rel.IndexOf(':') >= 0) return null;    // 盘符/ADS
                string full = Path.GetFullPath(Path.Combine(rootFull, rel));
                string prefix = rootFull.TrimEnd('\\') + "\\";
                if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
                return full;
            }
            catch (Exception) { return null; }
        }

        public static string UniquePath(string dir, string name)
        {
            string path = Path.Combine(dir, name);
            if (!File.Exists(path) && !File.Exists(path + ".part")) return path;
            string baseName = Path.GetFileNameWithoutExtension(name);
            string ext = Path.GetExtension(name);
            for (int i = 1; i < 10000; i++)
            {
                path = Path.Combine(dir, baseName + " (" + i + ")" + ext);
                if (!File.Exists(path) && !File.Exists(path + ".part")) return path;
            }
            return Path.Combine(dir, Guid.NewGuid().ToString("N") + ext);
        }

        public static bool IsImage(string name)
        {
            string e = Path.GetExtension(name ?? "").ToLowerInvariant();
            return e == ".png" || e == ".jpg" || e == ".jpeg" || e == ".gif" || e == ".bmp" || e == ".webp";
        }

        public static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024 / 1024).ToString("0.##") + " GB";
            if (bytes >= 1024L * 1024) return (bytes / 1024.0 / 1024).ToString("0.##") + " MB";
            if (bytes >= 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
            return bytes + " B";
        }

        /// <summary>
        /// 可执行类型或超过 10MB 的文件，接收前需要用户确认。
        /// 与控制端 ChatProtocol.cs 的 ChatFiles.NeedsConfirm 是同一策略的两份拷贝，改动必须同步；
        /// tests\check_shared_policy.py 会比对两边的扩展名清单与阈值。
        /// </summary>
        public static bool NeedsConfirm(string name, long size)
        {
            if (size > 10L * 1024 * 1024) return true;
            // P1-06: 校验前强制剥离尾随空格和点号
            string norm = StripBidiAndControls(name ?? "").Trim().TrimEnd('.', ' ');
            string e = Path.GetExtension(norm).ToLowerInvariant();
            // P1-07: 与控制端 ChatProtocol.cs 严格同步高危可执行/脚本扩展名清单
            switch (e)
            {
                case ".exe":
                case ".msi":
                case ".msp":
                case ".mst":
                case ".bat":
                case ".cmd":
                case ".com":
                case ".scr":
                case ".pif":
                case ".ps1":
                case ".psm1":
                case ".psd1":
                case ".vbs":
                case ".vbe":
                case ".js":
                case ".jse":
                case ".wsf":
                case ".wsh":
                case ".wsc":
                case ".hta":
                case ".lnk":
                case ".jar":
                case ".reg":
                case ".msc":
                case ".cpl":
                case ".scf":
                case ".url":
                case ".chm":
                case ".application":
                case ".appref-ms":
                case ".settingcontent-ms":
                case ".inf":
                case ".ins":
                case ".isp":
                case ".shs":
                case ".gadget":
                case ".msh":
                case ".msh1":
                case ".msh2":
                case ".mshxml":
                case ".msh1xml":
                case ".msh2xml":
                case ".diagcab":
                case ".iso":
                case ".img":
                case ".vhd":
                case ".vhdx":
                    return true;
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// 聊天中枢：15900 TLS 上 SNI nlv2-chat.local 的专用连接。
    /// 同一时刻只保留一个控制端聊天连接；窗口与文件收发都走 UI 线程回调。
    /// </summary>
    internal sealed class ChatHub
    {
        public const string Sni = "nlv2-chat.local";

        readonly object lk = new object();
        readonly string receiveDir;
        // 反向拖拽白名单：只允许读本次探测提供过的路径（5 分钟内）
        readonly Dictionary<string, DateTime> dragOutAllow = new Dictionary<string, DateTime>();
        struct SendItem { public int Id; public string Path; public string RelPath; public bool DeleteAfterSend; }
        readonly Queue<SendItem> sendQueue = new Queue<SendItem>();
        // AG-14: 延迟清理 OLE 拖放临时目录（等待异步读取 CF_HDROP 的目标应用读完，再由定时器或会话结束清理）。
        readonly List<string> pendingDropDirs = new List<string>();
        ChatSession session;
        ChatWindow form;
        bool pumping;
        int nextFileId = 1;

        public event Action<string, string> FileReceived;
        // 聊天窗结构化事件：发送/接收都带文件 id，UI 用 id 建卡片，同名文件不会互相覆盖。
        public event Action<string> PeerText;
        public event Action<string> SystemMessage;
        public event Action<int, string, long> SendBegin;
        public event Action<int, string, int> SendProgress;
        public event Action<int, string> SendDone;
        public event Action<int, string, string> SendFailed;
        public event Action<int, string, string> SendRejected;
        public event Action<int, string, long> ReceiveBegin;
        public event Action<int, string, int> ReceiveProgress;
        public event Action<int, string, string> ReceiveDone;
        public event Action<int, string, string> ReceiveFailed;
        public event Action<int, string, string> ReceiveCancelled;
        public event Action PeerClosed;

        public ChatHub(string receiveDir)
        {
            this.receiveDir = receiveDir;
        }

        public string ReceiveDir { get { return receiveDir; } }

        public bool HasClient
        {
            get
            {
                lock (lk) return session != null && session.IsRunning;
            }
        }

        internal bool IsCurrentSession(ChatSession s)
        {
            lock (lk) return ReferenceEquals(session, s);
        }

        /// <summary>会话助手退出时关闭聊天窗；本方法在 UI 线程调用。</summary>
        public void CloseUi()
        {
            ChatWindow f = form;
            form = null;
            if (f == null) return;
            try { f.Close(); } catch (Exception) { }
        }

        /// <summary>AG-15: 清空发送队列并立即回收未发出的临时打包 zip，防止跨会话串发。</summary>
        void ClearSendQueue()
        {
            List<string> cleanup = null;
            lock (sendQueue)
            {
                while (sendQueue.Count > 0)
                {
                    SendItem item = sendQueue.Dequeue();
                    if (item.DeleteAfterSend && !string.IsNullOrEmpty(item.Path))
                    {
                        if (cleanup == null) cleanup = new List<string>();
                        cleanup.Add(item.Path);
                    }
                }
            }
            if (cleanup != null)
            {
                foreach (string p in cleanup)
                {
                    try { if (File.Exists(p)) File.Delete(p); } catch (Exception) { }
                }
            }
        }

        void CleanupPendingDropDirs()
        {
            string[] dirs;
            lock (pendingDropDirs)
            {
                dirs = pendingDropDirs.ToArray();
                pendingDropDirs.Clear();
            }
            foreach (string d in dirs)
            {
                try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch (Exception) { }
            }
        }

        static bool IsOwnedDropTempDir(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return false;
            try
            {
                string dropRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "NewLanVncDrop"))
                    .TrimEnd('\\') + "\\";
                string full = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
                return full.Length > dropRoot.Length
                    && full.StartsWith(dropRoot, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return false; }
        }

        void ScheduleDropDirCleanup(string dir)
        {
            if (!IsOwnedDropTempDir(dir)) return;
            lock (pendingDropDirs) pendingDropDirs.Add(dir);
            System.Threading.Timer t = null;
            t = new System.Threading.Timer(delegate
            {
                try { if (t != null) t.Dispose(); } catch (Exception) { }
                try { if (IsOwnedDropTempDir(dir) && Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception) { }
                lock (pendingDropDirs) pendingDropDirs.Remove(dir);
            }, null, 90000, Timeout.Infinite);
        }

        /// <summary>改密码/停止协助时踢掉当前聊天连接：密码换了不能让旧会话继续用。</summary>
        public void KickAll()
        {
            ChatSession s;
            lock (lk) { s = session; session = null; }
            ClearSendQueue();
            CleanupPendingDropDirs();
            if (s == null) return;
            s.SendClose(3);
            s.Stop();
            Post(delegate
            {
                Action h = PeerClosed;
                if (h != null) h();
            });
        }

        /// <summary>调用方（TLS 网关或已校验令牌的会话助手）必须先完成认证。</summary>
        public void Handle(Stream s)
        {
            ChatSession sess = new ChatSession(this, s);
            bool registered = false;
            try
            {
                if (!TryRegister(sess))
                {
                    sess.SendClose(2);
                    return;
                }
                registered = true;
                sess.Run();
            }
            catch (Exception e)
            {
                Log.Info("chat session: " + e.Message);
            }
            finally
            {
                if (registered) Unregister(sess);
            }
        }

        internal bool ConfirmReceive(string name, long size, string targetDir)
        {
            // P1-04 / N01-5 / N01-7: 普通办公文档/图片（非高危且 <= 10MB）继续静默接收；
            // 高危可执行/脚本或 >10MB 文件同步确认（25 秒默认拒绝），如实显示落盘目录，超时自动撤销关闭残留窗。
            if (!ChatFiles.NeedsConfirm(name, size)) return true;
            string displayDir = string.IsNullOrEmpty(targetDir) ? receiveDir : targetDir;
            using (ManualResetEventSlim done = new ManualResetEventSlim(false))
            {
                bool allowed = false;
                bool posted = false;
                int timedOut = 0;
                object dlgLk = new object();
                ReceiveConfirmDialog activeDlg = null;
                UiDispatcher.Post(delegate
                {
                    if (Interlocked.CompareExchange(ref timedOut, 0, 0) != 0)
                    {
                        try { done.Set(); } catch (Exception) { }
                        return;
                    }
                    posted = true;
                    try
                    {
                        using (ReceiveConfirmDialog dlg = new ReceiveConfirmDialog(
                            name, ChatFiles.FormatSize(size), displayDir))
                        {
                            lock (dlgLk) { activeDlg = dlg; }
                            if (Interlocked.CompareExchange(ref timedOut, 0, 0) != 0)
                            {
                                dlg.DialogResult = System.Windows.Forms.DialogResult.No;
                            }
                            else
                            {
                                allowed = (dlg.ShowDialog() == System.Windows.Forms.DialogResult.Yes)
                                    && Interlocked.CompareExchange(ref timedOut, 0, 0) == 0;
                            }
                        }
                    }
                    catch (Exception) { allowed = false; }
                    finally
                    {
                        lock (dlgLk) { activeDlg = null; }
                        try { done.Set(); } catch (Exception) { }
                    }
                });
                if (!done.Wait(28000))
                {
                    Interlocked.Exchange(ref timedOut, 1);
                    ReceiveConfirmDialog d;
                    lock (dlgLk) { d = activeDlg; }
                    if (d != null)
                    {
                        UiDispatcher.Post(delegate
                        {
                            try { if (!d.IsDisposed) { d.DialogResult = System.Windows.Forms.DialogResult.No; d.Close(); } }
                            catch (Exception) { }
                        });
                    }
                    return false;
                }
                return posted && allowed && Interlocked.CompareExchange(ref timedOut, 0, 0) == 0;
            }
        }

        bool TryRegister(ChatSession s)
        {
            lock (lk)
            {
                if (session != null && session.IsRunning) return false;
                session = s;
            }
            // AG-15: 新会话登记前清空上一会话残留的发送队列，避免文件串发给下一位访客。
            ClearSendQueue();
            return true;
        }

        void Unregister(ChatSession s)
        {
            bool changed = false;
            lock (lk)
            {
                if (session == s) { session = null; changed = true; }
            }
            if (!changed) return;
            ClearSendQueue();
            CleanupPendingDropDirs();
            Post(delegate
            {
                Action h = PeerClosed;
                if (h != null) h();
            });
        }

        void Post(Action a)
        {
            UiDispatcher.Post(a);
        }

        internal void OnOpen(ChatSession s, string name)
        {
            if (s != session) return;
            s.SendFrame(ChatProtocol.TypeAccept, ChatFrames.BuildAccept());
            Post(delegate { ShowForm(s, name); });
#if DEBUG
            string testSend = Environment.GetEnvironmentVariable("NEWLANVNC_TEST_CHAT_SEND");
            if (!string.IsNullOrEmpty(testSend)) SendFiles(new string[] { testSend });
#endif
        }

        void ShowForm(ChatSession s, string name)
        {
            if (form != null)
            {
                try { form.Close(); } catch (Exception) { }
                form = null;
            }
            if (string.IsNullOrEmpty(name)) name = "控制端";
            ChatWindow w = new ChatWindow(this, s, name, receiveDir);
            form = w;
            w.Closed += delegate(object sender, EventArgs e)
            {
                ChatWindow f = sender as ChatWindow;
                if (f == null) return;
                if (form == f) form = null;
                if (!f.PeerInitiatedClose && session == s) s.SendClose(0);
            };
            w.Show();
            w.Activate();
        }

        internal void OnPeerClose(ChatSession s)
        {
            if (s != session) return;
            Post(delegate
            {
                Action h = PeerClosed;
                if (h != null) h();
            });
        }

        internal void OnText(ChatSession s, string text)
        {
            if (s != session) return;
            Post(delegate
            {
                Action<string> h = PeerText;
                if (h != null) h(text);
            });
        }

        internal void OnReceiveBegin(int id, string name, long size)
        {
            Post(delegate
            {
                Action<int, string, long> h = ReceiveBegin;
                if (h != null) h(id, name, size);
            });
        }

        internal void OnReceiveProgress(int id, string name, int percent)
        {
            Post(delegate
            {
                Action<int, string, int> h = ReceiveProgress;
                if (h != null) h(id, name, percent);
            });
        }

        internal void OnReceiveDone(int id, string name, string path)
        {
            Post(delegate
            {
                Action<int, string, string> h = ReceiveDone;
                if (h != null) h(id, name, path);
                Action<string, string> f = FileReceived;
                if (f != null) f(name, path);
            });
        }

        internal void OnReceiveFailed(int id, string name, string message)
        {
            Post(delegate
            {
                Action<int, string, string> h = ReceiveFailed;
                if (h != null) h(id, name, message);
            });
        }

        internal void OnReceiveCancelled(int id, string name, string reason)
        {
            Post(delegate
            {
                Action<int, string, string> h = ReceiveCancelled;
                if (h != null) h(id, name, reason);
            });
        }

        /// <summary>
        /// 在远端光标位置模拟一次文件拖放。必须回到 ChatHub 的 UI 线程执行：
        /// DoDragDrop 会阻塞消息循环直到目标窗口处理完（或用户取消）。
        /// </summary>
        internal void OnDropFile(string path, int x, int y, int id, ChatSession session)
        {
            try
            {
                UiDispatcher.Post(delegate
                {
                    byte result;
                    string msg;
                    try
                    {
                        // 桌面落点直接复制：模拟 OLE 拖放在桌面图标层上不可靠
                        if (OleDrag.IsDesktopAt(x, y))
                        {
                            string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                            string dest = ChatFiles.UniquePath(desk, Path.GetFileName(path));
                            File.Copy(path, dest);
                            ChatFiles.ApplyMarkOfTheWeb(dest);
                            result = 0;
                            msg = "已放到桌面";
                            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
                            try
                            {
                                string dir = Path.GetDirectoryName(path);
                                if (IsOwnedDropTempDir(dir) && Directory.Exists(dir)) Directory.Delete(dir, true);
                            }
                            catch (Exception) { }
                            OnReceiveDone(id, Path.GetFileName(dest), dest);
                            try
                            {
                                session.SendFrame(ChatProtocol.TypeFileDropResult,
                                    ChatFrames.BuildDropResult(id, result, msg));
                            }
                            catch (Exception) { }
                            return;
                        }

                        Cursor.Position = new Point(x, y);
                        Thread.Sleep(120);   // 让目标窗口先收到一次 mousemove
                        DataObject data = new DataObject(DataFormats.FileDrop, new string[] { path });
                        // 用自实现的 IDropSource：目标弹确认框时 30 秒后能真正取消，
                        // 不会把被控端 UI 线程永久卡在拖放循环里。
                        TimeoutDropSource src = new TimeoutDropSource(30000);
                        uint effect;
                        int hr;
                        // 程序化拖放必须模拟左键按下，否则桌面/资源管理器不触发 Drop；
                        // 但 DoDragDrop 会一直等"松开"，所以松开必须由定时器从另一线程发出，
                        // 否则在 finally 里松手永远执行不到（5.1.9.3 就是这样卡死的）。
                        OleDrag.MouseDown();
                        // 微移两次：没有 mousemove，OLE 不会进入目标的 DragEnter
                        OleDrag.MouseMoveBy(1, 0);
                        OleDrag.MouseMoveBy(-1, 0);
                        System.Threading.Timer up = new System.Threading.Timer(delegate
                        {
                            try { OleDrag.MouseUp(); } catch (Exception) { }
                        }, null, 700, Timeout.Infinite);
                        System.Threading.Timer esc = new System.Threading.Timer(delegate
                        {
                            try { OleDrag.Escape(); } catch (Exception) { }
                        }, null, 30000, Timeout.Infinite);
                        try { hr = OleDrag.Do(data, src, out effect); }
                        finally
                        {
                            up.Dispose();
                            esc.Dispose();
                            OleDrag.MouseUp();
                        }
                        if (src.Cancelled) { result = 2; msg = src.CancelReason; }
                        else if (!OleDrag.Copied(hr, effect)) { result = 1; msg = "目标窗口不接受文件"; }
                        else { result = 0; msg = "已放置"; }
                    }
                    catch (Exception e) { result = 3; msg = e.Message; }

                    // 失败不能把文件删掉：改存接收目录兜底，并把路径告诉控制端
                    string finalSaved = path;
                    bool savedOk = (result == 0);
                    if (result != 0)
                    {
                        try
                        {
                            Directory.CreateDirectory(ReceiveDir);
                            string dest = ChatFiles.UniquePath(ReceiveDir, Path.GetFileName(path));
                            File.Move(path, dest);
                            ChatFiles.ApplyMarkOfTheWeb(dest);
                            finalSaved = dest;
                            savedOk = true;
                            msg += "；已改存接收目录：" + dest;
                        }
                        catch (Exception e) { msg += "；转存也失败：" + e.Message; }
                        // 转存完成可立即清理空临时目录（P3-04(c): 严格限定为 %TEMP%\NewLanVncDrop 子目录）
                        try
                        {
                            string dir = Path.GetDirectoryName(path);
                            if (IsOwnedDropTempDir(dir) && Directory.Exists(dir))
                                Directory.Delete(dir, true);
                        }
                        catch (Exception) { }
                    }
                    else
                    {
                        // AG-14: OLE DoDragDrop 成功返回后，微信/Chrome/VS Code 等应用常异步读取 CF_HDROP，
                        // 不能立即同步删除，改为 90 秒后延迟清理（并在会话结束时统一回收）。
                        ScheduleDropDirCleanup(Path.GetDirectoryName(path));
                    }

                    // P2-16 + N01-6: 补齐 OnDropFile 终态通知；OLE 成功时临时目录 90s 后会自动删除，
                    // 传空路径让聊天卡片显示“已拖放至目标窗口”，不暴露必失效的临时路径打开按钮。
                    if (result == 0) OnReceiveDone(id, Path.GetFileName(path), "");
                    else if (savedOk) OnReceiveDone(id, Path.GetFileName(finalSaved), finalSaved);
                    else OnReceiveFailed(id, Path.GetFileName(path), msg);

                    try
                    {
                        session.SendFrame(ChatProtocol.TypeFileDropResult,
                            ChatFrames.BuildDropResult(id, result, msg));
                    }
                    catch (Exception) { }
                });
            }
            catch (Exception e) { Log.Info("drop invoke: " + e.Message); }
        }

        /// <summary>
        /// 控制端快捷按钮：在远端打开浏览器或资源管理器。
        /// 只接受 http(s) 和路径，不执行任意命令行，并写审计。
        /// </summary>
        internal void OnShellOpen(byte kind, string target)
        {
            try
            {
                if (string.IsNullOrEmpty(target)) return;
                target = target.Trim();
                if (target.Length == 0) return;
                if (kind == 0)
                {
                    // 浏览器类型绝不接受 UNC 或本地盘符路径，避免拼出畸形 http://\\server。
                    if (target.StartsWith("\\\\", StringComparison.Ordinal) ||
                        (target.Length >= 2 && target[1] == ':')) return;
                    if (!target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                        !target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        target = "http://" + target;
                    if (!ShellLauncher.OpenUrl(target)) return;
                    Log.Audit("shell_open", "kind", "browser", "target", target);
                }
                else
                {
                    // AG-02: 禁止远端触发打开外部 UNC 路径（防 WebDAV/SMB RCE 与 NTLMv2 凭据外泄），
                    // 仅允许打开本机已存在的绝对本地目录（如 C:\...）。
                    if (target.IndexOf('"') >= 0 || target.IndexOf('\r') >= 0 ||
                        target.IndexOf('\n') >= 0 || target.IndexOf('\t') >= 0 ||
                        target.IndexOf('\0') >= 0) return;
                    if (target.StartsWith("/", StringComparison.Ordinal) ||
                        target.StartsWith("-", StringComparison.Ordinal) ||
                        target.StartsWith("\\\\", StringComparison.Ordinal) ||
                        target.StartsWith("//", StringComparison.Ordinal)) return;
                    if (target.Length < 3 || target[1] != ':' || (target[2] != '\\' && target[2] != '/')) return;
                    if (File.Exists(target) || !Directory.Exists(target)) return;
                    if (!ShellLauncher.OpenFolder(target)) return;
                    Log.Audit("shell_open", "kind", "explorer", "target", target);
                }
            }
            catch (Exception e) { Log.Info("shell open: " + e.Message); }
        }

        /// <summary>
        /// 控制端请求探测"远端正在拖什么"：在远端光标处铺透明 IDropTarget，
        /// 等资源管理器的 DragEnter 回调，拿到路径后回传。绝不执行 Drop。
        /// </summary>
        internal void OnDragOutProbe(ChatSession s)
        {
            try
            {
                UiDispatcher.Post(delegate
                {
                    DropInterceptor win = null;
                    try
                    {
                        Point p = Cursor.Position;
                        win = DropInterceptor.Open(p.X, p.Y);
                    }
                    catch (Exception e) { Log.Info("drag probe open: " + e.Message); return; }

                    DropInterceptor f = win;
                    // 等待和发送全部移到后台线程：原实现 Sleep(350+250) 会把被控端 UI 卡 0.6 秒
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            // DragEnter 一触发就醒（WaitEntered 由拦截窗 Set），
                            // 慢盘/EDR 下再补一次，避免偶发漏探。
                            if (!f.WaitEntered(600)) f.WaitEntered(300);
                            string[] files = f.Captured;
                            if (files.Length == 0) { Log.Info("drag probe: no files captured"); return; }

                            // 带大小和目录标记：控制端不能查本地磁盘（远端路径）
                            // 目录递归展开：目录项 rel 以 '\' 结尾，文件项带相对路径
                            List<string> paths2 = new List<string>();
                            List<string> rels = new List<string>();
                            List<long> sizes = new List<long>();
                            List<bool> dirs = new List<bool>();
                            foreach (string fileItem in files)
                            {
                                if (Directory.Exists(fileItem))
                                {
                                    string nm = Path.GetFileName(fileItem.TrimEnd('\\', '/'));
                                    if (string.IsNullOrEmpty(nm)) nm = "folder";
                                    // 只发顶层：控制端只按顶层拉取，递归扫描 2000 项纯属白扫
                                    paths2.Add(fileItem); rels.Add(nm + "\\"); sizes.Add(0); dirs.Add(true);
                                }
                                else
                                {
                                    long len = 0;
                                    try { len = new FileInfo(fileItem).Length; } catch (Exception) { }
                                    paths2.Add(fileItem); rels.Add(Path.GetFileName(fileItem)); sizes.Add(len); dirs.Add(false);
                                }
                            }
                            if (paths2.Count == 0) return;

                            // 先登记白名单再发清单：控制端收到会立刻回 TypeFilePull，
                            // 登记若在后，极可能被判"未授权"直接拒掉。
                            lock (dragOutAllow)
                            {
                                dragOutAllow.Clear();
                                foreach (string fp in paths2) dragOutAllow[fp] = DateTime.UtcNow;
                            }
                            s.SendFrame(ChatProtocol.TypeDragOutFiles,
                                ChatFrames.BuildDragOutFiles(rels.ToArray(), sizes.ToArray(),
                                    dirs.ToArray(), paths2.ToArray()));
                            // 取消远端这次拖放：否则控制端松手会在远端误落一次
                            try { OleDrag.Escape(); Thread.Sleep(60); OleDrag.MouseUp(); } catch (Exception) { }
                        }
                        catch (Exception e) { Log.Info("drag probe: " + e.Message); }
                        finally
                        {
                            // 关窗必须回 UI 线程
                            try
                            {
                                UiDispatcher.Post(delegate
                                {
                                    try { f.Close(); } catch (Exception) { }
                                });
                            }
                            catch (Exception) { }
                        }
                    });
                });
            }
            catch (Exception e) { Log.Info("drag probe invoke: " + e.Message); }
        }

        /// <summary>该路径是否在本次拖拽探测的白名单内（5 分钟内有效）。</summary>
        internal bool IsDragOutAllowed(string path)
        {
            lock (dragOutAllow)
            {
                DateTime t;
                return dragOutAllow.TryGetValue(path, out t) &&
                       (DateTime.UtcNow - t).TotalMinutes < 5;
            }
        }

        /// <summary>AG-13: 消费一次性拉取白名单项，防止 5 分钟窗口内无限重放拉取。</summary>
        internal bool ConsumeDragOutAllowed(string path)
        {
            lock (dragOutAllow)
            {
                DateTime t;
                if (!dragOutAllow.TryGetValue(path, out t)) return false;
                dragOutAllow.Remove(path);
                return (DateTime.UtcNow - t).TotalMinutes < 5;
            }
        }

        /// <summary>递归展开拖拽目录：目录项 rel 以 '\' 结尾；最多 300 项，跳过 junction。</summary>
        static void CollectDropTree(string dir, string rel, List<string> paths, List<string> rels,
            List<long> sizes, List<bool> dirs)
        {
            if (paths.Count >= 2000) return;
            try
            {
                foreach (string f in Directory.EnumerateFiles(dir))
                {
                    if (paths.Count >= 2000) return;
                    try
                    {
                        FileInfo fi = new FileInfo(f);
                        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        paths.Add(f);
                        rels.Add(rel + "\\" + fi.Name);
                        sizes.Add(fi.Length);
                        dirs.Add(false);
                    }
                    catch (Exception) { }
                }
                foreach (string d in Directory.EnumerateDirectories(dir))
                {
                    if (paths.Count >= 2000) return;
                    try
                    {
                        DirectoryInfo di = new DirectoryInfo(d);
                        if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        paths.Add(d);
                        rels.Add(rel + "\\" + di.Name + "\\");
                        sizes.Add(0);
                        dirs.Add(true);
                        CollectDropTree(d, rel + "\\" + di.Name, paths, rels, sizes, dirs);
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        /// <summary>按偏移读取远端文件块（延迟渲染拖放用）。只读、不写，路径来自控制端但仅用于本机打开。</summary>
        internal void OnFileRead(ChatSession s, int id, string path, long offset, int len)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || len <= 0 || len > ChatProtocol.ChunkSize * 4) return;
                // 只允许读本次拖拽探测提供过的路径，避免变成任意文件读取原语
                bool allowed = false;
                lock (dragOutAllow)
                {
                    DateTime t;
                    if (dragOutAllow.TryGetValue(path, out t) &&
                        (DateTime.UtcNow - t).TotalMinutes < 5) allowed = true;
                }
                if (!allowed) { Log.Info("file read rejected: " + path); return; }
                if (!File.Exists(path)) return;
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (offset < 0 || offset >= fs.Length) return;
                    fs.Seek(offset, SeekOrigin.Begin);
                    byte[] buf = new byte[len];
                    int n = fs.Read(buf, 0, len);
                    s.SendFrame(ChatProtocol.TypeFileReadResult,
                        ChatFrames.BuildFileReadResult(id, offset, buf, n));
                }
            }
            catch (Exception e) { Log.Info("file read: " + e.Message); }
        }

        internal void OnReceiveError(string message)
        {
            Post(delegate
            {
                Action<string> h = SystemMessage;
                if (h != null) h("接收失败：" + message);
            });
        }

        /// <summary>文件已发完、对端随后回报保存失败（迟到的 FileError）。</summary>
        internal void OnSendRejected(int id, string name, string message)
        {
            Post(delegate
            {
                Action<int, string, string> h = SendRejected;
                if (h != null) h(id, name, message);
            });
        }

        public int[] SendFiles(string[] paths, string[] relPaths = null)
        {
            return SendFilesInternal(paths, relPaths, null);
        }

        internal int[] SendFilesInternal(string[] paths, string[] relPaths, bool[] deleteAfter)
        {
            if (paths == null || paths.Length == 0) return new int[0];
            List<int> ids = new List<int>();
            bool start = false;
            lock (sendQueue)
            {
                for (int i = 0; i < paths.Length; i++)
                {
                    if (string.IsNullOrEmpty(paths[i])) continue;
                    string rel = relPaths != null && i < relPaths.Length ? relPaths[i] : "";
                    bool del = deleteAfter != null && i < deleteAfter.Length && deleteAfter[i];
                    int id;
                    lock (lk) id = nextFileId++;
                    sendQueue.Enqueue(new SendItem { Id = id, Path = paths[i], RelPath = rel, DeleteAfterSend = del });
                    ids.Add(id);
                }
                if (!pumping && ids.Count > 0) { pumping = true; start = true; }
            }
            if (start)
            {
                Thread t = new Thread(PumpFiles);
                t.IsBackground = true;
                t.Start();
            }
            return ids.ToArray();
        }

        void PumpFiles()
        {
            while (true)
            {
                SendItem item;
                lock (sendQueue)
                {
                    if (sendQueue.Count == 0) { pumping = false; return; }
                    item = sendQueue.Dequeue();
                }
                try { SendOneFile(item.Id, item.Path, item.RelPath); }
                catch (Exception e)
                {
                    int id = item.Id;
                    string name = Path.GetFileName(item.Path);
                    string message = e.Message;
                    Post(delegate
                    {
                        Action<int, string, string> h = SendFailed;
                        if (h != null) h(id, name, message);
                    });
                }
                finally
                {
                    // AG-13: 反向拖拽临时打包 zip 无论发送成功或失败都立即删除，不泄漏 %TEMP%\nlv5_pull_*.zip。
                    if (item.DeleteAfterSend && !string.IsNullOrEmpty(item.Path))
                    {
                        try { if (File.Exists(item.Path)) File.Delete(item.Path); } catch (Exception) { }
                    }
                }
            }
        }

        void SendOneFile(int id, string path, string relPath)
        {
            ChatSession s;
            lock (lk) s = session;
            if (s == null || !s.IsRunning) throw new Exception("聊天连接已断开");
            FileInfo fi = new FileInfo(path);
            if (!fi.Exists) throw new Exception("文件不存在");
            if (fi.Length > ChatProtocol.MaxFileSize) throw new Exception("文件超过 4GB");
            byte kind = ChatFiles.IsImage(fi.Name) ? (byte)1 : (byte)0;
            string shown = fi.Name;
            long size = fi.Length;
            Post(delegate
            {
                Action<int, string, long> h = SendBegin;
                if (h != null) h(id, shown, size);
            });
            if (!string.IsNullOrEmpty(relPath))
                s.SendFrame(ChatProtocol.TypeFileRelPath, ChatFrames.BuildRelPath(id, relPath));
            // 协议对称（同 VR-10）：先登记再发 Begin，确保 0 字节或首包即被对端拒收的小文件能准确路由。
            s.RememberSent(id, shown);
            s.SendFrame(ChatProtocol.TypeFileBegin, ChatFrames.BuildFileBegin(id, kind, fi.Name, fi.Length));

            // v2：等对端回报已收到多少，从断点继续；老端不回，3 秒超时后从头传。
            long offset = 0;
            // 本版暂停续传：即使对端宣告 v2 也不等待 Resume，一律从 0 发送
            if (ChatProtocol.ResumeSupported && s.PeerVersion >= 2)
            {
                offset = s.WaitResume(id, 3000);
                if (offset < 0 || offset > fi.Length) offset = 0;
                if (offset > 0) Log.Info("file resume from " + offset + " / " + fi.Length);
            }

            byte[] buf = new byte[ChatProtocol.ChunkSize];
            long total = offset;
            int lastPct = -1;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (offset > 0) fs.Position = offset;
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    // 对方已经回 FileError（拒收/校验失败）时不要再把整份文件推完。
                    if (s.FailedFileId == id) throw new Exception("对方拒绝接收，已中止");
                    s.SendFrame(ChatProtocol.TypeFileChunk, ChatFrames.BuildFileChunk(id, buf, n));
                    total += n;
                    int pct = fi.Length == 0 ? 100 : (int)(total * 100 / fi.Length);
                    if (pct >= lastPct + 5 || pct == 100)
                    {
                        lastPct = pct;
                        int shownPct = pct;
                        int fid = id;
                        string fname = shown;
                        Post(delegate
                        {
                            Action<int, string, int> h = SendProgress;
                            if (h != null) h(fid, fname, shownPct);
                        });
                    }
                }
            }
            // 发送 End 前再次校验对端是否已拒收（覆盖 0 字节或单块小文件秒拒竞态）。
            if (s.FailedFileId == id) throw new Exception("对方拒绝接收，已中止");
            s.SendFrame(ChatProtocol.TypeFileEnd, ChatFrames.BuildU32(id));
            Post(delegate
            {
                Action<int, string> h = SendDone;
                if (h != null) h(id, shown);
            });
        }
    }

    internal sealed class ChatSession
    {
        readonly ChatHub hub;
        readonly Stream s;
        readonly object writeLk = new object();
        volatile bool running = true;
        int recvId = -1;
        FileStream recvStream;
        string recvPart;
        string recvFinal;
        string recvName;
        long recvSize;
        long recvWritten;
        long lastAck;
        volatile int failedFileId = -1;
        // 拖到远程画面的落点：id → [x, y]；收到 FileBegin 前由 TypeFileDrop 写入
        readonly Dictionary<int, int[]> drops = new Dictionary<int, int[]>();
        // 递归传目录：id → 相对路径（形如 "根/子/a.txt"），落盘时按目录树展开
        const int MaxPendingFileIds = 256;
        readonly Dictionary<int, string> relPaths = new Dictionary<int, string>();
        // 文件夹传输的顶层目录：同名目录不能复用旧的（否则新文件会引用旧附件，F10）
        sealed class FolderRootInfo { public string Name; public DateTime UsedUtc; }
        readonly Dictionary<string, FolderRootInfo> folderRoots =
            new Dictionary<string, FolderRootInfo>(StringComparer.OrdinalIgnoreCase);
        // 已发完的文件 id → 名字：用于接住 FileEnd 之后才到的 FileError
        readonly Dictionary<int, string> sentNames = new Dictionary<int, string>();
        readonly object sentLk = new object();
        // 断点续传（v2）：对端版本 + 发送文件时等待对端回报"已收到多少"
        int peerVersion = 1;
        readonly object resumeLk = new object();
        readonly ManualResetEvent resumeEvent = new ManualResetEvent(false);
        int resumeId = -1;
        long resumeOffset;

        public ChatSession(ChatHub hub, Stream s)
        {
            this.hub = hub;
            this.s = s;
        }

        public bool IsRunning { get { return running; } }

        /// <summary>对方回 FileError 的文件 id；发送循环据此中止，避免白推完整份文件。</summary>
        public int FailedFileId { get { return failedFileId; } }

        public int PeerVersion { get { return peerVersion; } }

        /// <summary>记录"已发出"的文件，供迟到的 FileError 定位。</summary>
        public void RememberSent(int id, string name)
        {
            lock (sentLk)
            {
                sentNames[id] = name;
                while (sentNames.Count > 64)
                {
                    foreach (int key in sentNames.Keys) { sentNames.Remove(key); break; }
                }
            }
        }

        /// <summary>若该 id 属于已发完的文件，取走并返回名字（表示这是迟到的保存失败）。</summary>
        public bool TakeSent(int id, out string name)
        {
            lock (sentLk)
            {
                if (sentNames.TryGetValue(id, out name))
                {
                    sentNames.Remove(id);
                    return true;
                }
            }
            name = null;
            return false;
        }

        /// <summary>发完 FileBegin 后等对端回 Resume(id, offset)；超时返回 0（从头传）。</summary>
        public long WaitResume(int id, int timeoutMs)
        {
            lock (resumeLk) { resumeId = id; resumeOffset = 0; }
            resumeEvent.Reset();
            long off = 0;
            if (resumeEvent.WaitOne(timeoutMs)) { lock (resumeLk) off = resumeOffset; }
            lock (resumeLk) resumeId = -1;
            return off;
        }

        public void SendFrame(byte type, byte[] payload)
        {
            if (!running) throw new IOException("聊天连接已断开");
            ChatFrames.Write(s, type, payload, writeLk);
        }

        public void SendClose(byte reason)
        {
            try { SendFrame(ChatProtocol.TypeClose, ChatFrames.BuildClose(reason)); }
            catch (Exception) { }
        }

        /// <summary>主动断开：关闭底层流让 Run() 的读循环退出。</summary>
        public void Stop()
        {
            running = false;
            try { s.Close(); } catch (Exception) { }
        }

        public void Run()
        {
            try
            {
                while (running)
                {
                    byte type;
                    byte[] payload;
                    if (!ChatFrames.Read(s, out type, out payload)) break;
                    HandleFrame(type, payload);
                }
            }
            catch (Exception e)
            {
                Log.Info("chat read: " + e.Message);
            }
            finally
            {
                running = false;
                // 重启续传前保留 .part；暂停续传期间不再复用，断线即清理本次残片
                int aid = recvId;
                string an = recvName;
                AbortReceive(ChatProtocol.ResumeSupported);
                lock (drops) drops.Clear();
                lock (relPaths) relPaths.Clear();
                if (aid >= 0) hub.OnReceiveCancelled(aid, an ?? "", "连接已断开");
            }
        }

        void HandleFrame(byte type, byte[] p)
        {
            switch (type)
            {
                case ChatProtocol.TypeOpen:
                    {
                        peerVersion = p.Length >= 2 ? ChatFrames.GetU16(p, 0) : 1;
                        string name = "";
                        if (p.Length > 2) name = Encoding.UTF8.GetString(p, 2, p.Length - 2);
                        hub.OnOpen(this, name);
                        break;
                    }
                case ChatProtocol.TypeFileResume:
                    {
                        if (p.Length >= 12)
                        {
                            int id = ChatFrames.GetU32(p, 0);
                            long off = ChatFrames.GetU64(p, 4);
                            lock (resumeLk)
                            {
                                if (id == resumeId) { resumeOffset = off; resumeEvent.Set(); }
                            }
                        }
                        break;
                    }
                case ChatProtocol.TypeClose:
                    hub.OnPeerClose(this);
                    break;
                case ChatProtocol.TypeText:
                    hub.OnText(this, Encoding.UTF8.GetString(p));
                    break;
                case ChatProtocol.TypeFileBegin:
                    BeginReceive(p);
                    break;
                case ChatProtocol.TypeFileChunk:
                    WriteChunk(p);
                    break;
                case ChatProtocol.TypeFileEnd:
                    EndReceive(p);
                    break;
                case ChatProtocol.TypeFileCancel:
                    {
                        // AG-15: 校验取消帧携带的文件 ID，避免误杀其他活动文件，同时清理对应 relPaths/drops。
                        int cancelId = (p != null && p.Length >= 4) ? ChatFrames.GetU32(p, 0) : -1;
                        if (cancelId >= 0)
                        {
                            lock (drops) drops.Remove(cancelId);
                            lock (relPaths) relPaths.Remove(cancelId);
                        }
                        if (recvId >= 0 && (cancelId < 0 || cancelId == recvId))
                        {
                            int cid = recvId;
                            string cname = recvName;
                            AbortReceive();
                            hub.OnReceiveCancelled(cid, cname ?? "", "对方已取消");
                        }
                        break;
                    }
                case ChatProtocol.TypeFileError:
                    {
                        if (p.Length >= 4)
                        {
                            int fid = ChatFrames.GetU32(p, 0);
                            string msg = p.Length > 4 ? Encoding.UTF8.GetString(p, 4, p.Length - 4) : "对方拒绝接收文件";
                            string sentName;
                            if (TakeSent(fid, out sentName))
                            {
                                // 文件已发完，这是迟到的保存/校验失败：不能显示成"接收失败"
                                hub.OnSendRejected(fid, sentName, msg);
                            }
                            else
                            {
                                // 还在发送中：记下 id 让发送循环立刻停手；
                                // 发送循环会抛异常，由 PumpFiles 发 SendFailed 更新卡片。
                                failedFileId = fid;
                            }
                        }
                        break;
                    }
                case ChatProtocol.TypeDragOutProbe:
                    hub.OnDragOutProbe(this);
                    break;
                case ChatProtocol.TypeFileRead:
                    {
                        if (p.Length >= 17)
                        {
                            int rid = ChatFrames.GetU32(p, 0);
                            long off = ChatFrames.GetU64(p, 4);
                            int len = ChatFrames.GetU32(p, 12);
                            string path = Encoding.UTF8.GetString(p, 16, p.Length - 16);
                            hub.OnFileRead(this, rid, path, off, len);
                        }
                        break;
                    }
                case ChatProtocol.TypeFilePull:
                    {
                        // 反向拖拽：控制端要这些远端文件，走现有聊天文件传输发过去
                        if (p.Length >= 2)
                        {
                            int count = (p[0] << 8) | p[1];
                            int pos = 2;
                            List<string> files = new List<string>();
                            for (int i = 0; i < count && pos + 2 <= p.Length; i++)
                            {
                                int len = (p[pos] << 8) | p[pos + 1]; pos += 2;
                                if (len <= 0 || pos + len > p.Length) break;
                                files.Add(Encoding.UTF8.GetString(p, pos, len));
                                pos += len;
                            }
                            if (files.Count > 0)
                            {
                                // 打包丢到后台：在聊天读线程里同步 zip 大目录会卡住整个会话，
                                // 期间连文本消息都收不到。
                                List<string> roots = files;
                                ThreadPool.QueueUserWorkItem(delegate
                                {
                                    try
                                    {
                                        // 目录先打包成 zip 再发：控制端拿到的是普通文件，
                                        // 可以直接拖到本地桌面/资源管理器，不必走虚拟流。
                                        List<string> send = new List<string>();
                                        List<bool> deleteAfter = new List<bool>();
                                        foreach (string f in roots)
                                        {
                                            try
                                            {
                                                // AG-13: 消费一次性拉取白名单（防 5 分钟窗口无限重放），
                                                // 打包跳过目录/文件 ReparsePoint，限制文件数与总字节，发送完毕立即删临时包。
                                                if (!hub.ConsumeDragOutAllowed(f))
                                                {
                                                    Log.Info("pull rejected: " + f);
                                                    continue;
                                                }
                                                if (Directory.Exists(f))
                                                {
                                                    if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0)
                                                    {
                                                        Log.Info("pull skipped reparse dir: " + f);
                                                        continue;
                                                    }
                                                    string nm = ChatFiles.SafeName(Path.GetFileName(f.TrimEnd('\\', '/')));
                                                    if (string.IsNullOrEmpty(nm)) nm = "folder";
                                                    string zip = Path.Combine(Path.GetTempPath(),
                                                        "nlv5_pull_" + nm + "_b0_" +
                                                        Guid.NewGuid().ToString("N").Substring(0, 8) + ".zip");
                                                    try
                                                    {
                                                        PackDirectorySafe(f, zip, 512L * 1024 * 1024, 5000);
                                                        send.Add(zip);
                                                        deleteAfter.Add(true);
                                                    }
                                                    catch (Exception pe)
                                                    {
                                                        try { if (File.Exists(zip)) File.Delete(zip); } catch (Exception) { }
                                                        Log.Info("pull pack safe failed: " + pe.Message);
                                                    }
                                                }
                                                else if (File.Exists(f))
                                                {
                                                    if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0)
                                                    {
                                                        Log.Info("pull skipped reparse file: " + f);
                                                        continue;
                                                    }
                                                    send.Add(f);
                                                    deleteAfter.Add(false);
                                                }
                                            }
                                            catch (Exception e) { Log.Info("pull pack: " + e.Message); }
                                        }
                                        if (send.Count > 0)
                                        {
                                            // 防止异步打包期间原会话已断开并被新访客接替而将前访客临时包串发给新访客。
                                            if (running && hub.IsCurrentSession(this))
                                            {
                                                hub.SendFilesInternal(send.ToArray(), null, deleteAfter.ToArray());
                                            }
                                            else
                                            {
                                                for (int i = 0; i < send.Count; i++)
                                                {
                                                    if (deleteAfter[i])
                                                    {
                                                        try { if (File.Exists(send[i])) File.Delete(send[i]); }
                                                        catch (Exception) { }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                    catch (Exception e) { Log.Info("pull pack outer: " + e.Message); }
                                });
                            }
                        }
                        break;
                    }
                case ChatProtocol.TypeFileRelPath:
                    {
                        if (p.Length >= 5)
                        {
                            int rid = ChatFrames.GetU32(p, 0);
                            string rel = Encoding.UTF8.GetString(p, 4, p.Length - 4);
                            lock (relPaths)
                            {
                                if (relPaths.ContainsKey(rid) || relPaths.Count < MaxPendingFileIds)
                                    relPaths[rid] = rel;
                                else
                                    Log.Info("chat relpath limit reached");
                            }
                        }
                        break;
                    }
                case ChatProtocol.TypeMakeDir:
                    {
                        // AG-12: 控制端拖文件夹建目录树（含空目录）必须复用 ResolveFolderRoot，
                        // 否则随后到达的文件帧见目录已存在会改名成 "Foo (1)" 导致目录分裂。
                        if (p != null && p.Length > 0)
                        {
                            string rel = Encoding.UTF8.GetString(p).Replace('/', '\\').Trim('\\');
                            string[] parts = rel.Split(new char[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length > 0)
                            {
                                string actualRoot = ResolveFolderRoot(parts[0]);
                                string mappedRel = parts.Length > 1
                                    ? actualRoot + "\\" + string.Join("\\", parts, 1, parts.Length - 1)
                                    : actualRoot;
                                string dir = ChatFiles.SafeJoinUnder(
                                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), mappedRel);
                                if (!string.IsNullOrEmpty(dir))
                                {
                                    try { Directory.CreateDirectory(dir); } catch (Exception) { }
                                }
                            }
                        }
                        break;
                    }
                case ChatProtocol.TypeShellOpen:
                    {
                        if (p.Length >= 1)
                        {
                            byte kind = p[0];
                            string target = p.Length > 1 ? Encoding.UTF8.GetString(p, 1, p.Length - 1) : "";
                            hub.OnShellOpen(kind, target);
                        }
                        break;
                    }
                case ChatProtocol.TypeFileDrop:
                    {
                        // 落点坐标是 i32：副屏在主屏左/上时可以是负数
                        if (p.Length >= 12)
                        {
                            int did = ChatFrames.GetU32(p, 0);
                            int dx = ChatFrames.GetU32(p, 4);
                            int dy = ChatFrames.GetU32(p, 8);
                            lock (drops)
                            {
                                if (drops.ContainsKey(did) || drops.Count < MaxPendingFileIds)
                                    drops[did] = new int[] { dx, dy };
                                else
                                    Log.Info("chat drop limit reached");
                            }
                        }
                        break;
                    }
                case ChatProtocol.TypeFileAck:
                    break;   // 只是对端的接收水位，发送端目前无需据此限速
                case ChatProtocol.TypePing:
                    SendFrame(ChatProtocol.TypePong, new byte[0]);
                    break;
            }
        }

        /// <summary>AG-13: 安全流式打包目录为 zip，跳过所有符号链接/Junction 并强制文件数与字节上限。</summary>
        static void PackDirectorySafe(string srcDir, string zipPath, long maxBytes, int maxFiles)
        {
            string rootFull = Path.GetFullPath(srcDir).TrimEnd('\\', '/');
            long totalBytes = 0;
            int totalFiles = 0;
            byte[] buf = new byte[65536];
            Queue<string> queue = new Queue<string>();
            queue.Enqueue(rootFull);
            using (FileStream zfs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (ZipArchive arc = new ZipArchive(zfs, ZipArchiveMode.Create))
            {
                while (queue.Count > 0)
                {
                    string cur = queue.Dequeue();
                    string[] files = null;
                    try { files = Directory.GetFiles(cur); } catch (Exception) { }
                    if (files != null)
                    {
                        for (int i = 0; i < files.Length; i++)
                        {
                            if (totalFiles >= maxFiles) throw new IOException("打包目录超过最大文件数限制 (" + maxFiles + ")");
                            FileInfo fi;
                            try
                            {
                                fi = new FileInfo(files[i]);
                                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            }
                            catch (Exception) { continue; }
                            if (totalBytes + fi.Length > maxBytes)
                                throw new IOException("打包目录超过大小限制 (" + (maxBytes / (1024 * 1024)) + " MB)");
                            string rel = files[i].Substring(rootFull.Length).TrimStart('\\', '/').Replace('\\', '/');
                            if (string.IsNullOrEmpty(rel)) continue;
                            ZipArchiveEntry entry = arc.CreateEntry(rel, CompressionLevel.Fastest);
                            using (FileStream rfs = new FileStream(files[i], FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                            using (Stream es = entry.Open())
                            {
                                int n;
                                while ((n = rfs.Read(buf, 0, buf.Length)) > 0)
                                {
                                    totalBytes += n;
                                    if (totalBytes > maxBytes)
                                        throw new IOException("打包目录超过大小限制");
                                    es.Write(buf, 0, n);
                                }
                            }
                            totalFiles++;
                        }
                    }
                    string[] dirs = null;
                    try { dirs = Directory.GetDirectories(cur); } catch (Exception) { }
                    if (dirs != null)
                    {
                        for (int i = 0; i < dirs.Length; i++)
                        {
                            try
                            {
                                if ((File.GetAttributes(dirs[i]) & FileAttributes.ReparsePoint) != 0) continue;
                                queue.Enqueue(dirs[i]);
                            }
                            catch (Exception) { }
                        }
                    }
                }
            }
        }

        /// <summary>
        /// 为一份传入文件夹选一个不冲突的桌面根目录。同一批（30 秒内连续到达）沿用同一个根；
        /// 新的一次传输若桌面已有同名目录，则整份落到 "名字 (n)"（F10）。
        /// </summary>
        string ResolveFolderRoot(string root)
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            lock (folderRoots)
            {
                FolderRootInfo info;
                if (folderRoots.TryGetValue(root, out info) &&
                    (DateTime.UtcNow - info.UsedUtc).TotalSeconds < 30)
                {
                    info.UsedUtc = DateTime.UtcNow;
                    return info.Name;
                }
                string actual = root;
                string candidate = Path.Combine(desktop, actual);
                int n = 1;
                while (Directory.Exists(candidate) || File.Exists(candidate))
                {
                    actual = root + " (" + (n++) + ")";
                    candidate = Path.Combine(desktop, actual);
                }
                info = new FolderRootInfo();
                info.Name = actual;
                info.UsedUtc = DateTime.UtcNow;
                folderRoots[root] = info;
                if (!string.Equals(actual, root, StringComparison.Ordinal))
                    Log.Info("chat folder root: " + root + " -> " + actual);
                return actual;
            }
        }

        void BeginReceive(byte[] p)
        {
            // 续传启用时保留旧 .part；暂停续传期间不应复用，直接清掉
            AbortReceive(ChatProtocol.ResumeSupported);
            if (p.Length < 15) return;
            int id = ChatFrames.GetU32(p, 0);
            int nameLen = ChatFrames.GetU16(p, 5);
            if (p.Length < 7 + nameLen + 8) return;
            string name = Encoding.UTF8.GetString(p, 7, nameLen);
            long size = ChatFrames.GetU64(p, 7 + nameLen);
            if (size < 0 || size > ChatProtocol.MaxFileSize)
            {
                SendFrame(ChatProtocol.TypeFileError, ChatFrames.BuildError(id, "文件超过 4GB"));
                hub.OnReceiveFailed(id, name, "文件超过 4GB");
                return;
            }
            string safeName = ChatFiles.SafeName(name);
            int[] drop = null;
            lock (drops) drops.TryGetValue(id, out drop);
            string relPath = null;
            lock (relPaths) relPaths.TryGetValue(id, out relPath);
            string baseDir;
            if (!string.IsNullOrEmpty(relPath))
            {
                // 递归目录：落到当前用户桌面下并保持目录树；绝对路径/UNC/ADS 一律拒绝
                string relDir = Path.GetDirectoryName(relPath.Replace('/', '\\')) ?? "";
                // 顶层目录同名时整份换新根（保留内部相对路径），而不是逐个文件改名（F10）。
                string[] rootParts = relDir.Split(
                    new char[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                if (rootParts.Length > 0)
                {
                    string actual = ResolveFolderRoot(rootParts[0]);
                    if (rootParts.Length > 1)
                        relDir = actual + "\\" + string.Join("\\",
                            rootParts, 1, rootParts.Length - 1);
                    else
                        relDir = actual;
                }
                baseDir = ChatFiles.SafeJoinUnder(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), relDir);
                if (baseDir == null)
                {
                    lock (drops) drops.Remove(id);
                    lock (relPaths) relPaths.Remove(id);
                    SendFrame(ChatProtocol.TypeFileError, ChatFrames.BuildError(id, "目标路径不合法"));
                    hub.OnReceiveFailed(id, name, "目标路径不合法");
                    return;
                }
            }
            else
            {
                // 单文件拖放：先落临时目录，收完后在远端光标位置模拟一次拖放
                baseDir = drop != null
                    ? Path.Combine(Path.GetTempPath(), "NewLanVncDrop", id.ToString())
                    : hub.ReceiveDir;
            }
            try
            {
                Directory.CreateDirectory(baseDir);
                recvName = safeName;

                // 续传判定：同名 .part 存在、长度在 (0,size) 之间、且 .meta 记录的原大小一致
                long offset = 0;
                string target = Path.Combine(baseDir, safeName);
                string targetPart = target + ".part";
                if (ChatProtocol.ResumeSupported && peerVersion >= 2 && File.Exists(targetPart))
                {
                    long partLen = new FileInfo(targetPart).Length;
                    if (partLen > 0 && partLen < size && MetaMatches(targetPart, size)) offset = partLen;
                    else { TryDelete(targetPart); TryDelete(targetPart + ".meta"); }
                }

                // 只有从头接收才确认（续传说明上次已经确认过这个文件）；N01-5 如实展示实际落盘位置
                string confirmDest = drop != null ? "远端拖放目标窗口或桌面" : baseDir;
                if (offset == 0 && !hub.ConfirmReceive(safeName, size, confirmDest))
                {
                    lock (drops) drops.Remove(id);
                    lock (relPaths) relPaths.Remove(id);
                    SendFrame(ChatProtocol.TypeFileError, ChatFrames.BuildError(id, "对方拒绝接收文件"));
                    hub.OnReceiveFailed(id, safeName, "已拒绝接收");
                    return;
                }

                if (offset > 0)
                {
                    recvFinal = target;
                    recvPart = targetPart;
                }
                else
                {
                    recvFinal = ChatFiles.UniquePath(baseDir, recvName);
                    recvPart = recvFinal + ".part";
                }

                recvStream = new FileStream(recvPart,
                    offset > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None);
                recvId = id;
                recvSize = size;
                recvWritten = offset;
                lastAck = 0;
                WriteMeta(recvPart, size);
                if (ChatProtocol.ResumeSupported && peerVersion >= 2)
                    SendFrame(ChatProtocol.TypeFileResume, ChatFrames.BuildResume(id, offset));
                hub.OnReceiveBegin(id, recvName, size);
            }
            catch (Exception e)
            {
                recvId = -1;
                lock (drops) drops.Remove(id);
                lock (relPaths) relPaths.Remove(id);
                hub.OnReceiveFailed(id, name, e.Message);
                SendFrame(ChatProtocol.TypeFileError, ChatFrames.BuildError(id, e.Message));
            }
        }

        /// <summary>.part 旁边的元数据只记原文件大小，避免"同名不同文件"被错误续传。</summary>
        static bool MetaMatches(string part, long size)
        {
            try
            {
                string meta = part + ".meta";
                if (!File.Exists(meta)) return false;
                return File.ReadAllText(meta).Trim() == size.ToString();
            }
            catch (Exception) { return false; }
        }

        static void WriteMeta(string part, long size)
        {
            try { File.WriteAllText(part + ".meta", size.ToString()); } catch (Exception) { }
        }

        static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }

        void WriteChunk(byte[] p)
        {
            if (p.Length < 4 || recvStream == null) return;
            int id = ChatFrames.GetU32(p, 0);
            if (id != recvId) return;
            try
            {
                int count = p.Length - 4;
                if (recvWritten + count > recvSize)
                {
                    int rid = recvId;
                    string rname = recvName;
                    AbortReceive();
                    SendFrame(ChatProtocol.TypeFileError, ChatFrames.BuildError(id, "文件超出声明大小，已中止"));
                    hub.OnReceiveFailed(rid, rname, "文件超出声明大小，已中止");
                    return;
                }
                recvStream.Write(p, 4, count);
                recvWritten += count;
                if (recvWritten - lastAck >= 4L * 1024 * 1024)
                {
                    lastAck = recvWritten;
                    SendFrame(ChatProtocol.TypeFileAck, ChatFrames.BuildAck(recvId, recvWritten));
                }
                if (recvWritten * 20 / Math.Max(1, recvSize) != (recvWritten - count) * 20 / Math.Max(1, recvSize))
                    hub.OnReceiveProgress(recvId, recvName, (int)(recvWritten * 100 / Math.Max(1, recvSize)));
            }
            catch (Exception e)
            {
                // 写盘失败必须回报发送端，否则对方会继续推完并显示"已发出"。
                try { SendFrame(ChatProtocol.TypeFileError, ChatFrames.BuildError(id, e.Message)); } catch (Exception) { }
                int rid = recvId;
                string rname = recvName;
                AbortReceive();
                hub.OnReceiveFailed(rid, rname, e.Message);
            }
        }

        void EndReceive(byte[] p)
        {
            if (p.Length < 4 || recvStream == null) return;
            int id = ChatFrames.GetU32(p, 0);
            if (id != recvId) return;
            try
            {
                recvStream.Close();
                recvStream = null;
                if (recvWritten != recvSize)
                {
                    try { if (File.Exists(recvPart)) File.Delete(recvPart); } catch (Exception) { }
                    TryDelete(recvPart + ".meta");
                    lock (drops) drops.Remove(recvId);
                    lock (relPaths) relPaths.Remove(recvId);
                    SendFrame(ChatProtocol.TypeFileError, ChatFrames.BuildU32(recvId));
                    hub.OnReceiveFailed(recvId, recvName,
                        "文件不完整：" + recvWritten + "/" + recvSize + " 字节，已丢弃");
                    return;
                }
                string final = recvFinal;
                if (File.Exists(final)) final = ChatFiles.UniquePath(Path.GetDirectoryName(final), recvName);
                File.Move(recvPart, final);
                TryDelete(recvPart + ".meta");
                // UI-12: 为网络接收落盘的文件打上 MOTW（ZoneId=3）安全标记。
                ChatFiles.ApplyMarkOfTheWeb(final);
                // AG-05: 补齐 receive_done 审计日志。
                Log.Audit("receive_done", "id", recvId, "name", recvName, "size", recvWritten, "path", final);
                SendFrame(ChatProtocol.TypeFileAck, ChatFrames.BuildAck(recvId, recvWritten));
                int[] drop;
                lock (drops) { drops.TryGetValue(recvId, out drop); drops.Remove(recvId); }
                lock (relPaths) relPaths.Remove(recvId);
                if (drop != null) hub.OnDropFile(final, drop[0], drop[1], recvId, this);
                else hub.OnReceiveDone(recvId, recvName, final);
            }
            catch (Exception e)
            {
                // 字节收齐但改名/落盘失败：必须回报发送端，避免对方显示"已发出"就当成保存成功。
                try { SendFrame(ChatProtocol.TypeFileError, ChatFrames.BuildError(id, e.Message)); } catch (Exception) { }
                lock (drops) drops.Remove(id);
                lock (relPaths) relPaths.Remove(id);
                hub.OnReceiveFailed(recvId, recvName, e.Message);
                try { if (File.Exists(recvPart)) File.Delete(recvPart); } catch (Exception) { }
                TryDelete(recvPart + ".meta");
            }
            finally
            {
                recvId = -1;
                recvPart = null;
                recvFinal = null;
                recvName = null;
                recvStream = null;
            }
        }

        void AbortReceive(bool keepPart = false)
        {
            int curId = recvId;
            try { if (recvStream != null) recvStream.Close(); } catch (Exception) { }
            recvStream = null;
            if (!keepPart)
            {
                try { if (recvPart != null && File.Exists(recvPart)) File.Delete(recvPart); } catch (Exception) { }
                try { if (recvPart != null && File.Exists(recvPart + ".meta")) File.Delete(recvPart + ".meta"); } catch (Exception) { }
            }
            if (curId >= 0)
            {
                lock (drops) drops.Remove(curId);
                lock (relPaths) relPaths.Remove(curId);
            }
            recvId = -1;
            recvPart = null;
            recvFinal = null;
            recvName = null;
        }
    }
}
