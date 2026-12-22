using System;
using System.Runtime.InteropServices;

namespace NewLanVnc
{
    /// <summary>
    /// 极简 Windows 服务管理（SCM）封装：安装/启动/停止/删除/查询。
    /// </summary>
    internal static class ServiceApi
    {
        const uint SC_MANAGER_CONNECT = 0x0001;
        const uint SC_MANAGER_ALL_ACCESS = 0xF003F;
        const uint SERVICE_ALL_ACCESS = 0xF01FF;
        const uint SERVICE_WIN32_OWN_PROCESS = 0x10;
        const uint SERVICE_DEMAND_START = 3;
        const uint SERVICE_AUTO_START = 2;
        const uint SERVICE_ERROR_NORMAL = 1;
        const uint SERVICE_CONTROL_STOP = 1;
        const uint SERVICE_QUERY_STATUS = 0x4;
        const uint SERVICE_START = 0x10;
        const uint SERVICE_STOP = 0x20;
        const uint SERVICE_CHANGE_CONFIG = 0x0002;
        const uint DELETE = 0x10000;
        const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
        const uint SERVICE_CONFIG_FAILURE_ACTIONS = 4;
        const int SC_ACTION_RESTART = 1;

        [StructLayout(LayoutKind.Sequential)]
        struct SC_ACTION
        {
            public int Type;
            public uint Delay;   // 毫秒
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SERVICE_FAILURE_ACTIONS
        {
            public uint dwResetPeriod;
            public string lpRebootMsg;
            public string lpCommand;
            public uint cActions;
            public IntPtr lpsaActions;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SERVICE_STATUS
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr OpenSCManagerW(string machine, string database, uint access);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateServiceW(IntPtr scm, string name, string display, uint access,
            uint type, uint start, uint error, string path, string group, IntPtr tag,
            string depends, string account, string password);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool ChangeServiceConfigW(IntPtr service, uint type, uint start,
            uint error, string path, string group, IntPtr tag, string depends,
            string account, string password, string display);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool StartServiceW(IntPtr service, uint argc, IntPtr argv);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool ChangeServiceConfig2W(IntPtr service, uint infoLevel,
            ref SERVICE_FAILURE_ACTIONS info);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool ControlService(IntPtr service, uint control, ref SERVICE_STATUS status);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool DeleteService(IntPtr service);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool QueryServiceStatus(IntPtr service, ref SERVICE_STATUS status);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool CloseServiceHandle(IntPtr handle);

        public static bool Exists(string name)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, name, SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero) return false;
                CloseServiceHandle(svc);
                return true;
            }
            finally { CloseServiceHandle(scm); }
        }

        public static bool IsRunning(string name)
        {
            return QueryState(name) == 4;
        }

