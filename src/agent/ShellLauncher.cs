using System;
using System.IO;
using System.Runtime.InteropServices;

namespace NewLanVnc
{
    /// <summary>
    /// 用 ShellExecuteEx 打开 URL / 目录 / 文件，避免拼接 explorer.exe 命令行。
    /// 只接受 http(s) URL、存在的本地目录/文件，或结构合法的 UNC 目录。
    /// </summary>
    internal static class ShellLauncher
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHELLEXECUTEINFO
        {
            public int cbSize;
            public uint fMask;
            public IntPtr hwnd;
            public string lpVerb;
            public string lpFile;
            public string lpParameters;
            public string lpDirectory;
            public int nShow;
            public IntPtr hInstApp;
            public IntPtr lpIDList;
            public string lpClass;
            public IntPtr hkeyClass;
            public uint dwHotKey;
            public IntPtr hIcon;
            public IntPtr hProcess;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO info);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr handle);

        const int SW_SHOWNORMAL = 1;
        const uint SEE_MASK_NOCLOSEPROCESS = 0x00000040;
        const uint SEE_MASK_FLAG_NO_UI = 0x00000400;

        public static bool OpenUrl(string url)
        {
            Uri uri;
            if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
            if (HasUnsafeChars(url) || HasUnsafeChars(uri.AbsoluteUri)) return false;
            return ShellOpen(uri.AbsoluteUri, null);
        }

        /// <summary>
        /// 校验并规范化纯 UNC 服务器根路径（如 \\fileserver 或 \\10.0.0.10）。
        /// 服务器根路径只列共享目录，不能指向可执行文件；严格限制主机名字符防止注入。
        /// </summary>
        public static bool TryNormalizeUncServerRoot(string path, out string normalized)
        {
            normalized = null;
            if (string.IsNullOrEmpty(path)) return false;
            string s = path.Trim();
            if (!s.StartsWith("\\\\", StringComparison.Ordinal)) return false;
            string rest = s.Substring(2);
            if (rest.EndsWith("\\", StringComparison.Ordinal))
                rest = rest.Substring(0, rest.Length - 1);
            if (rest.Length == 0 || rest.Length > 253) return false;
            if (rest.IndexOf('\\') >= 0 || rest.IndexOf('/') >= 0) return false;
            if (rest[0] == '.' || rest[0] == '-' || rest[rest.Length - 1] == '.' || rest[rest.Length - 1] == '-')
                return false;
            if (rest.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
            for (int i = 0; i < rest.Length; i++)
            {
                char c = rest[i];
                bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                          (c >= '0' && c <= '9') || c == '-' || c == '.';
                if (!ok) return false;
            }
            normalized = "\\\\" + rest;
            return true;
        }

        public static bool OpenFolder(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (HasUnsafeChars(path) || path.IndexOf('"') >= 0) return false;
            string trimmed = path.Trim();
            if (trimmed.StartsWith("/", StringComparison.Ordinal) ||
                trimmed.StartsWith("-", StringComparison.Ordinal)) return false;

            // AG-02: 默认彻底禁止打开 UNC 路径（\\server\... 或 //server/...），防止 WebDAV/SMB TOCTOU 远程代码执行与 NTLMv2 凭据外泄。
            if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) ||
                trimmed.StartsWith("//", StringComparison.Ordinal)) return false;

            string full;
            try { full = Path.GetFullPath(trimmed); }
            catch (Exception) { return false; }
            if (HasUnsafeChars(full) || full.IndexOf('"') >= 0) return false;
            if (full.StartsWith("\\\\", StringComparison.Ordinal)) return false;
            if (File.Exists(full) || !Directory.Exists(full)) return false;
            try
            {
                FileAttributes attrs = File.GetAttributes(full);
                if ((attrs & FileAttributes.Directory) == 0) return false;
            }
            catch (Exception) { return false; }

            // 通过 explorer.exe 直接打开本地已验证目录，避免经文件关联误执行可执行文件。
            string explorer = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (File.Exists(explorer))
                return ShellOpen(explorer, "\"" + full + "\"");
            return ShellOpen(full, null);
        }

        public static bool OpenFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception) { return false; }
            if (HasUnsafeChars(full) || !File.Exists(full)) return false;
            return ShellOpen(full, null);
        }

        public static bool SelectInExplorer(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception) { return false; }
            if (HasUnsafeChars(full) || full.IndexOf('"') >= 0 || !File.Exists(full)) return false;
            string explorer = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!File.Exists(explorer)) return false;
            return ShellOpen(explorer, "/select,\"" + full + "\"");
        }

        static bool ShellOpen(string file, string parameters)
        {
            try
            {
                SHELLEXECUTEINFO info = new SHELLEXECUTEINFO();
                info.cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO));
                info.fMask = 0;
                info.lpVerb = "open";
                info.lpFile = file;
                info.lpParameters = parameters;
                info.nShow = SW_SHOWNORMAL;
                bool ok = ShellExecuteEx(ref info);
                if (info.hProcess != IntPtr.Zero)
                {
                    try { CloseHandle(info.hProcess); } catch (Exception) { }
                }
                return ok;
            }
            catch (Exception) { return false; }
        }

        /// <summary>以提升权限重新启动自身（UAC）。返回 false 时 errorCode 为 Win32 错误码。</summary>
        public static bool RunAs(string exe, string arguments, out int errorCode)
        {
            errorCode = 0;
            if (string.IsNullOrEmpty(exe)) return false;
            string full;
            try { full = Path.GetFullPath(exe); }
            catch (Exception) { return false; }
            if (!File.Exists(full) || HasUnsafeChars(full) || full.IndexOf('"') >= 0) return false;
            if (arguments != null && HasUnsafeChars(arguments)) return false;
            try
            {
                SHELLEXECUTEINFO info = new SHELLEXECUTEINFO();
                info.cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO));
                info.fMask = SEE_MASK_NOCLOSEPROCESS | SEE_MASK_FLAG_NO_UI;
                info.lpVerb = "runas";
                info.lpFile = full;
                info.lpParameters = arguments;
                info.nShow = SW_SHOWNORMAL;
                if (!ShellExecuteEx(ref info))
                {
                    errorCode = Marshal.GetLastWin32Error();
                    return false;
                }
                if (info.hProcess != IntPtr.Zero)
                {
                    try { CloseHandle(info.hProcess); } catch (Exception) { }
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        static bool HasUnsafeChars(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c < 0x20 || c == '\0') return true;
            }
            return false;
        }
    }
}
