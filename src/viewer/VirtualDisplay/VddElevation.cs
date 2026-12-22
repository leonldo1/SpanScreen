using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace NewLanVncViewer
{
    /// <summary>首次安装 VDD 时触发一次 UAC；驱动包已内嵌，不联网。</summary>
    internal static class VddElevation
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
        static extern uint WaitForSingleObject(IntPtr handle, uint ms);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetExitCodeProcess(IntPtr process, out uint code);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr handle);

        const uint SEE_MASK_NOCLOSEPROCESS = 0x00000040;
        const uint WAIT_TIMEOUT = 258;

        public static bool Install(out string error, out bool rebootRequired)
        {
            error = "";
            rebootRequired = false;
            try
            {
                if (VddInstaller.IsAdmin)
                {
                    bool rb;
                    if (!VddInstaller.Install(out rb, out error)) return false;
                    rebootRequired = rb;
                    return true;
                }

                string self = Process.GetCurrentProcess().MainModule.FileName;
                SHELLEXECUTEINFO info = new SHELLEXECUTEINFO();
                info.cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO));
                info.fMask = SEE_MASK_NOCLOSEPROCESS;
                info.lpVerb = "runas";
                info.lpFile = self;
                info.lpParameters = "--vdd-install";
                info.nShow = 0;
                if (!ShellExecuteEx(ref info))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == 1223) error = "已取消管理员授权";
                    else error = new Win32Exception(err).Message;
                    return false;
                }
                try
                {
                    uint wait = WaitForSingleObject(info.hProcess, 180000);
                    if (wait == WAIT_TIMEOUT)
                    {
                        error = "驱动安装超时";
                        return false;
                    }
                    uint code;
                    GetExitCodeProcess(info.hProcess, out code);
                    if (code != 0)
                    {
                        error = ReadInstallError();
                        return false;
                    }
                    rebootRequired = ReadReboot();
                    return true;
                }
                finally { CloseHandle(info.hProcess); }
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        /// <summary>重新启用/重载已安装的 MttVDD 设备（用于设备曾被手动禁用后自动唤醒）。</summary>
        public static bool Reload(out string error)
        {
            error = "";
            try
            {
                if (VddInstaller.IsAdmin)
                    return VddInstaller.Reload(out error);

                string self = Process.GetCurrentProcess().MainModule.FileName;
                SHELLEXECUTEINFO info = new SHELLEXECUTEINFO();
                info.cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO));
                info.fMask = SEE_MASK_NOCLOSEPROCESS;
                info.lpVerb = "runas";
                info.lpFile = self;
                info.lpParameters = "--vdd-reload";
                info.nShow = 0;
                if (!ShellExecuteEx(ref info))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == 1223) error = "已取消管理员授权";
                    else error = new Win32Exception(err).Message;
                    return false;
                }
                try
                {
                    uint wait = WaitForSingleObject(info.hProcess, 60000);
                    if (wait == WAIT_TIMEOUT)
                    {
                        error = "唤醒虚拟显示设备超时";
                        return false;
                    }
                    uint code;
                    GetExitCodeProcess(info.hProcess, out code);
                    if (code != 0)
                    {
                        error = ReadResultError("vddreload.txt", "唤醒虚拟显示设备失败");
                        return false;
                    }
                    return true;
                }
                finally { CloseHandle(info.hProcess); }
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        static string ReadResultError(string fileName, string fallback)
        {
            try
            {
                string path = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                    "NewLanVNC", fileName);
                if (!File.Exists(path)) return fallback;
                foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                    if (line.StartsWith("error=", StringComparison.Ordinal) && line.Length > 6)
                        return line.Substring(6);
            }
            catch (Exception) { }
            return fallback;
        }

        static string ReadInstallError()
        {
            return ReadResultError("vddinstall.txt", "驱动安装失败");
        }

        static bool ReadReboot()
        {
            try
            {
                string path = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                    "NewLanVNC", "vddinstall.txt");
                if (!File.Exists(path)) return false;
                foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                    if (line == "reboot=True") return true;
            }
            catch (Exception) { }
            return false;
        }
    }
}
