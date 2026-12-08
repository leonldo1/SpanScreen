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

        public static bool OpenFolder(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (HasUnsafeChars(path)) return false;
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception) { return false; }
            if (HasUnsafeChars(full)) return false;

            if (full.StartsWith("\\\\", StringComparison.Ordinal))
            {
                Uri unc;
                if (!Uri.TryCreate(full, UriKind.Absolute, out unc) || !unc.IsUnc) return false;
                if (string.IsNullOrEmpty(unc.Host) || unc.Segments.Length < 2) return false;
            }
            else if (!Directory.Exists(full))
            {
                return false;
            }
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
