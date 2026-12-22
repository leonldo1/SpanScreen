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
            "RunControlInterface", "RemoveWallpaper", "QueryConnect", "IdleTimeout", "PollingInterval",
            "EnableFileTransfers", "BlockRemoteInput"
        };
        // DN-10: 互斥锁改为实例字段并带归属标志，防止第二路失败会话跨实例销毁第一路活跃锁
        Mutex instanceMutex;
        bool ownsMutex;
        NativeProcess proc;
        IntPtr job;
        List<RegValue> backup;
        bool settingsApplied;   // 只有真正写过注册表才允许还原；未启动的引擎 Stop() 不能清本机配置
        public int Port { get; private set; }
        public string Password { get; private set; }       // 发给 B 的只读密码
        string mainPassword;                                // 只留在主机的完整控制密码
        public bool Running { get { return proc != null && !proc.HasExited; } }

        static string BackupFilePath
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "NewLanVNC");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "hostengine_reg_backup.dat");
            }
        }

        /// <summary>DN-10: 启动期自动恢复上次硬崩溃遗留的 HKCU\Engine 备份，避免随机回环端口永久污染工作台。</summary>
        public static void RecoverCrashedBackupIfNeeded()
        {
            try
            {
                string path = BackupFilePath;
                if (!File.Exists(path)) return;
                // 若当前已有活跃 HostEngine 互斥锁说明正在正常使用，不可覆盖。
                bool createdNew;
                using (Mutex probe = new Mutex(false, "Local\\NewLanVncHostEngine", out createdNew))
                {
                    if (!createdNew) return;
                }
                List<RegValue> loaded = LoadBackupFromDisk(path);
                if (loaded != null)
                {
                    ApplyBackupToRegistry(loaded);
                    Log.Write("host engine recovered crashed registry backup");
                }
                try { File.Delete(path); } catch (Exception) { }
            }
            catch (Exception) { }
        }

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
                Mutex m = new Mutex(true, "Local\\NewLanVncHostEngine", out createdNew);
                if (!createdNew)
                {
                    try { m.Close(); } catch (Exception) { }
                    error = "本机采集引擎已在运行（另一个扩展屏会话），请先退出那个会话";
                    return false;
                }
                instanceMutex = m;
                ownsMutex = true;
                // 若上次进程硬崩溃留下注册表备份，先原地复原再记本次干净快照。
                try
                {
                    string bp = BackupFilePath;
                    if (File.Exists(bp))
                    {
                        List<RegValue> prev = LoadBackupFromDisk(bp);
                        if (prev != null) ApplyBackupToRegistry(prev);
                        File.Delete(bp);
                    }
                }
                catch (Exception) { }

                // 被控端的服务引擎（SYSTEM / ProgramData）允许并存；别的用户态引擎仍然拒绝。
                Process[] tvnProcs = Process.GetProcessesByName("tvnserver");
                try
                {
                    for (int i = 0; i < tvnProcs.Length; i++)
                    {
                        if (IsServiceEngine(tvnProcs[i])) continue;
                        error = "主机上已有另一个用户态 TightVNC 引擎在运行（PID " + tvnProcs[i].Id + "），请先停止它";
                        ReleaseInstance();
                        return false;
                    }
                }
                finally
                {
                    for (int i = 0; i < tvnProcs.Length; i++) { try { tvnProcs[i].Dispose(); } catch (Exception) { } }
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

        void ReleaseInstance()
        {
            if (instanceMutex != null)
            {
                try
                {
                    if (ownsMutex) instanceMutex.ReleaseMutex();
                }
                catch (Exception) { }
                try { instanceMutex.Close(); } catch (Exception) { }
                instanceMutex = null;
            }
            ownsMutex = false;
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
                if (k != null)
                {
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
            SaveBackupToDisk(backup);
        }

        void RestoreSettings()
        {
            if (!settingsApplied) return;
            settingsApplied = false;
            ApplyBackupToRegistry(backup);
            try
            {
                string bp = BackupFilePath;
                if (File.Exists(bp)) File.Delete(bp);
            }
            catch (Exception) { }
        }

        static void ApplyBackupToRegistry(List<RegValue> list)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(KeyPath))
                {
                    if (k == null) return;
                    foreach (string name in ManagedValues)
                    {
                        RegValue old = null;
                        if (list != null)
                        {
                            foreach (RegValue v in list)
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

        static void SaveBackupToDisk(List<RegValue> list)
        {
            try
            {
                using (MemoryStream ms = new MemoryStream())
                using (BinaryWriter w = new BinaryWriter(ms, Encoding.UTF8))
                {
                    int n = list == null ? 0 : list.Count;
                    w.Write(n);
                    for (int i = 0; i < n; i++)
                    {
                        RegValue rv = list[i];
                        w.Write(rv.Name ?? "");
                        w.Write((int)rv.Kind);
                        if (rv.Kind == RegistryValueKind.DWord)
                        {
                            w.Write((int)rv.Value);
                        }
                        else if (rv.Kind == RegistryValueKind.Binary)
                        {
                            byte[] b = rv.Value as byte[] ?? new byte[0];
                            w.Write(b.Length);
                            w.Write(b);
                        }
                        else
                        {
                            w.Write(rv.Value != null ? rv.Value.ToString() : "");
                        }
                    }
                    byte[] enc = ProtectedData.Protect(ms.ToArray(), null, DataProtectionScope.CurrentUser);
                    string path = BackupFilePath;
                    string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllBytes(tmp, enc);
                    try
                    {
                        if (File.Exists(path)) File.Replace(tmp, path, null);
                        else File.Move(tmp, path);
                    }
                    finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { } }
                }
            }
            catch (Exception) { }
        }

        static List<RegValue> LoadBackupFromDisk(string path)
        {
            try
            {
                byte[] enc = File.ReadAllBytes(path);
                byte[] plain = ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser);
                List<RegValue> list = new List<RegValue>();
                using (MemoryStream ms = new MemoryStream(plain))
                using (BinaryReader r = new BinaryReader(ms, Encoding.UTF8))
                {
                    int n = r.ReadInt32();
                    if (n < 0 || n > 64) return null;
                    for (int i = 0; i < n; i++)
                    {
                        RegValue rv = new RegValue();
                        rv.Name = r.ReadString();
                        rv.Kind = (RegistryValueKind)r.ReadInt32();
                        if (rv.Kind == RegistryValueKind.DWord) rv.Value = r.ReadInt32();
                        else if (rv.Kind == RegistryValueKind.Binary)
                        {
                            int blen = r.ReadInt32();
                            if (blen < 0 || blen > 65536) return null;
                            rv.Value = r.ReadBytes(blen);
                        }
                        else rv.Value = r.ReadString();
                        list.Add(rv);
                    }
                }
                return list;
            }
            catch (Exception) { return null; }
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
                k.SetValue("EnableFileTransfers", 0, RegistryValueKind.DWord);
                k.SetValue("BlockRemoteInput", 1, RegistryValueKind.DWord);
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
