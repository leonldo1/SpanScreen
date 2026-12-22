using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace NewLanVnc
{
    internal static class ServiceInstaller
    {
        public static bool IsInstalled
        {
            get { return ServiceApi.Exists(ServicePaths.TunnelServiceName); }
        }

        /// <summary>当前 exe 与服务里的 exe 不一致（升级过程序），或服务还指向旧路径。</summary>
        public static bool NeedsUpdate
        {
            get
            {
                try
                {
                    string current = ServicePaths.CurrentExe;
                    string installed = ServicePaths.InstalledExe;
                    if (!File.Exists(installed)) return true;
                    FileInfo a = new FileInfo(current);
                    FileInfo b = new FileInfo(installed);
                    if (a.Length != b.Length || a.LastWriteTimeUtc != b.LastWriteTimeUtc) return true;
                    // 服务还指向旧路径（改名升级、手工换文件、上次升级没跑完）：必须重装，
                    // 否则起服务会拉起旧 exe。
                    string bin = ServiceBinaryPath(ServicePaths.TunnelServiceName);
                    if (!string.IsNullOrEmpty(bin) &&
                        !string.Equals(Path.GetFullPath(bin), Path.GetFullPath(installed),
                            StringComparison.OrdinalIgnoreCase))
                        return true;
                    return false;
                }
                catch (Exception) { return false; }
            }
        }

        public static bool IsRunning
        {
            get { return ServiceApi.IsRunning(ServicePaths.TunnelServiceName); }
        }

        public static bool EngineRunning
        {
            get { return ServiceApi.IsRunning(ServicePaths.EngineServiceName); }
        }

        /// <summary>创建并保护 ProgramData 目录（P1-03 / N02-4 / P2-55: 启用接管特权并递归清除既有子文件显式 ACE）。</summary>
        public static void EnsureDataDir()
        {
            AssertNoReparsePoint(ServicePaths.DataDir);
            Directory.CreateDirectory(ServicePaths.DataDir);
            ProtectDirectoryTree(ServicePaths.DataDir, true, false);
            AssertNoReparsePoint(ServicePaths.EngineDir);
            if (Directory.Exists(ServicePaths.EngineDir))
                ProtectDirectoryTree(ServicePaths.EngineDir, true, true);
            PrepareLogDir();
        }

        /// <summary>「启动协助」：启动系统服务（含引擎）并等待端口就绪。</summary>
        public static string StartService(int port, int lifetimeHours = 24)
        {
            try
            {
                if (!Program.IsAdmin()) return "需要管理员权限。";
                if (!ServiceApi.Exists(ServicePaths.TunnelServiceName)) return "系统服务未安装。";
                // 启动失败回滚用：记录启动前是否已在运行，避免误停用户原本正常的会话。
                bool wasRunning = ServiceApi.IsRunning(ServicePaths.TunnelServiceName);
                bool engineWasRunning = ServiceApi.IsRunning(ServicePaths.EngineServiceName);
                bool portChanged = RegStore.ReadServicePort() != port;
                if (portChanged && ServiceApi.IsRunning(ServicePaths.EngineServiceName))
                {
                    ServiceApi.Stop(ServicePaths.EngineServiceName);
                    WaitStopped(ServicePaths.EngineServiceName, 10);
                }
                // 配置没变就不重复写注册表/重启引擎。
                string servicePw = RegStore.ReadServicePassword();
                if (PasswordPolicy.IsWeak(servicePw))
                {
                    servicePw = PasswordPolicy.NewPassword();
                    RegStore.WriteServiceSettings(port, port + 10, servicePw);
                }
                if (portChanged)
                {
                    RegStore.WriteServiceSettings(port, port + 10, servicePw);
                }
                // 仅查看密码来自 UI 侧的 HKCU 配置，每次启动都同步进 HKLM（引擎服务读 HKLM）。
                RegStore.SyncViewOnlyToService();
                if (portChanged || RegStore.ReadLastFirewallPort() != port)
                {
                    Firewall.EnsureRules(ServicePaths.InstalledExe, port);
                    RegStore.WriteLastFirewallPort(port);
                }
                bool stateCommitted = false;
                try
                {
                    // 协助期间自启（重启后由 SCM 拉起，服务再校验 assist.state）；引擎保持手动。
                    stateCommitted = true;
                    ServiceApi.SetStartAuto(ServicePaths.TunnelServiceName);
                    // 幂等：老用户升级后不一定会重跑 Install，这里每次启动协助都补一次：
                    // 清掉旧版留下的 Tunnel→Engine 硬依赖（否则到期停 Engine 报 1051）、
                    // 补崩溃恢复动作、写 24 小时会话状态。
                    ServiceApi.ClearDependencies(ServicePaths.TunnelServiceName);
                    ServiceApi.SetFailureActions(ServicePaths.TunnelServiceName);
                    ServiceApi.SetStartManual(ServicePaths.EngineServiceName);
                    AssistState.Begin(port, Environment.UserName, lifetimeHours);
                    if (!ServiceApi.Start(ServicePaths.TunnelServiceName))
                    {
                        int code = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                        // AG-08: 1056(ERROR_SERVICE_ALREADY_RUNNING) 不得触发回滚，否则会清掉正在运行服务的 assist.state！
                        if (code != 1056)
                        {
                            RollbackStart(wasRunning, engineWasRunning);
                            return "启动系统服务失败（错误码 " + code + "）。";
                        }
                    }
                    if (!WaitListening(port, 20, ServicePaths.InstalledExe))
                    {
                        // 启动/就绪失败必须保持"停止"：撤销刚写的开机自启和有效会话，
                        // 否则故障消失后重启电脑，服务会按 assist.state 自行开启（D3）。
                        RollbackStart(wasRunning, engineWasRunning);
                        int? owner = NetInfo.PortOwnerPid(port);
                        if (owner != null) return "端口 " + port + " 已被其他程序占用（PID " + owner.Value + "）。";
                        return "端口 " + port + " 未能在 20 秒内监听。";
                    }
                    return null;
                }
                catch (Exception e)
                {
                    if (stateCommitted) RollbackStart(wasRunning, engineWasRunning);
                    return e.Message;
                }
            }
            catch (Exception e) { return e.Message; }
        }

        /// <summary>「停止协助」：停止系统服务；服务保持已安装，下次点启动即可。</summary>
        public static string StopService()
        {
            try
            {
                if (!Program.IsAdmin()) return "需要管理员权限。";
                // 顺序：先清会话状态（避免中途崩溃后被 SCM 拉起又误判"未过期"），
                // 再停引擎（去依赖后顺序安全），Tunnel 改回手动，最后停 Tunnel。
                AssistState.Clear();
                AgentLauncher.SignalLocalExit();
                if (ServiceApi.IsRunning(ServicePaths.EngineServiceName) &&
                    !StopAndWait(ServicePaths.EngineServiceName, 15))
                    Log.Info("stop engine timeout, continue");
                ServiceApi.SetStartManual(ServicePaths.TunnelServiceName);
                if (ServiceApi.IsRunning(ServicePaths.TunnelServiceName) &&
                    !StopAndWait(ServicePaths.TunnelServiceName, 15))
                    return "服务未能在 15 秒内停止。";
                return null;
            }
            catch (Exception e) { return e.Message; }
        }

        /// <summary>把已有安装改为手动启动（兼容旧版本的开机自启）。</summary>
        public static void EnsureManualStart()
        {
            ServiceApi.SetStartManual(ServicePaths.TunnelServiceName);
            ServiceApi.SetStartManual(ServicePaths.EngineServiceName);
        }

        public static string Install(int port, string password, int lifetimeHours = 24)
        {
            if (PasswordPolicy.IsWeak(password)) password = PasswordPolicy.NewPassword();
            bool ok = false;
            bool copiedExe = false;
            bool engineExisted = false;
            bool tunnelExisted = false;
            bool firewallAdded = false;
            bool sasCaptured = false;
            bool sasExisted = false;
            int sasValue = 0;
            string target = ServicePaths.InstalledExe;
            string current = ServicePaths.CurrentExe;
            string rollback = target + ".rollback";
            string legacyTarget = ServicePaths.LegacyInstalledExe;
            string legacyRollback = legacyTarget + ".rollback";
            bool legacyBackedUp = false;
            string previousTarget = ServicePaths.PreviousInstalledExe;
            string previousRollback = previousTarget + ".rollback";
            bool previousBackedUp = false;
            try
            {
                if (!Program.IsAdmin()) return "安装服务模式需要管理员权限。";
                EnsureDataDir();
                Log.Init(ServicePaths.ServiceLog);
                Log.Info("install service begin port=" + port);

                tunnelExisted = ServiceApi.Exists(ServicePaths.TunnelServiceName);
                engineExisted = ServiceApi.Exists(ServicePaths.EngineServiceName);
                sasCaptured = true;
                sasExisted = TryGetSas(out sasValue);

                if (tunnelExisted)
                    StopAndWait(ServicePaths.TunnelServiceName, 15);
                WaitPortFree(port, 12);

                Directory.CreateDirectory(ServicePaths.InstallDir);
                StopAgents(target);
                StopAgents(ServicePaths.LegacyInstalledExe);
                StopAgents(ServicePaths.PreviousInstalledExe);
                if (!string.Equals(Path.GetFullPath(current), Path.GetFullPath(target),
                    StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(target))
                    {
                        try { File.Copy(target, rollback, true); } catch (Exception) { }
                    }
                    CopyExe(current, target);
                    copiedExe = true;
                }
                // 旧 5.x 的 EXE 在删除前必须备份：升级在"新引擎就绪"之前失败时，
                // 旧服务仍指向它；只删不备份会让原可用版本彻底消失（D4）。
                try
                {
                    if (File.Exists(legacyTarget) &&
                        !string.Equals(Path.GetFullPath(legacyTarget), Path.GetFullPath(target),
                            StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(Path.GetFullPath(legacyTarget), Path.GetFullPath(current),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        File.Copy(legacyTarget, legacyRollback, true);
                        legacyBackedUp = true;
                    }
                }
                catch (Exception e) { Log.Info("backup legacy exe: " + e.Message); }
                // 5.8.x 的旧名（新LAN-VNC.exe）同样先备份，成功后再删；失败时恢复。
                try
                {
                    if (File.Exists(previousTarget) &&
                        !string.Equals(Path.GetFullPath(previousTarget), Path.GetFullPath(target),
                            StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(Path.GetFullPath(previousTarget), Path.GetFullPath(current),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        File.Copy(previousTarget, previousRollback, true);
                        previousBackedUp = true;
                    }
                }
                catch (Exception e) { Log.Info("backup previous exe: " + e.Message); }
                TryDeleteLegacy(current);

                MigrateLegacyEngineService();

                // 覆盖引擎前先停掉旧引擎服务，避免文件被占用。
                if (ServiceApi.Exists(ServicePaths.EngineServiceName))
                    StopAndWait(ServicePaths.EngineServiceName, 15);
                string engine = EngineExtractor.Ensure(ServicePaths.DataDir);
                if (!engineExisted)
                    RunEngine(engine, "-install -silent");
                // 服务默认不随开机启动，只在点「启动协助」时启动。
                ServiceApi.SetStartManual(ServicePaths.EngineServiceName);
                StopAndWait(ServicePaths.EngineServiceName, 15);
                RegStore.WriteServiceSettings(port, port + 10, password);
                RegStore.SyncViewOnlyToService();
                ServiceApi.Start(ServicePaths.EngineServiceName);
                if (!WaitListening(port + 10, 20, engine))
                    return "TightVNC 服务未能在 20 秒内就绪（端口 " + (port + 10) + "）。";

                string binPath = "\"" + target + "\" --service";
                // AG-08: 已存在服务时优先用 ChangeServiceConfig 原地更新路径并清空旧依赖，避免 Delete+Create 撞 1072。
                bool tunnelReady = false;
                if (tunnelExisted)
                {
                    StopAndWait(ServicePaths.TunnelServiceName, 15);
                    if (ServiceApi.UpdateBinPath(ServicePaths.TunnelServiceName, "SpanScreen 加密隧道", binPath))
                    {
                        tunnelReady = true;
                    }
                    else
                    {
                        ServiceApi.Delete(ServicePaths.TunnelServiceName);
                        DateTime delEnd = DateTime.Now.AddSeconds(10);
                        while (DateTime.Now < delEnd && ServiceApi.Exists(ServicePaths.TunnelServiceName))
                            Thread.Sleep(250);
                    }
                }
                if (!tunnelReady)
                {
                    // 不再硬依赖 Engine：引擎的启动/停止由 Tunnel 在服务启动、到期时管理。
                    if (!ServiceApi.Create(ServicePaths.TunnelServiceName, "SpanScreen 加密隧道", binPath, null))
                        return "创建加密隧道服务失败（错误码 " + System.Runtime.InteropServices.Marshal.GetLastWin32Error() + "）。";
                }
                // 崩溃自动拉起（5s/30s/60s，24h 重置）。引擎服务暂不设，见 ServiceApi.SetFailureActions 注释。
                if (!ServiceApi.SetFailureActions(ServicePaths.TunnelServiceName))
                    Log.Info("set failure actions failed (tunnel)");
                // 事件源只需注册一次；服务（SYSTEM）后续写已注册的源不需要权限。
                EventLogger.Install();
                // 安装即启动协助：24 小时内重启电脑会自动恢复（由服务校验 assist.state）。
                ServiceApi.SetStartAuto(ServicePaths.TunnelServiceName);
                AssistState.Begin(port, Environment.UserName, lifetimeHours);
                if (!ServiceApi.Start(ServicePaths.TunnelServiceName))
                    return "启动加密隧道服务失败。";

                Firewall.EnsureRules(target, port);
                RegStore.WriteLastFirewallPort(port);
                firewallAdded = true;
                SetSas(1);
                RememberOriginalSas(sasExisted, sasValue);
                TryRemoveControlUiRun();
                KillEngineControlUi();
                if (!WaitListening(port, 15, target))
                    return "加密隧道端口 " + port + " 未能在 15 秒内监听。";
                TryDeleteFile(rollback);
                TryDeleteFile(legacyRollback);
                TryDeleteFile(previousTarget);
                TryDeleteFile(previousRollback);
                Log.Info("install service ok");
                ok = true;
                return null;
            }
            catch (Exception e)
            {
                Log.Info("install service failed: " + e);
                return e.Message;
            }
            finally
            {
                if (!ok)
                {
                    Log.Info("install failed, rolling back");
                    // AG-08: 失败回滚必须同步撤回 AssistState 并把隧道服务改回 Manual，防止重启后静默暴露远控。
                    try { AssistState.Clear(); } catch (Exception) { }
                    try
                    {
                        if (ServiceApi.Exists(ServicePaths.TunnelServiceName))
                        {
                            ServiceApi.SetStartManual(ServicePaths.TunnelServiceName);
                            ServiceApi.Stop(ServicePaths.TunnelServiceName);
                            WaitStopped(ServicePaths.TunnelServiceName, 15);
                            if (!tunnelExisted) ServiceApi.Delete(ServicePaths.TunnelServiceName);
                        }
                    }
                    catch (Exception) { }
                    try
                    {
                        if (ServiceApi.Exists(ServicePaths.EngineServiceName))
                        {
                            ServiceApi.Stop(ServicePaths.EngineServiceName);
                            WaitStopped(ServicePaths.EngineServiceName, 10);
                            if (!engineExisted) ServiceApi.Delete(ServicePaths.EngineServiceName);
                        }
                    }
                    catch (Exception) { }
                    if (firewallAdded) RemoveOurRules();
                    if (sasCaptured) RestoreSas(sasExisted, sasValue);
                    if (copiedExe)
                    {
                        try
                        {
                            if (File.Exists(rollback)) File.Copy(rollback, target, true);
                            else TryDeleteFile(target);
                            TryDeleteFile(rollback);
                        }
                        catch (Exception) { }
                    }
                    // 恢复被删掉的旧 5.x EXE（新引擎验证失败时旧服务还要靠它启动）。
                    if (legacyBackedUp)
                    {
                        try
                        {
                            if (!File.Exists(legacyTarget)) File.Copy(legacyRollback, legacyTarget, true);
                            TryDeleteFile(legacyRollback);
                        }
                        catch (Exception) { }
                    }
                    if (previousBackedUp)
                    {
                        try
                        {
                            if (!File.Exists(previousTarget)) File.Copy(previousRollback, previousTarget, true);
                            TryDeleteFile(previousRollback);
                        }
                        catch (Exception) { }
                    }
                }
            }
        }

        public static string Uninstall()
        {
            try
            {
                if (!Program.IsAdmin()) return "卸载服务模式需要管理员权限。";
                Log.Init(ServicePaths.ServiceLog);
                EventLogger.Remove();
                if (ServiceApi.Exists(ServicePaths.TunnelServiceName))
                {
                    StopAndWait(ServicePaths.TunnelServiceName, 15);
                    ServiceApi.Delete(ServicePaths.TunnelServiceName);
                }
                if (ServiceApi.Exists(ServicePaths.EngineServiceName))
                {
                    StopAndWait(ServicePaths.EngineServiceName, 15);
                    ServiceApi.Delete(ServicePaths.EngineServiceName);
                }
                StopAgents(ServicePaths.InstalledExe);
                StopAgents(ServicePaths.LegacyInstalledExe);
                StopAgents(ServicePaths.PreviousInstalledExe);
                RemoveOurRules();
                RestoreOriginalSas();
                RemoveServiceConfig();
                TryDeleteFile(ServicePaths.InstalledExe);
                TryDeleteFile(ServicePaths.LegacyInstalledExe);
                TryDeleteFile(ServicePaths.PreviousInstalledExe);
                try { Directory.Delete(ServicePaths.InstallDir, true); } catch (Exception) { }
                CleanDataDirKeepCert();
                Log.Info("uninstall service ok");
                return null;
            }
            catch (Exception e)
            {
                return e.Message;
            }
        }

        /// <summary>卸载时删引擎/日志/临时文件，但保留 TLS 证书及其口令，重装后指纹不变。</summary>
        static void CleanDataDirKeepCert()
        {
            string data = ServicePaths.DataDir;
            string cert = Path.Combine(data, "tunnel.pfx");
            // 证书口令是每机随机、DPAPI(LocalMachine) 加密的；只留 pfx 不留 key，
            // 重装后服务打不开旧证书，只能重签，指纹必然变化（D2）。
            string key = Path.Combine(data, "tunnel.key");
            try
            {
                if (!Directory.Exists(data)) return;
                foreach (string file in Directory.GetFiles(data))
                {
                    if (string.Equals(file, cert, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(file, key, StringComparison.OrdinalIgnoreCase)) continue;
                    try { File.Delete(file); } catch (Exception) { }
                }
                foreach (string dir in Directory.GetDirectories(data))
                {
                    try { Directory.Delete(dir, true); } catch (Exception) { }
                }
                if (!File.Exists(cert) && Directory.GetFileSystemEntries(data).Length == 0)
                    Directory.Delete(data, false);
            }
            catch (Exception e) { Log.Info("clean data dir: " + e.Message); }
        }

        /// <summary>让运行中的引擎重读注册表配置（仅查看密码），不重启服务、不断开连接。</summary>
        public static void ReloadEngineConfig()
        {
            try
            {
                string engine = EngineExtractor.Ensure(ServicePaths.DataDir);
                if (string.IsNullOrEmpty(engine) || !File.Exists(engine)) return;
                SafeProcess.RunHidden(engine, "-controlapp -reload", 5000);
            }
            catch (Exception e) { Log.Info("reload engine config: " + e.Message); }
        }

        public static string SetPassword(string password)
        {
            try
            {
                if (!Program.IsAdmin()) return "修改服务密码需要管理员权限。";
                int port = RegStore.ReadServicePort();
                RegStore.WriteServiceSettings(port, port + 10, password);
                RegStore.SyncViewOnlyToService();

                // 改密码必须踢掉已建立的看屏/聊天/剪贴板会话，否则对方仍能继续使用。
                bool tunnelRunning = ServiceApi.IsRunning(ServicePaths.TunnelServiceName);
                bool engineRunning = ServiceApi.IsRunning(ServicePaths.EngineServiceName);
                if (!tunnelRunning && !engineRunning) return null;

                AgentLauncher.SignalLocalExit();
                if (tunnelRunning)
                    StopAndWait(ServicePaths.TunnelServiceName, 15);
                if (engineRunning)
                {
                    StopAndWait(ServicePaths.EngineServiceName, 15);
                    if (!ServiceApi.Start(ServicePaths.EngineServiceName))
                        return "密码已更新，但引擎服务重启失败（错误码 " +
                            System.Runtime.InteropServices.Marshal.GetLastWin32Error() + "）。";
                    if (!WaitListening(port + 10, 20, EngineExePath))
                        return "密码已更新，但引擎未能在 20 秒内就绪。";
                }
                string detail;
                if (!RfbClient.AuthCheck("127.0.0.1", port + 10, password, out detail))
                    return "密码已更新，但引擎未接受新密码：" + detail;
                if (tunnelRunning)
                {
                    if (!ServiceApi.Start(ServicePaths.TunnelServiceName))
                        return "密码已更新，但隧道服务重启失败（错误码 " +
                            System.Runtime.InteropServices.Marshal.GetLastWin32Error() + "）。";
                    if (!WaitListening(port, 20, ServicePaths.InstalledExe))
                        return "密码已更新，但隧道端口未能在 20 秒内恢复。";
                }
                return null;
            }
            catch (Exception e) { return e.Message; }
        }

        static void AssertNoReparsePoint(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (Directory.Exists(path) || File.Exists(path))
                {
                    FileAttributes attr = File.GetAttributes(path);
                    if ((attr & FileAttributes.ReparsePoint) != 0)
                        throw new UnauthorizedAccessException("安全拦截：目录为符号链接或联接点：" + path);
                }
            }
            catch (UnauthorizedAccessException) { throw; }
            catch (Exception) { }
        }

        static bool IsPrivilegedSid(SecurityIdentifier sid)
        {
            if (sid == null) return false;
            return sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
                || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct LUID { public uint LowPart; public int HighPart; }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID Luid;
            public uint Attributes;
        }

        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern bool LookupPrivilegeValue(string lpSystemName, string lpName, out LUID lpLuid);

        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges,
            ref TOKEN_PRIVILEGES newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        const uint TOKEN_QUERY = 0x0008;
        const uint SE_PRIVILEGE_ENABLED = 0x00000002;

        static void SetProcessPrivilege(string privName, bool enable)
        {
            IntPtr hToken = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(System.Diagnostics.Process.GetCurrentProcess().Handle,
                    TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out hToken))
                    return;
                LUID luid;
                if (!LookupPrivilegeValue(null, privName, out luid)) return;
                TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES();
                tp.PrivilegeCount = 1;
                tp.Luid = luid;
                tp.Attributes = enable ? SE_PRIVILEGE_ENABLED : 0u;
                AdjustTokenPrivileges(hToken, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
            catch (Exception) { }
            finally
            {
                if (hToken != IntPtr.Zero) { try { CloseHandle(hToken); } catch (Exception) { } }
            }
        }

        /// <summary>
        /// P1-03 / N02-4 / P2-55 / P2-37: 启用 SeTakeOwnershipPrivilege 与 SeRestorePrivilege 接管属主，
        /// 清除预建目录与全部既有子文件的低权属主及非继承显式 ACE，拒绝一切符号链接/目录联接。
        /// </summary>
        internal static void ProtectDirectoryTree(string dir, bool strictThrow, bool recursiveFiles)
        {
            SetProcessPrivilege("SeTakeOwnershipPrivilege", true);
            SetProcessPrivilege("SeRestorePrivilege", true);
            try
            {
                AssertNoReparsePoint(dir);
                SecurityIdentifier system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                SecurityIdentifier admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                SecurityIdentifier targetOwner = admins;
                try
                {
                    WindowsIdentity cur = WindowsIdentity.GetCurrent();
                    if (cur != null && cur.User != null && cur.User.IsWellKnown(WellKnownSidType.LocalSystemSid))
                        targetOwner = system;
                }
                catch (Exception) { }

                ApplyDirSecurity(dir, targetOwner, system, admins);

                if (recursiveFiles)
                {
                    Queue<string> dirs = new Queue<string>();
                    dirs.Enqueue(dir);
                    while (dirs.Count > 0)
                    {
                        string curDir = dirs.Dequeue();
                        string[] subDirs;
                        try { subDirs = Directory.GetDirectories(curDir); }
                        catch (Exception) { continue; }
                        for (int i = 0; i < subDirs.Length; i++)
                        {
                            AssertNoReparsePoint(subDirs[i]);
                            ApplyDirSecurity(subDirs[i], targetOwner, system, admins);
                            dirs.Enqueue(subDirs[i]);
                        }
                        string[] files;
                        try { files = Directory.GetFiles(curDir); }
                        catch (Exception) { continue; }
                        for (int i = 0; i < files.Length; i++)
                        {
                            AssertNoReparsePoint(files[i]);
                            ApplyFileSecurity(files[i], targetOwner, system, admins);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Log.Info("protect dir failed (" + dir + "): " + e.Message);
                if (strictThrow) throw;
            }
            finally
            {
                SetProcessPrivilege("SeTakeOwnershipPrivilege", false);
                SetProcessPrivilege("SeRestorePrivilege", false);
            }
        }

        static void ApplyDirSecurity(string dir, SecurityIdentifier targetOwner, SecurityIdentifier system, SecurityIdentifier admins)
        {
            DirectoryInfo info = new DirectoryInfo(dir);
            // 先独立接管 Owner（当低权预建者剔除管理员 WRITE_DAC 时，必须先凭 SeTakeOwnership 接管属主，才能紧接着重置 DACL！）
            DirectorySecurity ownerOnly = new DirectorySecurity();
            ownerOnly.SetOwner(targetOwner);
            info.SetAccessControl(ownerOnly);

            DirectorySecurity sec = new DirectorySecurity();
            sec.SetOwner(targetOwner);
            sec.SetAccessRuleProtection(true, false);
            sec.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(sec);

            DirectorySecurity verify = info.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            SecurityIdentifier actualOwner = verify.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (!IsPrivilegedSid(actualOwner))
                throw new UnauthorizedAccessException("数据目录属主安全接管失败：" + dir);
        }

        static void ApplyFileSecurity(string file, SecurityIdentifier targetOwner, SecurityIdentifier system, SecurityIdentifier admins)
        {
            FileInfo fi = new FileInfo(file);
            FileSecurity ownerOnly = new FileSecurity();
            ownerOnly.SetOwner(targetOwner);
            fi.SetAccessControl(ownerOnly);

            FileSecurity sec = new FileSecurity();
            sec.SetOwner(targetOwner);
            sec.SetAccessRuleProtection(true, false);
            sec.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
            fi.SetAccessControl(sec);

            FileSecurity verify = fi.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            SecurityIdentifier actualOwner = verify.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (!IsPrivilegedSid(actualOwner))
                throw new UnauthorizedAccessException("子文件属主安全接管失败：" + file);
        }

        static void PrepareLogDir()
        {
            // P2-55: 审计与服务日志目录及其全部既有日志文件仅限 SYSTEM/Administrators 访问；
            // 若发现安装前由非高权用户预建的固定名日志（可能常驻旧读句柄），先接管再移除/换名脱离原 inode，
            // 让服务以高权新建干净的 audit.log / service.log 对象。
            AssertNoReparsePoint(ServicePaths.LogDir);
            Directory.CreateDirectory(ServicePaths.LogDir);
            List<string> untrustedLogs = new List<string>();
            try
            {
                string[] existing = Directory.GetFiles(ServicePaths.LogDir);
                for (int i = 0; i < existing.Length; i++)
                {
                    try
                    {
                        AssertNoReparsePoint(existing[i]);
                        FileSecurity fs = new FileInfo(existing[i]).GetAccessControl(AccessControlSections.Owner);
                        SecurityIdentifier owner = fs.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
                        if (!IsPrivilegedSid(owner)) untrustedLogs.Add(existing[i]);
                    }
                    catch (Exception) { untrustedLogs.Add(existing[i]); }
                }
            }
            catch (Exception) { }

            ProtectDirectoryTree(ServicePaths.LogDir, true, true);

            for (int i = 0; i < untrustedLogs.Count; i++)
            {
                string f = untrustedLogs[i];
                try
                {
                    if (File.Exists(f)) File.Delete(f);
                }
                catch (Exception)
                {
                    // 已被低权进程占锁无法删除时，移出固定文件名（Windows 允许改名已打开文件），阻止后续新日志写入旧 inode
                    try
                    {
                        string quarantine = f + ".quarantine." + Guid.NewGuid().ToString("N");
                        if (File.Exists(f)) File.Move(f, quarantine);
                    }
                    catch (Exception) { }
                }
            }
        }

        static void TryRemoveControlUiRun()
        {
            try
            {
                using (RegistryKey run = Registry.LocalMachine.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (run != null)
                    {
                        run.DeleteValue("newlanvnc-control", false);
                        // 只清理旧版本我们自己的 tvncontrol，保留官方 TightVNC 的条目。
                        string old = run.GetValue("tvncontrol") as string;
                        if (old != null &&
                            (old.IndexOf("NewLanVNC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             old.IndexOf("VncAssist", StringComparison.OrdinalIgnoreCase) >= 0))
                            run.DeleteValue("tvncontrol", false);
                    }
                }
                Log.Info("removed newlanvnc-control run entry");
            }
            catch (Exception e) { Log.Info("remove control run: " + e.Message); }
        }

        static void KillEngineControlUi()
        {
            string ours = Path.Combine(ServicePaths.EngineDir, "tvnserver.exe");
            Process[] list = null;
            try
            {
                list = Process.GetProcessesByName("tvnserver");
                foreach (Process p in list)
                {
                    try
                    {
                        if (p.SessionId == 0) continue;
                        string path = NetInfo.ProcessImagePath(p.Id);
                        if (!string.Equals(path, ours, StringComparison.OrdinalIgnoreCase)) continue;
                        p.Kill();
                        p.WaitForExit(1500);
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
            finally
            {
                if (list != null)
                    foreach (Process p in list)
                        try { p.Dispose(); } catch (Exception) { }
            }
        }

        /// <summary>V4 的引擎服务名也是 tvnserver；只迁移指向我们引擎路径的那个，保留官方 TightVNC。</summary>
        static void MigrateLegacyEngineService()
        {
            try
            {
                string bin = ServiceBinaryPath("tvnserver");
                if (string.IsNullOrEmpty(bin)) return;
                string ours = Path.Combine(ServicePaths.EngineDir, "tvnserver.exe");
                if (bin.IndexOf(ours, StringComparison.OrdinalIgnoreCase) < 0) return;
                Log.Info("migrating legacy engine service: " + bin);
                StopAndWait("tvnserver", 15);
                ServiceApi.Delete("tvnserver");
            }
            catch (Exception e) { Log.Info("migrate legacy engine: " + e.Message); }
        }

        /// <summary>优先读注册表 ImagePath（比解析 sc.exe 文本稳），失败再退回 sc qc。</summary>
        static string ServiceImagePathFromRegistry(string name)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\" + name))
                {
                    string v = k == null ? null : k.GetValue("ImagePath") as string;
                    if (string.IsNullOrEmpty(v)) return null;
                    v = v.Trim();
                    if (v.StartsWith("\"", StringComparison.Ordinal))
                    {
                        int end = v.IndexOf('"', 1);
                        if (end > 0) return v.Substring(1, end - 1);
                    }
                    int space = v.IndexOf(' ');
                    return space > 0 ? v.Substring(0, space) : v;
                }
            }
            catch (Exception) { return null; }
        }

        static string ServiceBinaryPath(string name)
        {
            // 注册表 ImagePath 是 SCM 实际使用的值；读不到就不猜，
            // 不再通过 sc.exe 文本解析（也避免命令行拼接）。
            return ServiceImagePathFromRegistry(name);
        }

        static void StopAgents(string installedExe)
        {
            int selfPid = Process.GetCurrentProcess().Id;
            foreach (string name in new string[] { "SpanScreen", "SpanScreen被控端", "新LAN-VNC", "新LAN-VNC被控端" })
            {
                Process[] list = null;
                try
                {
                    list = Process.GetProcessesByName(name);
                    foreach (Process p in list)
                    {
                        try
                        {
                            if (p.Id == selfPid) continue;
                            if (p.SessionId == 0) continue;
                            string path;
                            try { path = p.MainModule.FileName; }
                            catch (Exception) { continue; }
                            if (!string.Equals(path, installedExe, StringComparison.OrdinalIgnoreCase)) continue;
                            Log.Info("stopping agent pid=" + p.Id);
                            p.Kill();
                            p.WaitForExit(2000);
                        }
                        catch (Exception) { }
                    }
                }
                catch (Exception) { }
                finally
                {
                    if (list != null)
                        foreach (Process p in list)
                            try { p.Dispose(); } catch (Exception) { }
                }
            }
        }

        static void TryDeleteLegacy(string currentExe)
        {
            try
            {
                string legacy = ServicePaths.LegacyInstalledExe;
                if (string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(currentExe),
                    StringComparison.OrdinalIgnoreCase)) return;
                // 保险：绝不删掉当前安装文件名本身（合并改名后新旧名字曾经重合过）。
                if (string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(ServicePaths.InstalledExe),
                    StringComparison.OrdinalIgnoreCase)) return;
                if (File.Exists(legacy)) File.Delete(legacy);
            }
            catch (Exception e) { Log.Info("delete legacy exe: " + e.Message); }
        }

        static void CopyExe(string source, string target)
        {
            Exception last = null;
            for (int i = 0; i < 8; i++)
            {
                try
                {
                    File.Copy(source, target, true);
                    return;
                }
                catch (Exception e)
                {
                    last = e;
                    Thread.Sleep(600);
                }
            }
            throw last ?? new IOException("复制安装文件失败");
        }

        static void RunEngine(string engine, string args)
        {
            try
            {
                int exit = SafeProcess.RunHidden(engine, args, 30000);
                Log.Info(string.Format("engine {0} => {1}", args, exit));
            }
            catch (Exception e) { Log.Info("engine install error: " + e.Message); }
        }

        /// <summary>「启动协助」失败回滚：撤销开机自启和有效会话，并停掉本次拉起的进程。</summary>
        static void RollbackStart(bool wasRunning, bool engineWasRunning)
        {
            try
            {
                if (!wasRunning)
                {
                    if (ServiceApi.IsRunning(ServicePaths.TunnelServiceName))
                        StopAndWait(ServicePaths.TunnelServiceName, 15);
                    if (!engineWasRunning && ServiceApi.IsRunning(ServicePaths.EngineServiceName))
                        StopAndWait(ServicePaths.EngineServiceName, 10);
                    ServiceApi.SetStartManual(ServicePaths.TunnelServiceName);
                    AssistState.Clear();
                }
                Log.Info("service start rolled back (wasRunning=" + wasRunning +
                    ", engineWasRunning=" + engineWasRunning + ")");
            }
            catch (Exception e) { Log.Info("service start rollback: " + e.Message); }
        }

        /// <summary>
        /// 等到端口被"本次进程"监听才算就绪：
        /// 只判断有人监听会把其他程序占用的端口误报成功（D1）。
        /// expectedExe 为空时退回旧行为（仅用于没有明确归属的场景）。
        /// </summary>
        static bool WaitListening(int port, int seconds, string expectedExe = null)
        {
            DateTime end = DateTime.Now.AddSeconds(seconds);
            while (DateTime.Now < end)
            {
                int? pid = NetInfo.PortOwnerPid(port);
                if (pid != null)
                {
                    if (string.IsNullOrEmpty(expectedExe)) return true;
                    if (IsProcessImage(pid.Value, expectedExe)) return true;
                    // 端口已被别的进程占用：不能继续等到超时，也不能报成功。
                    return false;
                }
                Thread.Sleep(400);
            }
            return false;
        }

        static bool IsProcessImage(int pid, string expectedExe)
        {
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    string path = p.MainModule.FileName;
                    return !string.IsNullOrEmpty(path) &&
                        string.Equals(Path.GetFullPath(path), Path.GetFullPath(expectedExe),
                            StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception) { return false; }
        }

        static string EngineExePath
        {
            get { return Path.Combine(ServicePaths.EngineDir, "tvnserver.exe"); }
        }

        static void WaitPortFree(int port, int seconds)
        {
            DateTime end = DateTime.Now.AddSeconds(seconds);
            while (DateTime.Now < end)
            {
                if (NetInfo.PortOwnerPid(port) == null) return;
                Thread.Sleep(400);
            }
        }

        /// <summary>等待服务真正进入 STOPPED；「正在停止」也算未停，否则停依赖服务会报 1051。</summary>
        static bool WaitStopped(string name, int seconds)
        {
            DateTime end = DateTime.Now.AddSeconds(seconds);
            while (DateTime.Now < end)
            {
                uint state = ServiceApi.QueryState(name);
                if (state == 0 || state == 1) return true;
                Thread.Sleep(200);
            }
            return false;
        }

        /// <summary>停止服务并等待 STOPPED；AG-11 处理 STOP_PENDING (3) 且兼容 1051 依赖重试。</summary>
        static bool StopAndWait(string name, int seconds)
        {
            DateTime end = DateTime.Now.AddSeconds(seconds);
            while (true)
            {
                uint state = ServiceApi.QueryState(name);
                if (state == 0 || state == 1) return true;
                if (state == 3)
                {
                    int rem = Math.Max(1, (int)(end - DateTime.Now).TotalSeconds + 1);
                    return WaitStopped(name, Math.Max(rem, 15));
                }
                int code = ServiceApi.StopEx(name);
                if (code == 0 || code == 1062) return WaitStopped(name, 15);
                if (code == 1061 && ServiceApi.QueryState(name) == 3)
                {
                    int rem = Math.Max(1, (int)(end - DateTime.Now).TotalSeconds + 1);
                    return WaitStopped(name, Math.Max(rem, 15));
                }
                if (code != 1051)
                {
                    Log.Info("stop " + name + " failed: " + code);
                    return false;
                }
                if (DateTime.Now >= end) return false;
                Thread.Sleep(400);
            }
        }

        const string SasPolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        const string PrevSasExistsName = "PrevSASExists";
        const string PrevSasValueName = "PrevSAS";

        static bool TryGetSas(out int value)
        {
            value = 0;
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(SasPolicyKey))
                {
                    if (k == null) return false;
                    object v = k.GetValue("SoftwareSASGeneration");
                    if (v is int) { value = (int)v; return true; }
                    return false;
                }
            }
            catch (Exception) { return false; }
        }

        static void SetSas(int value)
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.CreateSubKey(SasPolicyKey))
                    if (k != null) k.SetValue("SoftwareSASGeneration", value, RegistryValueKind.DWord);
            }
            catch (Exception e) { Log.Info("set SAS policy: " + e.Message); }
        }

        static void RestoreSas(bool existed, int value)
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(SasPolicyKey, true))
                {
                    if (k == null) return;
                    if (existed) k.SetValue("SoftwareSASGeneration", value, RegistryValueKind.DWord);
                    else k.DeleteValue("SoftwareSASGeneration", false);
                }
            }
            catch (Exception e) { Log.Info("restore SAS policy: " + e.Message); }
        }

        /// <summary>首次安装时记住原始 SAS 策略，供卸载还原。</summary>
        static void RememberOriginalSas(bool existed, int value)
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.CreateSubKey(RegStore.ServiceKeyPath))
                {
                    if (k == null) return;
                    if (k.GetValue(PrevSasExistsName) != null) return;
                    k.SetValue(PrevSasExistsName, existed ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue(PrevSasValueName, value, RegistryValueKind.DWord);
                }
            }
            catch (Exception e) { Log.Info("remember SAS policy: " + e.Message); }
        }

        static void RestoreOriginalSas()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(RegStore.ServiceKeyPath))
                {
                    if (k == null) return;
                    object ex = k.GetValue(PrevSasExistsName);
                    if (!(ex is int)) return;
                    object v = k.GetValue(PrevSasValueName);
                    RestoreSas((int)ex == 1, v is int ? (int)v : 0);
                }
            }
            catch (Exception e) { Log.Info("restore original SAS: " + e.Message); }
        }

        static void TryDeleteFile(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); }
            catch (Exception) { }
        }

        static void RemoveOurRules()
        {
            RunNetsh("advfirewall firewall delete rule name=\"NewLanVncWrapper\"");
            RunNetsh("advfirewall firewall delete rule name=\"NewLanVncPorts\"");
        }

        static void RemoveServiceConfig()
        {
            try { Registry.LocalMachine.DeleteSubKeyTree(RegStore.ServiceKeyPath, false); }
            catch (Exception) { }
        }

        static void RunNetsh(string args)
        {
            try
            {
                int exit = SafeProcess.RunHidden(
                    Path.Combine(Environment.SystemDirectory, "netsh.exe"), args, 15000);
                if (exit != 0) Log.Info("netsh exit=" + exit + " args=" + args);
            }
            catch (Exception e) { Log.Info("netsh error: " + e.Message); }
        }
    }
}
