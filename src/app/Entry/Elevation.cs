using System;
using System.Runtime.InteropServices;

namespace NewLanVnc.Entry
{
    /// <summary>
    /// 以管理员身份重新拉起本程序（方案 B 的提权入口）。
    ///
    /// 用 ShellExecuteEx + lpVerb="runas" 触发 UAC，与控制端 VddElevation 的做法一致。
    /// 角色参数只来自下面的枚举，映射成编译期常量字符串，不拼接任何外部输入。
    /// </summary>
    internal static class Elevation
    {
        const uint SEE_MASK_NOCLOSEPROCESS = 0x00000040;
        const int ERROR_CANCELLED = 1223;

        /// <summary>需要提权执行的角色。</summary>
        internal enum Role
        {
            /// <summary>方案 B：安装/启动协助服务。</summary>
            AssistStart,
            /// <summary>方案 B：停止协助服务。</summary>
            AssistStop,
            /// <summary>方案 B：延长 24 小时（写 ProgramData 的 assist.state）。</summary>
            AssistExtend,
            /// <summary>卸载服务（设置窗里触发）。</summary>
            UninstallService
        }

        internal enum Result { Started, Cancelled, Failed }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHELLEXECUTEINFO
        {
            public int cbSize;
            public uint fMask;
            public IntPtr hwnd;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpVerb;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpFile;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpParameters;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpDirectory;
            public int nShow;
            public IntPtr hInstApp;
            public IntPtr lpIDList;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpClass;
            public IntPtr hkeyClass;
            public uint dwHotKey;
            public IntPtr hIcon;
            public IntPtr hProcess;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO lpExecInfo);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

        static string RoleArguments(Role role)
        {
            switch (role)
            {
                case Role.AssistStart: return "--assist-start";
                case Role.AssistStop: return "--assist-stop";
                case Role.AssistExtend: return "--assist-extend";
                case Role.UninstallService: return "--uninstall-service";
                default: return "";
            }
        }

        /// <summary>以管理员身份运行本程序并带上角色参数；不等待它退出。</summary>
        internal static Result RunSelf(Role role, out string error)
        {
            error = null;
            SHELLEXECUTEINFO info = new SHELLEXECUTEINFO();
            info.cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO));
            info.fMask = SEE_MASK_NOCLOSEPROCESS;
            info.lpVerb = "runas";
            info.lpFile = System.Windows.Forms.Application.ExecutablePath;
            info.lpParameters = RoleArguments(role);
            info.nShow = 0;

            if (ShellExecuteEx(ref info))
            {
                if (info.hProcess != IntPtr.Zero) CloseHandle(info.hProcess);
                return Result.Started;
            }

            int code = Marshal.GetLastWin32Error();
            if (code == ERROR_CANCELLED) return Result.Cancelled;
            error = "Windows 错误码 " + code;
            return Result.Failed;
        }

        /// <summary>以管理员身份重新拉起自己，参数原样透传（启动即提权用）。</summary>
        internal static Result RunSelfWithArgs(string args, out string error)
        {
            error = null;
            SHELLEXECUTEINFO info = new SHELLEXECUTEINFO();
            info.cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO));
            info.fMask = SEE_MASK_NOCLOSEPROCESS;
            info.lpVerb = "runas";
            info.lpFile = System.Windows.Forms.Application.ExecutablePath;
            info.lpParameters = args ?? "";
            info.nShow = 1;
            if (ShellExecuteEx(ref info))
            {
                if (info.hProcess != IntPtr.Zero) CloseHandle(info.hProcess);
                return Result.Started;
            }
            int code = Marshal.GetLastWin32Error();
            if (code == ERROR_CANCELLED) return Result.Cancelled;
            error = "Windows 错误码 " + code;
            return Result.Failed;
        }

        /// <summary>以管理员身份运行本程序并等它退出（用于 --assist-start / --assist-stop）。</summary>
        internal static Result RunSelfAndWait(Role role, int timeoutMs, out int exitCode, out string error)
        {
            return RunSelfAndWait(role, null, timeoutMs, out exitCode, out error);
        }

        /// <summary>同上，但可以追加参数（只接受调用方构造的整数，不接受自由文本）。</summary>
        internal static Result RunSelfAndWait(Role role, string extraArgs, int timeoutMs,
            out int exitCode, out string error)
        {
            exitCode = -1;
            error = null;
            SHELLEXECUTEINFO info = new SHELLEXECUTEINFO();
            info.cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO));
            info.fMask = SEE_MASK_NOCLOSEPROCESS;
            info.lpVerb = "runas";
            info.lpFile = System.Windows.Forms.Application.ExecutablePath;
            string args = RoleArguments(role);
            if (!string.IsNullOrEmpty(extraArgs)) args = args + " " + extraArgs;
            info.lpParameters = args;
            info.nShow = 0;

            if (!ShellExecuteEx(ref info))
            {
                int win = Marshal.GetLastWin32Error();
                if (win == ERROR_CANCELLED) return Result.Cancelled;
                error = "Windows 错误码 " + win;
                return Result.Failed;
            }
            if (info.hProcess != IntPtr.Zero)
            {
                if (WaitForSingleObject(info.hProcess, (uint)timeoutMs) == 0)
                {
                    uint code;
                    if (GetExitCodeProcess(info.hProcess, out code)) exitCode = (int)code;
                }
                CloseHandle(info.hProcess);
            }
            return Result.Started;
        }
    }
}
