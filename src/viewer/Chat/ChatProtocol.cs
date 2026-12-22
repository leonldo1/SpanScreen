using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace NewLanVncViewer
{
    internal static class ChatProtocol
    {
        // v1 = 不支持续传（当前发布版本）；v2 = 只知道文件名+大小的不安全续传（已废弃）；
        // v3 = 内容哈希续传（V5.2 再启用）。
        //
        // 这里宣告 1 是**两端协商手段**：旧版(v2)读到 1 就不会向 .part 追加；
        // 同时本端所有续传判断都带 ResumeSupported，避免对端是 v2 时自己又走进旧分支。
        public const int Version = 1;

        /// <summary>
        /// 本版是否参与断点续传。v2 的续传只比"文件名 + 大小"，同名同大小但内容变化会拼接，
        /// 属数据损坏风险，因此暂停；V5.2 用内容哈希 + 接收端校验通过后再改名的方式恢复。
        /// </summary>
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
        public const byte TypeFileResume = 0x26;   // [id u32][offset u64]：接收端告诉发送端从哪继续
        public const byte TypeFileDrop = 0x27;     // [id u32][x i32][y i32]：拖到远程画面的落点
        public const byte TypeFileDropResult = 0x28; // [id u32][result u8][msg...]：被控端执行拖放的结果
        public const byte TypeShellOpen = 0x29;      // [kind u8][utf8 地址]：在远端打开浏览器/资源管理器
        public const byte TypeFileRelPath = 0x2A;    // [id u32][utf8 相对路径]：递归传目录时的目标子路径
        public const byte TypeDragOutProbe = 0x2B;   // 空载荷：控制端请求探测"远端正在拖什么"
        public const byte TypeDragOutFiles = 0x2C;   // [count u16] + 每个 [len u16][utf8 路径]
        public const byte TypeFilePull = 0x2D;       // [count u16] + 每个 [len u16][utf8 远端完整路径]
        public const byte TypeFileRead = 0x2E;       // [id u32][offset u64][len u32][utf8 路径]：按偏移读块
        public const byte TypeFileReadResult = 0x2F; // [id u32][offset u64][data]
        public const byte TypePing = 0x30;
        public const byte TypePong = 0x31;
        // [utf8 相对目录]：拖文件夹时先建目录树（mkdir 幂等），空目录也能保留。
        public const byte TypeMakeDir = 0x33;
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

        public static byte[] BuildClose(byte reason)
        {
            return new byte[] { reason };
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

        public static byte[] BuildResume(int id, long offset)
        {
            byte[] b = new byte[12];
            b[0] = (byte)(id >> 24); b[1] = (byte)(id >> 16); b[2] = (byte)(id >> 8); b[3] = (byte)id;
            for (int i = 0; i < 8; i++) b[4 + i] = (byte)(offset >> (56 - i * 8));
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

        /// <summary>结果：0=成功(Copy/Move)、1=目标拒收、2=超时、3=失败。</summary>
        public static byte[] BuildDropResult(int id, byte result, string message)
        {
            byte[] m = Encoding.UTF8.GetBytes(message ?? "");
            byte[] b = new byte[5 + m.Length];
            b[0] = (byte)(id >> 24); b[1] = (byte)(id >> 16); b[2] = (byte)(id >> 8); b[3] = (byte)id;
            b[4] = result;
            m.CopyTo(b, 5);
            return b;
        }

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
                // 完整路径：控制端按偏移读块时用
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
            // P3-04(e): 先移除 RLO 等 Unicode 双向欺骗控制符与低位控制符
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
                // P1-06: 超长截断后必须再次剥离尾随点号和空格，防止截出 "...exe " 绕过高危确认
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
                    Log.Write("MOTW open failed (err=" + Marshal.GetLastWin32Error() + "): " + Path.GetFileName(filePath));
                    return false;
                }
                byte[] content = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
                uint written;
                bool ok = WriteFile(h, content, (uint)content.Length, out written, IntPtr.Zero)
                    && written == (uint)content.Length;
                if (!ok)
                    Log.Write("MOTW write incomplete (err=" + Marshal.GetLastWin32Error() + "): " + Path.GetFileName(filePath));
                return ok;
            }
            catch (Exception e)
            {
                Log.Write("MOTW exception: " + e.Message);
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

        /// <summary>
        /// 可执行类型或超过 10MB 的文件，接收前需要用户确认。
        /// 与被控端 ChatFiles.NeedsConfirm 是**同一策略的两份拷贝**（两端目录要能独立分发，故不共用源文件）：
        /// 改扩展名清单或阈值时必须两边同步，`新被控端-CSharp\tests\check_shared_policy.py` 会比对。
        /// </summary>
        public static bool NeedsConfirm(string name, long size)
        {
            if (size > 10L * 1024 * 1024) return true;
            // P1-06: 校验前强制剥离尾随空格和点号，防止调用方传入未规范化名称绕过
            string norm = StripBidiAndControls(name ?? "").Trim().TrimEnd('.', ' ');
            string e = Path.GetExtension(norm).ToLowerInvariant();
            // P1-07: 覆盖全部 Windows 常见可执行/脚本/快捷/控制面板/帮助/镜像高危扩展名（与被控端严格同步）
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

        public static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024 / 1024).ToString("0.##") + " GB";
            if (bytes >= 1024L * 1024) return (bytes / 1024.0 / 1024).ToString("0.##") + " MB";
            if (bytes >= 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
            return bytes + " B";
        }

        public static string ReceiveDir
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LAN-VNC接收");
            }
        }
    }
}
