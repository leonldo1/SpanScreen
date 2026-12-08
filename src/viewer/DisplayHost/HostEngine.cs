using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace NewLanVncViewer
{
    /// <summary>
    /// 主机 A 的本地采集引擎：用户态启动内置 TightVNC，仅回环、随机端口/密码、只读密码。
    ///
    /// 合二为一后的两点变化：
    /// 1) 允许与被控端的服务引擎并存（它跑在 SYSTEM / ProgramData、读 HKLM、端口固定），
    ///    只拒绝另一个"扩展屏主机引擎"或别的用户态引擎。
    /// 2) 注册表键不能换（引擎读的是固定路径），仍然写 HKCU\Software\NewLanVNC\Engine；
    ///    但只备份/还原我们自己写过的那几个值，不再整键清空或删除——被控端的"仅查看密码"也写这个键。
    /// </summary>
    internal sealed class HostEngine : IDisposable
    {
        const string KeyPath = @"Software\NewLanVNC\Engine";
        static readonly string[] ManagedValues =
        {
            "WrapperPort", "RfbPort", "Password", "PasswordViewOnly",
            "AcceptRfbConnections", "UseVncAuthentication", "UseControlAuthentication",
            "AlwaysShared", "NeverShared", "DisconnectClients", "LoopbackOnly", "AllowLoopback",
            "RunControlInterface", "RemoveWallpaper", "QueryConnect", "IdleTimeout", "PollingInterval"
        };
        static Mutex instanceMutex;
        NativeProcess proc;
        IntPtr job;
        List<RegValue> backup;
        bool settingsApplied;   // 只有真正写过注册表才允许还原；未启动的引擎 Stop() 不能清本机配置
        public int Port { get; private set; }
        public string Password { get; private set; }       // 发给 B 的只读密码
        string mainPassword;                                // 只留在主机的完整控制密码
        public bool Running { get { return proc != null && !proc.HasExited; } }

        sealed class RegValue
        {
            public string Name;
            public object Value;
            public RegistryValueKind Kind;
        }

        public bool Start(out string error)
        {
            error = "";
            try
            {
                if (Running) return true;

                // 只允许一个"扩展屏主机引擎"：用命名互斥体挡住第二个会话。
                bool createdNew;
                instanceMutex = new Mutex(true, "Local\\NewLanVncHostEngine", out createdNew);
                if (!createdNew)
                {
                    error = "本机采集引擎已在运行（另一个扩展屏会话），请先退出那个会话";
                    return false;
                }
                // 被控端的服务引擎（SYSTEM / ProgramData）允许并存；别的用户态引擎仍然拒绝。
                foreach (Process p in Process.GetProcessesByName("tvnserver"))
                {
                    if (IsServiceEngine(p)) continue;
                    error = "主机上已有另一个用户态 TightVNC 引擎在运行（PID " + p.Id + "），请先停止它";
                    ReleaseInstance();
                    return false;
                }

                string engine = EnginePackage.Ensure();
                Port = FreePort();
                Password = RandomPassword();
                mainPassword = RandomPassword();
                BackupSettings();
                WriteSettings();

                proc = NativeProcess.Start(engine, "-run");
                AssignJob(proc.Handle);

                if (!WaitPort(Port, 10000))
                {
                    error = "本机采集引擎 10 秒内未就绪";
                    Stop();
                    return false;
                }
                Log.Write("host engine started port=" + Port + " pid=" + proc.Pid);
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                Stop();
                return false;
            }
        }

        public void Stop()
        {
            try
            {
                if (proc != null && !proc.HasExited)
                {
                    try
                    {
                        using (NativeProcess p = NativeProcess.Start(
                            EnginePackage.EnginePath, "-controlapp -shutdown"))
                            p.WaitForExit(5000);
                    }
                    catch (Exception) { }
                    if (!proc.WaitForExit(3000)) proc.Kill();
                }
            }
            catch (Exception) { }
            if (proc != null) { proc.Dispose(); proc = null; }
            try { if (job != IntPtr.Zero) CloseHandle(job); } catch (Exception) { }
            job = IntPtr.Zero;
            RestoreSettings();
            ReleaseInstance();
            Log.Write("host engine stopped");
        }

        public void Dispose() { Stop(); }

        /// <summary>被控端服务引擎：跑在 ProgramData\NewLanVNC\engine（SYSTEM）。读不到路径时按服务引擎处理。</summary>
        static bool IsServiceEngine(Process p)
        {
            try
            {
                string path = p.MainModule.FileName;
                if (string.IsNullOrEmpty(path)) return true;
                string serviceDir = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.CommonApplicationData), "NewLanVNC", "engine");
                return path.StartsWith(serviceDir, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return true; }
        }

        static void ReleaseInstance()
        {
            try
            {
                if (instanceMutex != null)
                {
                    instanceMutex.ReleaseMutex();
                    instanceMutex.Close();
                }
            }
            catch (Exception) { }
            instanceMutex = null;
        }

        static int FreePort()
        {
            TcpListener l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        static string RandomPassword()
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
            byte[] raw = new byte[8];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
                rng.GetBytes(raw);
            StringBuilder sb = new StringBuilder(8);
            foreach (byte b in raw) sb.Append(chars[b % chars.Length]);
            return sb.ToString();
        }

        static bool WaitPort(int port, int ms)
        {
            DateTime end = DateTime.Now.AddMilliseconds(ms);
            while (DateTime.Now < end)
            {
                TcpClient c = new TcpClient();
                try
                {
                    IAsyncResult ar = c.BeginConnect(IPAddress.Loopback, port, null, null);
                    if (ar.AsyncWaitHandle.WaitOne(250) && c.Connected) return true;
                }
                catch (Exception) { }
                finally { try { c.Close(); } catch (Exception) { } }
                Thread.Sleep(250);
            }
            return false;
        }

        void BackupSettings()
        {
            backup = new List<RegValue>();
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(KeyPath))
            {
                if (k == null) return;
                foreach (string name in ManagedValues)
                {
                    object v = k.GetValue(name);
                    if (v == null) continue;
                    RegValue rv = new RegValue();
                    rv.Name = name;
                    rv.Value = v;
                    rv.Kind = k.GetValueKind(name);
                    backup.Add(rv);
                }
            }
        }

        void RestoreSettings()
        {
            // 从未写过设置（例如对方还没授权扩展屏就失败、引擎根本没启动）：
            // 这里什么都不能动，否则会把本机已保存的协助端口/仅查看密码当作"原本不存在"删掉（S7）。
            if (!settingsApplied) return;
            settingsApplied = false;
            // 只还原我们自己写过的那几个值：整键清空/删除会把被控端写在这个键里的
            // "仅查看密码"、端口显示值一起抹掉。
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(KeyPath))
                {
                    if (k == null) return;
                    foreach (string name in ManagedValues)
                    {
                        RegValue old = null;
                        if (backup != null)
                        {
                            foreach (RegValue v in backup)
                            {
                                if (v.Name == name) { old = v; break; }
                            }
                        }
                        if (old == null) k.DeleteValue(name, false);
                        else k.SetValue(old.Name, old.Value, old.Kind);
                    }
                }
            }
            catch (Exception) { }
        }

        void WriteSettings()
        {
            // 先置脏再写：WriteSettings 中途抛异常时，已写的一半也要在 Stop() 里还原。
            settingsApplied = true;
            byte[] mainPw = VncCrypto.Obfuscate(mainPassword);
            byte[] viewPw = VncCrypto.Obfuscate(Password);
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(KeyPath))
            {
                k.SetValue("WrapperPort", Port, RegistryValueKind.DWord);
                k.SetValue("RfbPort", Port, RegistryValueKind.DWord);
                // 主密码与只读密码必须不同：TightVNC 先比主密码，相同就授予完整控制权。
                k.SetValue("Password", mainPw, RegistryValueKind.Binary);
                k.SetValue("PasswordViewOnly", viewPw, RegistryValueKind.Binary);
                k.SetValue("AcceptRfbConnections", 1, RegistryValueKind.DWord);
                k.SetValue("UseVncAuthentication", 1, RegistryValueKind.DWord);
                k.SetValue("UseControlAuthentication", 0, RegistryValueKind.DWord);
                k.SetValue("AlwaysShared", 1, RegistryValueKind.DWord);
                k.SetValue("NeverShared", 0, RegistryValueKind.DWord);
                k.SetValue("DisconnectClients", 0, RegistryValueKind.DWord);
                k.SetValue("LoopbackOnly", 1, RegistryValueKind.DWord);
                k.SetValue("AllowLoopback", 1, RegistryValueKind.DWord);
                k.SetValue("RunControlInterface", 0, RegistryValueKind.DWord);
                k.SetValue("RemoveWallpaper", 0, RegistryValueKind.DWord);
                k.SetValue("QueryConnect", 0, RegistryValueKind.DWord);
                k.SetValue("IdleTimeout", 0, RegistryValueKind.DWord);
                // 多显卡时 TightVNC 的 DXGI 抓屏会回退到 GDI 轮询；默认 1000ms 会让
                // 拖窗旧位置整整 1 秒不重绘（纸牌残影）。30ms 是引擎允许的最小值。
                k.SetValue("PollingInterval", 30, RegistryValueKind.DWord);
            }
        }

        // ---- Job Object：控制端崩溃时连带杀掉本地引擎 ----

        const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
        const int JobObjectExtendedLimitInformation = 9;

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateJobObject(IntPtr security, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetInformationJobObject(IntPtr job, int infoClass,
            ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr handle);

        void AssignJob(IntPtr processHandle)
        {
            try
            {
                job = CreateJobObject(IntPtr.Zero, null);
                if (job == IntPtr.Zero) return;
                JOBOBJECT_EXTENDED_LIMIT_INFORMATION info =
                    new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info,
                    (uint)Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)));
                AssignProcessToJobObject(job, processHandle);
            }
            catch (Exception e) { Log.Write("engine job: " + e.Message); }
        }
    }
}
