using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace NewLanVnc
{
    /// <summary>
    /// 服务（SYSTEM）按需把会话助手启动到当前控制台用户会话。
    /// 不依赖 HKLM Run（可能被安全策略拦截）。
    /// </summary>
    internal static class AgentLauncher
    {
        const uint TOKEN_ALL_ACCESS = 0xF01FF;
        const int SecurityImpersonation = 2;
        const int TokenPrimary = 1;
        const uint CREATE_UNICODE_ENVIRONMENT = 0x400;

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

        [DllImport("wtsapi32.dll", SetLastError = true)]
        static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool DuplicateTokenEx(IntPtr existing, uint access, IntPtr attrs,
            int impersonation, int type, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CreateProcessAsUserW(IntPtr token, string app, string cmd,
            IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string cwd,
            ref STARTUPINFO si, out PROCESS_INFORMATION pi);
        [DllImport("userenv.dll", SetLastError = true)]
        static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
        [DllImport("userenv.dll")]
        static extern bool DestroyEnvironmentBlock(IntPtr env);
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")]
        static extern uint WTSGetActiveConsoleSessionId();
        [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool WTSEnumerateSessionsW(IntPtr server, uint reserved, uint version,
            out IntPtr sessions, out int count);
        [DllImport("wtsapi32.dll")]
        static extern void WTSFreeMemory(IntPtr p);

        enum WtsState
        {
            Active = 0, Connected = 1, ConnectQuery = 2, Shadow = 3,
            Disconnected = 4, Idle = 5, Listen = 6, Reset = 7, Down = 8, Init = 9
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WTS_SESSION_INFO
        {
            public uint SessionId;
            public string WinStationName;
            public WtsState State;
        }

        /// <summary>通知当前会话的助手退出（停止协助/改密码时调用）。</summary>
        public static void SignalLocalExit()
        {
            SignalSessionExit(System.Diagnostics.Process.GetCurrentProcess().SessionId);
        }

        /// <summary>按指定会话通知助手退出：跨会话提权（服务端）时不能用自己的会话号。</summary>
        public static void SignalSessionExit(int session)
        {
            try
            {
                using (EventWaitHandle ev = EventWaitHandle.OpenExisting(
                    "Local\\NewLanVncAgentExit_" + session))
                    ev.Set();
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 通知当前活动会话的助手退出。SCM 直接停服务/关机不经过 UI，「停止协助」按钮
        /// 那条路径覆盖不到，所以服务 Stop 时也要按活动会话发一次，避免助手残留到注销。
        /// </summary>
        public static void SignalActiveExit()
        {
            uint session = ResolveSession();
            if (session != 0xFFFFFFFF) SignalSessionExit((int)session);
        }

        /// <summary>选择当前活动会话：优先控制台，其次任一活动会话（兼容 RDP）。</summary>
        public static uint ResolveSession()
        {
            uint console = WTSGetActiveConsoleSessionId();
            IntPtr ptr = IntPtr.Zero;
            int count;
            try
            {
                if (WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out ptr, out count))
                {
                    int size = Marshal.SizeOf(typeof(WTS_SESSION_INFO));
                    uint fallback = 0xFFFFFFFF;
                    for (int i = 0; i < count; i++)
                    {
                        WTS_SESSION_INFO info = (WTS_SESSION_INFO)Marshal.PtrToStructure(
                            IntPtr.Add(ptr, i * size), typeof(WTS_SESSION_INFO));
                        if (info.State != WtsState.Active || info.SessionId == 0) continue;
                        if (info.SessionId == console) return console;
                        if (fallback == 0xFFFFFFFF) fallback = info.SessionId;
                    }
                    if (fallback != 0xFFFFFFFF) return fallback;
                }
            }
            catch (Exception) { }
            finally { if (ptr != IntPtr.Zero) WTSFreeMemory(ptr); }
            return console;
        }

        static readonly object Lk = new object();
        static DateTime lastAttempt = DateTime.MinValue;

        public static void Start(uint session)
        {
            lock (Lk)
            {
                if ((DateTime.Now - lastAttempt).TotalSeconds < 3) return;
                lastAttempt = DateTime.Now;
            }
            IntPtr userToken = IntPtr.Zero;
            IntPtr primary = IntPtr.Zero;
            IntPtr env = IntPtr.Zero;
            IntPtr envToken = IntPtr.Zero;
            try
            {
                if (!WTSQueryUserToken(session, out userToken))
                {
                    Log.Info("agent launch: WTSQueryUserToken failed " + Marshal.GetLastWin32Error());
                    return;
                }
                if (!DuplicateTokenEx(userToken, TOKEN_ALL_ACCESS, IntPtr.Zero,
                    SecurityImpersonation, TokenPrimary, out primary))
                {
                    Log.Info("agent launch: DuplicateTokenEx failed " + Marshal.GetLastWin32Error());
                    return;
                }
                CreateEnvironmentBlock(out env, primary, false);
                string token = RegStore.EnsureAgentToken();
                envToken = AddEnvVar(env, "NEWLANVNC_AGENT_TOKEN", token);
                IntPtr launchEnv = envToken != IntPtr.Zero ? envToken : env;
                STARTUPINFO si = new STARTUPINFO();
                si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                si.lpDesktop = "winsta0\\default";
                PROCESS_INFORMATION pi;
                string exe = ServicePaths.InstalledExe;
                string cmd = "\"" + exe + "\" --agent";
                bool ok = CreateProcessAsUserW(primary, null, cmd, IntPtr.Zero, IntPtr.Zero,
                    false, CREATE_UNICODE_ENVIRONMENT, launchEnv, Path.GetDirectoryName(exe), ref si, out pi);
                Log.Info("agent launch session=" + session + " ok=" + ok +
                    (ok ? "" : " error=" + Marshal.GetLastWin32Error()));
                if (ok)
                {
                    CloseHandle(pi.hProcess);
                    CloseHandle(pi.hThread);
                }
            }
            catch (Exception e)
            {
                Log.Info("agent launch: " + e.Message);
            }
            finally
            {
                if (envToken != IntPtr.Zero) { try { Marshal.FreeHGlobal(envToken); } catch (Exception) { } }
                if (env != IntPtr.Zero) { try { DestroyEnvironmentBlock(env); } catch (Exception) { } }
                if (primary != IntPtr.Zero) CloseHandle(primary);
                if (userToken != IntPtr.Zero) CloseHandle(userToken);
            }
        }

        /// <summary>在已有环境块末尾追加一个变量，返回新的环境块指针。</summary>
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
    }
}
