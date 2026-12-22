using System;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace NewLanVnc
{
    internal static class RegStore
    {
        public const string KeyPath = @"Software\NewLanVNC\Engine";
        public const string ServiceKeyPath = @"Software\NewLanVNC";
        public const string AgentKeyPath = ServiceKeyPath + @"\Agent";
        public const int DefaultPort = 16000;

        public static int ReadPort()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(KeyPath))
            {
                if (k == null) return DefaultPort;
                object v = k.GetValue("WrapperPort");
                if (v is int) return (int)v;
                // V1 兼容：旧版本把对外端口写在 RfbPort
                v = k.GetValue("RfbPort");
                if (v is int) return (int)v;
                return DefaultPort;
            }
        }

        public static string ReadPassword()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(KeyPath))
            {
                if (k == null) return null;
                byte[] b = k.GetValue("Password") as byte[];
                if (b == null || b.Length != 8) return null;
                return VncCrypto.Deobfuscate(b);
            }
        }

        /// <summary>
        /// 仅查看密码（引擎 PasswordViewOnly）：UI 侧固定存 HKCU，服务模式安装/改密码时同步进 HKLM 引擎键。
        /// 传空表示关闭——引擎的 hasReadOnlyPassword 由该键是否存在决定，所以要删键而不是写空值。
        /// 注意：这个密码只让引擎拒绝输入，网关/审计无法区分对方用的是主密码还是只读密码。
        /// </summary>
        public static string ReadViewOnlyPassword()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(KeyPath))
            {
                byte[] b = k == null ? null : k.GetValue("PasswordViewOnly") as byte[];
                if (b == null || b.Length != 8) return null;
                return VncCrypto.Deobfuscate(b);
            }
        }

        /// <summary>AG-03: 供网关校验历史只读密码（服务模式在 SYSTEM 下读 HKLM，兼容读 HKCU）。</summary>
        public static string ReadEffectiveViewOnlyPassword()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(KeyPath))
                {
                    byte[] b = k == null ? null : k.GetValue("PasswordViewOnly") as byte[];
                    if (b != null && b.Length == 8) return VncCrypto.Deobfuscate(b);
                }
            }
            catch (Exception) { }
            try { return ReadViewOnlyPassword(); }
            catch (Exception) { return null; }
        }

        public static void WriteViewOnlyPassword(string pw)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(KeyPath))
                {
                    if (string.IsNullOrEmpty(pw)) k.DeleteValue("PasswordViewOnly", false);
                    else k.SetValue("PasswordViewOnly", VncCrypto.Obfuscate(pw), RegistryValueKind.Binary);
                }
            }
            catch (Exception e) { Log.Info("write viewonly password: " + e.Message); }
        }

        /// <summary>把 HKCU 的仅查看密码同步到 HKLM 引擎键（服务模式引擎读 HKLM）。</summary>
        public static void SyncViewOnlyToService()
        {
            try
            {
                string pw = ReadViewOnlyPassword();
                using (RegistryKey k = Registry.LocalMachine.CreateSubKey(KeyPath))
                {
                    if (string.IsNullOrEmpty(pw)) k.DeleteValue("PasswordViewOnly", false);
                    else k.SetValue("PasswordViewOnly", VncCrypto.Obfuscate(pw), RegistryValueKind.Binary);
                }
                ProtectServiceKeys();
            }
            catch (Exception e) { Log.Info("sync viewonly password: " + e.Message); }
        }

        /// <summary>把本机证书指纹写进注册表，主界面读出来给用户核对。</summary>
        public static void WriteTlsFingerprint(string fp, bool serviceMode)
        {
            try
            {
                if (serviceMode)
                {
                    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(ServiceKeyPath))
                        k.SetValue("TlsFingerprint", fp ?? "", RegistryValueKind.String);
                    ProtectServiceKeys();
                }
                else
                {
                    using (RegistryKey k = Registry.CurrentUser.CreateSubKey(KeyPath))
                        k.SetValue("TlsFingerprint", fp ?? "", RegistryValueKind.String);
                }
            }
            catch (Exception) { }
        }

        public static string ReadTlsFingerprint(bool serviceMode)
        {
            try
            {
                using (RegistryKey k = serviceMode
                    ? Registry.LocalMachine.OpenSubKey(ServiceKeyPath)
                    : Registry.CurrentUser.OpenSubKey(KeyPath))
                {
                    object v = k == null ? null : k.GetValue("TlsFingerprint");
                    return v as string ?? "";
                }
            }
            catch (Exception) { return ""; }
        }

        public static int ReadServicePort()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(ServiceKeyPath))
                {
                    object v = k == null ? null : k.GetValue("Port");
                    return v is int ? (int)v : DefaultPort;
                }
            }
            catch (Exception) { return DefaultPort; }
        }

        public static string ReadServicePassword()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(ServiceKeyPath))
                {
                    byte[] b = k == null ? null : k.GetValue("Password") as byte[];
                    if (b == null || b.Length != 8) return null;
                    return VncCrypto.Deobfuscate(b);
                }
            }
            catch (Exception) { return null; }
        }

        /// <summary>安装级随机令牌：服务连会话助手时出示，跨用户会话无法连接。</summary>
        public static string ReadAgentToken()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(ServiceKeyPath))
                    return k == null ? null : k.GetValue("AgentToken") as string;
            }
            catch (Exception) { return null; }
        }

        public static string EnsureAgentToken()
        {
            string token = ReadAgentToken();
            if (!string.IsNullOrEmpty(token)) return token;
            byte[] b = new byte[16];
            using (System.Security.Cryptography.RandomNumberGenerator rng =
                System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(b);
            token = BitConverter.ToString(b).Replace("-", "");
            try
            {
                using (RegistryKey k = Registry.LocalMachine.CreateSubKey(ServiceKeyPath))
                    k.SetValue("AgentToken", token, RegistryValueKind.String);
                ProtectServiceKeys();
            }
            catch (Exception e) { Log.Info("write agent token: " + e.Message); }
            return token;
        }

        /// <summary>删除旧版本遗留的 Agent 密码子键（认证已上移到 TLS 网关）。</summary>
        public static void RemoveAgentPassword()
        {
            try { Registry.LocalMachine.DeleteSubKeyTree(AgentKeyPath, false); }
            catch (Exception e) { Log.Info("remove agent key: " + e.Message); }
        }

        public static int ReadLastFirewallPort()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(ServiceKeyPath))
                {
                    object v = k == null ? null : k.GetValue("LastFirewallPort");
                    return v is int ? (int)v : 0;
                }
            }
            catch (Exception) { return 0; }
        }

        public static void WriteLastFirewallPort(int port)
        {
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(ServiceKeyPath))
                k.SetValue("LastFirewallPort", port, RegistryValueKind.DWord);
            ProtectServiceKeys();
        }

        /// <summary>写 HKLM：我们的服务配置 + TightVNC 服务模式配置（只监听回环）。</summary>
        public static void WriteServiceSettings(int publicPort, int enginePort, string pw)
        {
            byte[] obfuscated = VncCrypto.Obfuscate(pw);
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(ServiceKeyPath))
            {
                k.SetValue("Port", publicPort, RegistryValueKind.DWord);
                k.SetValue("Password", obfuscated, RegistryValueKind.Binary);
            }
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(KeyPath))
            {
                k.SetValue("RfbPort", enginePort, RegistryValueKind.DWord);
                k.SetValue("Password", obfuscated, RegistryValueKind.Binary);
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
                // 引擎默认 0=永不超时：已认证的空闲连接会一直占着连接槽位。30 分钟无键鼠输入即释放。
                k.SetValue("IdleTimeout", 1800, RegistryValueKind.DWord);
                // 多显卡时 DXGI 抓屏会回退到 GDI 轮询；默认 1000ms 会拖窗残影。
                k.SetValue("PollingInterval", 30, RegistryValueKind.DWord);
            }
            ProtectServiceKeys();
            RemoveAgentPassword();
        }

        /// <summary>是否允许控制端远程发送 Ctrl+Alt+Del（缺省允许）。</summary>
        public static bool ReadAllowSas()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(ServiceKeyPath))
                {
                    object v = k == null ? null : k.GetValue("AllowSas");
                    if (v is int) return (int)v != 0;
                    return true;
                }
            }
            catch (Exception) { return true; }
        }

        /// <summary>V5.0.0 起默认允许远程 Ctrl+Alt+Del；只迁移一次，之后以用户勾选为准。</summary>
        public static void EnsureSasDefaultOnce()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.CreateSubKey(ServiceKeyPath))
                {
                    object done = k.GetValue("SasDefaultOn");
                    if (done is int && (int)done != 0) return;
                    k.SetValue("AllowSas", 1, RegistryValueKind.DWord);
                    k.SetValue("SasDefaultOn", 1, RegistryValueKind.DWord);
                }
                ProtectServiceKeys();
            }
            catch (Exception e) { Log.Info("ensure sas default: " + e.Message); }
        }

        public static void WriteAllowSas(bool allow)
        {
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(ServiceKeyPath))
                k.SetValue("AllowSas", allow ? 1 : 0, RegistryValueKind.DWord);
            ProtectServiceKeys();
        }

        /// <summary>HKLM 配置只允许 SYSTEM/Administrators 读写；不含凭据的授权状态子键显式赋予普通用户只读权（P2-54）。</summary>
        static void ProtectServiceKeys()
        {
            ProtectKey(ServiceKeyPath);
            ProtectKey(KeyPath);
            EnsurePublicReadConsentKeys();
        }

        /// <summary>
        /// P2-54 / R3-02-1: Display / Collab / AppShare 子键仅存会话 ID、撤销时间戳与授权开关（不含密码/AgentToken），
        /// 单独赋予 Authenticated Users 只读权（写权仍严格限 SYSTEM/Administrators），让普通用户工作台与 AgentHost
        /// 能准确核对 HKLM ActiveSessionId 与 ConsentRevokedUtc。
        /// </summary>
        internal static void EnsurePublicReadConsentKeys()
        {
            string[] subKeys = new string[]
            {
                @"Software\NewLanVNC\Display",
                @"Software\NewLanVNC\Collab",
                @"Software\NewLanVNC\AppShare"
            };
            for (int i = 0; i < subKeys.Length; i++)
                ProtectReadOnlyForUsersKey(subKeys[i]);
        }

        static void ProtectReadOnlyForUsersKey(string path)
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.CreateSubKey(path))
                {
                    if (key == null) return;
                }
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(path,
                    RegistryKeyPermissionCheck.ReadWriteSubTree,
                    RegistryRights.ReadPermissions | RegistryRights.ChangePermissions))
                {
                    if (key == null) return;
                    RegistrySecurity sec = new RegistrySecurity();
                    sec.SetAccessRuleProtection(true, false);
                    SecurityIdentifier system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                    SecurityIdentifier admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                    SecurityIdentifier authUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
                    sec.AddAccessRule(new RegistryAccessRule(system, RegistryRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None, AccessControlType.Allow));
                    sec.AddAccessRule(new RegistryAccessRule(admins, RegistryRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None, AccessControlType.Allow));
                    sec.AddAccessRule(new RegistryAccessRule(authUsers, RegistryRights.ReadKey,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None, AccessControlType.Allow));
                    key.SetAccessControl(sec);
                }
            }
            catch (Exception e) { Log.Info("protect consent registry " + path + ": " + e.Message); }
        }

        static void ProtectKey(string path)
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(path,
                    RegistryKeyPermissionCheck.ReadWriteSubTree,
                    RegistryRights.ReadPermissions | RegistryRights.ChangePermissions))
                {
                    if (key == null) return;
                    RegistrySecurity sec = new RegistrySecurity();
                    sec.SetAccessRuleProtection(true, false);
                    SecurityIdentifier system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                    SecurityIdentifier admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                    sec.AddAccessRule(new RegistryAccessRule(system, RegistryRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None, AccessControlType.Allow));
                    sec.AddAccessRule(new RegistryAccessRule(admins, RegistryRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None, AccessControlType.Allow));
                    key.SetAccessControl(sec);
                }
            }
            catch (Exception e) { Log.Info("protect registry " + path + ": " + e.Message); }
        }

        public static void WritePort(int port)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(KeyPath))
                k.SetValue("WrapperPort", port, RegistryValueKind.DWord);
        }

        public static void WriteSettings(int publicPort, int enginePort, string pw)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(KeyPath))
            {
                k.SetValue("WrapperPort", publicPort, RegistryValueKind.DWord);
                k.SetValue("RfbPort", enginePort, RegistryValueKind.DWord);
                k.SetValue("Password", VncCrypto.Obfuscate(pw), RegistryValueKind.Binary);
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
                k.SetValue("IdleTimeout", 1800, RegistryValueKind.DWord);
            }
        }
    }
}