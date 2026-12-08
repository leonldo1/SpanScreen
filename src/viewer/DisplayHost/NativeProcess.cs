using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace NewLanVncViewer
{
    /// <summary>
    /// 只用于启动/停止我们自己释放的 TightVNC 引擎：直接 CreateProcess，
    /// 不经过 shell；exe 路径来自内置资源，参数是常量。
    /// </summary>
    internal sealed class NativeProcess : IDisposable
    {
        IntPtr hProcess;
        public int Pid { get; private set; }
        public IntPtr Handle { get { return hProcess; } }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateProcess(string applicationName, string commandLine,
            IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles,
            uint creationFlags, IntPtr environment, string currentDirectory,
            ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool TerminateProcess(IntPtr process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr handle);

        const uint CREATE_NO_WINDOW = 0x08000000;
        const uint WAIT_OBJECT_0 = 0;
        const uint WAIT_TIMEOUT = 258;

        public static NativeProcess Start(string exe, string arguments)
        {
            // exe 由本程序释放到 LocalAppData；仍做一次基本路径校验，防止异常路径。
            string full = Path.GetFullPath(exe);
            if (full.IndexOf('"') >= 0 || full.IndexOf('\r') >= 0 || full.IndexOf('\n') >= 0)
                throw new InvalidOperationException("引擎路径非法");
            if (string.IsNullOrEmpty(arguments) || arguments.IndexOf('\r') >= 0 ||
                arguments.IndexOf('\n') >= 0)
                throw new InvalidOperationException("引擎参数非法");

            STARTUPINFO si = new STARTUPINFO();
            si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
            si.dwFlags = 0x00000001;   // STARTF_USESHOWWINDOW
            si.wShowWindow = 0;        // SW_HIDE
            PROCESS_INFORMATION pi;
            string commandLine = "\"" + full + "\" " + arguments;
            if (!CreateProcess(full, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                CREATE_NO_WINDOW, IntPtr.Zero, Path.GetDirectoryName(full), ref si, out pi))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "启动引擎失败");
            try { CloseHandle(pi.hThread); } catch (Exception) { }
            NativeProcess p = new NativeProcess();
            p.hProcess = pi.hProcess;
            p.Pid = pi.dwProcessId;
            return p;
        }

        public bool HasExited
        {
            get
            {
                if (hProcess == IntPtr.Zero) return true;
                uint r = WaitForSingleObject(hProcess, 0);
                return r == WAIT_OBJECT_0;
            }
        }

        public bool WaitForExit(int milliseconds)
        {
            if (hProcess == IntPtr.Zero) return true;
            return WaitForSingleObject(hProcess, (uint)Math.Max(0, milliseconds)) == WAIT_OBJECT_0;
        }

        public void Kill()
        {
            if (hProcess == IntPtr.Zero) return;
            try { TerminateProcess(hProcess, 1); } catch (Exception) { }
            WaitForExit(3000);
        }

        public void Dispose()
        {
            if (hProcess != IntPtr.Zero)
            {
                try { CloseHandle(hProcess); } catch (Exception) { }
                hProcess = IntPtr.Zero;
            }
        }
    }
}
