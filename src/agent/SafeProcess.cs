using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace NewLanVnc
{
    /// <summary>
    /// 只用于启动本机受控程序（自己释放的引擎、netsh、sc 等）：
    /// 直接 CreateProcess，不经过 shell；路径必须是已存在的绝对路径，参数不允许换行/NUL。
    /// </summary>
    internal sealed class SafeProcess : IDisposable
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
        static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool TerminateProcess(IntPtr process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr handle);

        const uint CREATE_NO_WINDOW = 0x08000000;
        const uint WAIT_OBJECT_0 = 0;
        const uint WAIT_TIMEOUT = 258;

        public static SafeProcess StartHidden(string exe, string arguments)
        {
            if (string.IsNullOrEmpty(exe)) throw new ArgumentException("可执行文件为空", "exe");
            string full = Path.GetFullPath(exe);
            if (!File.Exists(full)) throw new FileNotFoundException("可执行文件不存在", full);
            if (full.IndexOf('"') >= 0 || full.IndexOf('\r') >= 0 ||
                full.IndexOf('\n') >= 0 || full.IndexOf('\0') >= 0)
                throw new InvalidOperationException("可执行文件路径非法");
            if (arguments == null) arguments = "";
            if (arguments.IndexOf('\r') >= 0 || arguments.IndexOf('\n') >= 0 ||
                arguments.IndexOf('\0') >= 0)
                throw new InvalidOperationException("程序参数非法");

            STARTUPINFO si = new STARTUPINFO();
            si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
            si.dwFlags = 0x00000001;   // STARTF_USESHOWWINDOW
            si.wShowWindow = 0;        // SW_HIDE
            PROCESS_INFORMATION pi;
            string commandLine = "\"" + full + "\"" +
                (arguments.Length > 0 ? " " + arguments : "");
            if (!CreateProcess(full, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                CREATE_NO_WINDOW, IntPtr.Zero, Path.GetDirectoryName(full), ref si, out pi))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "启动进程失败");
            try { CloseHandle(pi.hThread); } catch (Exception) { }
            SafeProcess p = new SafeProcess();
            p.hProcess = pi.hProcess;
            p.Pid = pi.dwProcessId;
            return p;
        }

        /// <summary>启动并等待；返回退出码，超时则 kill 后返回 -1。</summary>
        public static int RunHidden(string exe, string arguments, int timeoutMs)
        {
            using (SafeProcess p = StartHidden(exe, arguments))
            {
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch (Exception) { }
                    return -1;
                }
                return p.ExitCode;
            }
        }

        public bool HasExited
        {
            get
            {
                if (hProcess == IntPtr.Zero) return true;
                return WaitForSingleObject(hProcess, 0) == WAIT_OBJECT_0;
            }
        }

        public bool WaitForExit(int milliseconds)
        {
            if (hProcess == IntPtr.Zero) return true;
            uint r = WaitForSingleObject(hProcess, (uint)Math.Max(0, milliseconds));
            if (r == WAIT_TIMEOUT) return false;
            return r == WAIT_OBJECT_0;
        }

        public int ExitCode
        {
            get
            {
                if (hProcess == IntPtr.Zero) return -1;
                uint code;
                return GetExitCodeProcess(hProcess, out code) ? unchecked((int)code) : -1;
            }
        }

        public void Kill()
        {
            if (hProcess == IntPtr.Zero) return;
            try { TerminateProcess(hProcess, 1); } catch (Exception) { }
            WaitForExit(3000);
        }

        ~SafeProcess()
        {
            Dispose(false);
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        void Dispose(bool disposing)
        {
            IntPtr h = System.Threading.Interlocked.Exchange(ref hProcess, IntPtr.Zero);
            if (h != IntPtr.Zero)
            {
                try { CloseHandle(h); } catch (Exception) { }
            }
        }
    }
}