        /// <summary>返回 SCM 状态码；0 表示服务不存在或查询失败（状态码不会为 0）。</summary>
        public static uint QueryState(string name)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return 0;
            try
            {
                IntPtr svc = OpenServiceW(scm, name, SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero) return 0;
                try
                {
                    SERVICE_STATUS st = new SERVICE_STATUS();
                    if (!QueryServiceStatus(svc, ref st)) return 0;
                    return st.dwCurrentState;
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        /// <summary>改为手动启动：重启电脑不自动运行，点「启动协助」才启动。</summary>
        public static bool SetStartManual(string name)
        {
            return ChangeStart(name, SERVICE_DEMAND_START);
        }

        /// <summary>协助期间改为自动启动：重启后由 SCM 拉起，再由服务校验 assist.state。</summary>
        public static bool SetStartAuto(string name)
        {
            return ChangeStart(name, SERVICE_AUTO_START);
        }

        static bool ChangeStart(string name, uint start)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, name, SERVICE_CHANGE_CONFIG);
                if (svc == IntPtr.Zero) return false;
                try
                {
                    return ChangeServiceConfigW(svc, SERVICE_NO_CHANGE, start,
                        SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, null);
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        /// <summary>
        /// 清空服务依赖：旧版把 Tunnel 建成强依赖 Engine，升级后若不清掉，
        /// 到期停 Engine 会被 SCM 拒绝（1051 ERROR_DEPENDENT_SERVICES_RUNNING）。
        /// ChangeServiceConfig 传空字符串表示"清除依赖"（传 null 是"不改变"）。
        /// </summary>
        public static bool ClearDependencies(string name)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, name, SERVICE_CHANGE_CONFIG);
                if (svc == IntPtr.Zero) return false;
                try
                {
                    return ChangeServiceConfigW(svc, SERVICE_NO_CHANGE, SERVICE_NO_CHANGE,
                        SERVICE_NO_CHANGE, null, null, IntPtr.Zero, "", null, null, null);
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        /// <summary>AG-08: 原地更新服务二进制路径与显示名并清空旧依赖，避免 Delete+Create 撞 1072 错误。</summary>
        public static bool UpdateBinPath(string name, string display, string binPath)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, name, SERVICE_CHANGE_CONFIG);
                if (svc == IntPtr.Zero) return false;
                try
                {
                    return ChangeServiceConfigW(svc, SERVICE_WIN32_OWN_PROCESS, SERVICE_NO_CHANGE,
                        SERVICE_ERROR_NORMAL, binPath, null, IntPtr.Zero, "", null, null, display);
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        /// <summary>
        /// 配置 SCM 失败恢复动作：非正常退出后 5s / 30s / 60s 各重启一次，24 小时重置计数。
        /// 只对"失败退出"生效——「停止协助」走的是正常停止（退出码 0），不会触发，避免幽灵重启。
        /// 引擎服务暂不设置：它是 GPL 分叉的 tvnserver，需先确认 -controlapp -shutdown 的退出码为 0。
        /// </summary>
        public static bool SetFailureActions(string name)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, name, SERVICE_CHANGE_CONFIG);
                if (svc == IntPtr.Zero) return false;
                try
                {
                    SC_ACTION[] actions = new SC_ACTION[3];
                    actions[0].Type = SC_ACTION_RESTART; actions[0].Delay = 5000;
                    actions[1].Type = SC_ACTION_RESTART; actions[1].Delay = 30000;
                    actions[2].Type = SC_ACTION_RESTART; actions[2].Delay = 60000;

                    int size = Marshal.SizeOf(typeof(SC_ACTION));
                    IntPtr mem = Marshal.AllocHGlobal(size * actions.Length);
                    try
                    {
                        for (int i = 0; i < actions.Length; i++)
                            Marshal.StructureToPtr(actions[i], new IntPtr(mem.ToInt64() + i * size), false);
                        SERVICE_FAILURE_ACTIONS info = new SERVICE_FAILURE_ACTIONS();
                        info.dwResetPeriod = 86400;
                        info.cActions = (uint)actions.Length;
                        info.lpsaActions = mem;
                        return ChangeServiceConfig2W(svc, SERVICE_CONFIG_FAILURE_ACTIONS, ref info);
                    }
                    finally { Marshal.FreeHGlobal(mem); }
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        public static bool Start(string name)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, name, SERVICE_START);
                if (svc == IntPtr.Zero) return false;
                try { return StartServiceW(svc, 0, IntPtr.Zero); }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        public static bool Stop(string name)
        {
            return StopEx(name) == 0;
        }

        /// <summary>停止服务并返回 Win32 错误码；0 表示请求成功。1051=有依赖服务未停。</summary>
        public static int StopEx(string name)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
            if (scm == IntPtr.Zero) return Marshal.GetLastWin32Error();
            try
            {
                IntPtr svc = OpenServiceW(scm, name, SERVICE_STOP);
                if (svc == IntPtr.Zero) return Marshal.GetLastWin32Error();
                try
                {
                    SERVICE_STATUS st = new SERVICE_STATUS();
                    if (ControlService(svc, SERVICE_CONTROL_STOP, ref st)) return 0;
                    return Marshal.GetLastWin32Error();
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        public static bool Delete(string name)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, name, DELETE | SERVICE_STOP | SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero) return false;
                try
                {
                    SERVICE_STATUS st = new SERVICE_STATUS();
                    ControlService(svc, SERVICE_CONTROL_STOP, ref st);
                    return DeleteService(svc);
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        public static bool Create(string name, string display, string binPath, string depends)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
            if (scm == IntPtr.Zero) return false;
            try
            {
                string dep = string.IsNullOrEmpty(depends) ? null : depends + "\0";
                IntPtr svc = CreateServiceW(scm, name, display, SERVICE_ALL_ACCESS,
                    SERVICE_WIN32_OWN_PROCESS, SERVICE_DEMAND_START, SERVICE_ERROR_NORMAL,
                    binPath, null, IntPtr.Zero, dep, null, null);
                if (svc == IntPtr.Zero)
                {
                    Log.Info("CreateService failed: " + Marshal.GetLastWin32Error());
                    return false;
                }
                CloseServiceHandle(svc);
                return true;
            }
            finally { CloseServiceHandle(scm); }
        }
    }
}
