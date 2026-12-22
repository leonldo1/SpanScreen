using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace NewLanVnc
{
    /// <summary>
    /// 服务端把“登录屏聊天”助手启动到当前控制台会话的 Winlogon 安全桌面。
    /// 仅文字聊天；文件/剪贴板在登录屏不可用。
    /// </summary>
    internal static class LogonChatLauncher
    {
        public const int PortOffset = 200;   // 16020 + 200 + session

        public static int PortForSession(int session)
        {
            return ServicePaths.AgentPortBase + PortOffset + session;
        }

        public static string ExitEventName(int session)
        {
            return @"Global\NewLanVncLogonChatExit_" + session;
        }

        public static string MutexName(int session)
        {
            return @"Global\NewLanVncLogonChat_" + session;
        }

        /// <summary>当前会话是否在登录/锁屏安全桌面（LogonUI 正在运行）。</summary>
        public static bool IsSecureDesktopSession(int session)
        {
            if (session <= 0) return false;
            Process[] list = null;
            try
            {
                list = Process.GetProcessesByName("LogonUI");
                for (int i = 0; i < list.Length; i++)
                {
                    try { if (list[i].SessionId == session) return true; }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
            finally
            {
                if (list != null)
                    for (int i = 0; i < list.Length; i++)
                        try { list[i].Dispose(); } catch (Exception) { }
            }
            return false;
        }

        public static void SignalSessionExit(int session)
        {
            try
            {
                using (EventWaitHandle ev = EventWaitHandle.OpenExisting(ExitEventName(session)))
                    ev.Set();
            }
            catch (Exception) { }
        }

        public static void SignalActiveExit()
        {
            uint session = AgentLauncher.ResolveSession();
            if (session != 0xFFFFFFFF) SignalSessionExit((int)session);
        }

        /// <summary>
        /// 以 SYSTEM 身份在当前控制台会话的 Winlogon 桌面启动助手。
        /// 需要服务进程具备 SeTcbPrivilege/SeAssignPrimaryTokenPrivilege 等权限；
        /// 失败只记日志，调用方回退到普通错误。
        /// </summary>
        public static bool Start(int session)
        {
            if (session <= 0) return false;
            IntPtr processToken = IntPtr.Zero;
            IntPtr dupToken = IntPtr.Zero;
            IntPtr env = IntPtr.Zero;
            try
            {
                string exe = File.Exists(ServicePaths.InstalledExe)
                    ? ServicePaths.InstalledExe : ServicePaths.CurrentExe;
                if (!File.Exists(exe)) return false;

                EnablePrivilege("SeTcbPrivilege");
                EnablePrivilege("SeAssignPrimaryTokenPrivilege");
                EnablePrivilege("SeIncreaseQuotaPrivilege");

                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_DUPLICATE | TOKEN_QUERY, out processToken))
                {
                    Log.Info("logon chat: OpenProcessToken " + Marshal.GetLastWin32Error());
                    return false;
                }
                if (!DuplicateTokenEx(processToken, TOKEN_ALL_ACCESS, IntPtr.Zero,
                    SecurityImpersonation, TokenPrimary, out dupToken))
                {
                    Log.Info("logon chat: DuplicateTokenEx " + Marshal.GetLastWin32Error());
                    return false;
                }
                int sid = session;
                if (!SetTokenInformation(dupToken, TokenSessionId, ref sid, sizeof(int)))
                {
                    Log.Info("logon chat: SetTokenInformation session " + Marshal.GetLastWin32Error());
                    return false;
                }

                string token = RegStore.ReadAgentToken();
                if (string.IsNullOrEmpty(token)) return false;

                STARTUPINFO si = new STARTUPINFO();
                si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                si.lpDesktop = "winsta0\\Winlogon";
                PROCESS_INFORMATION pi;
                string cmd = "\"" + exe + "\" --logon-chat";

                IntPtr envToken = IntPtr.Zero;
                try
                {
                    // AG-10: 使用独立环境块传递令牌，禁止读写进程全局环境变量导致并发竞态或子进程泄露。
                    CreateEnvironmentBlock(out env, dupToken, false);
                    envToken = AddEnvVar(env, "NEWLANVNC_AGENT_TOKEN", token);
                    IntPtr launchEnv = envToken != IntPtr.Zero ? envToken : env;
                    bool ok = CreateProcessAsUserW(dupToken, exe, cmd, IntPtr.Zero, IntPtr.Zero,
                        false, CREATE_UNICODE_ENVIRONMENT, launchEnv,
                        Path.GetDirectoryName(exe), ref si, out pi);
                    if (!ok)
                    {
                        Log.Info("logon chat: CreateProcessAsUser " + Marshal.GetLastWin32Error());
                        return false;
                    }
                    Log.Info("logon chat started pid=" + pi.dwProcessId + " session=" + session);
                    try { CloseHandle(pi.hProcess); } catch (Exception) { }
                    try { CloseHandle(pi.hThread); } catch (Exception) { }
                    return true;
                }
                finally
                {
                    if (envToken != IntPtr.Zero) { try { Marshal.FreeHGlobal(envToken); } catch (Exception) { } }
                }
            }
            catch (Exception e)
            {
                Log.Info("logon chat start: " + e.Message);
                return false;
            }
            finally
            {
                if (env != IntPtr.Zero) { try { DestroyEnvironmentBlock(env); } catch (Exception) { } }
                if (dupToken != IntPtr.Zero) { try { CloseHandle(dupToken); } catch (Exception) { } }
                if (processToken != IntPtr.Zero) { try { CloseHandle(processToken); } catch (Exception) { } }
            }
        }

        // ── Win32 ─────────────────────────────────────────────────

        const uint TOKEN_DUPLICATE = 0x0002;
        const uint TOKEN_QUERY = 0x0008;
        const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        const uint TOKEN_ALL_ACCESS = 0xF01FF;
        const int SecurityImpersonation = 2;
        const int TokenPrimary = 1;
        const int TokenSessionId = 12;
        const uint CREATE_UNICODE_ENVIRONMENT = 0x400;
        const uint SE_PRIVILEGE_ENABLED = 0x2;

        [StructLayout(LayoutKind.Sequential)]
        struct LUID { public uint LowPart; public int HighPart; }
        [StructLayout(LayoutKind.Sequential)]
        struct LUID_AND_ATTRIBUTES { public LUID Luid; public uint Attributes; }
        [StructLayout(LayoutKind.Sequential)]
        struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID_AND_ATTRIBUTES Privilege;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION
        {
            public IntPtr hProcess, hThread;
            public int dwProcessId, dwThreadId;
        }

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool DuplicateTokenEx(IntPtr existing, uint access, IntPtr attrs,
            int impersonation, int type, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool SetTokenInformation(IntPtr token, int infoClass,
            ref int info, int infoLength);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool LookupPrivilegeValueW(string system, string name, out LUID luid);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll,
            ref TOKEN_PRIVILEGES newState, int bufferLength, IntPtr prevState, IntPtr returnLength);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CreateProcessAsUserW(IntPtr token, string app, string cmd,
            IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string cwd,
            ref STARTUPINFO si, out PROCESS_INFORMATION pi);
        [DllImport("userenv.dll", SetLastError = true)]
        static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
        [DllImport("userenv.dll")]
        static extern bool DestroyEnvironmentBlock(IntPtr env);

        static IntPtr AddEnvVar(IntPtr env, string name, string value)
        {
            try
            {
                List<string> vars = new List<string>();
                if (env != IntPtr.Zero)
                {
                    IntPtr p = env;
                    while (true)
                    {
                        string s = Marshal.PtrToStringUni(p);
                        if (string.IsNullOrEmpty(s)) break;
                        if (!s.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                            vars.Add(s);
                        p = IntPtr.Add(p, (s.Length + 1) * 2);
                    }
                }
                vars.Add(name + "=" + value);
                string block = string.Join("\0", vars.ToArray()) + "\0\0";
                return Marshal.StringToHGlobalUni(block);
            }
            catch (Exception) { return IntPtr.Zero; }
        }

        static void EnablePrivilege(string name)
        {
            IntPtr token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out token))
                    return;
                LUID luid;
                if (!LookupPrivilegeValueW(null, name, out luid)) return;
                TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES();
                tp.PrivilegeCount = 1;
                tp.Privilege.Luid = luid;
                tp.Privilege.Attributes = SE_PRIVILEGE_ENABLED;
                AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
            catch (Exception) { }
            finally
            {
                if (token != IntPtr.Zero) { try { CloseHandle(token); } catch (Exception) { } }
            }
        }
    }
}
