using System;
using Microsoft.Win32;

namespace NewLanVnc
{
    /// <summary>
    /// 本机会话是否允许被控制端当作扩展屏。
    /// HKCU 优先（普通模式）；管理员界面同时写 HKLM，供同机普通用户会话的助手读取，
    /// 解决“管理员账号 UAC 打开界面、普通用户 AgentHost 读不到 HKCU”的跨账号问题。
    /// 启动/停止协助时由界面重置，授权仅本次有效。
    /// </summary>
    internal static class DisplayConsent
    {
        const string KeyPath = @"Software\NewLanVNC\Display";

        /// <summary>服务模式会话助手设为 true：以 HKLM 为准，解决管理员 UI 与普通用户 AgentHost 的跨账号问题。</summary>
        public static bool UseMachineScope { get; set; }

        public static bool Allow
        {
            get
            {
                // P2-36 + N02-1: 服务模式 UseMachineScope=true 时，只有管理员显式写入的机器级值有效；
                // 停止协助清理会删除 HKLM AllowExtend 而非留死 0，避免锁死普通用户再次勾选扩展屏。
                if (UseMachineScope)
                {
                    bool? machine = ReadValidFlag(RegistryHive.LocalMachine, "AllowExtend", "AllowExtendUtc", "AllowExtendSid");
                    if (machine.HasValue) return machine.Value;
                }
                bool? user = ReadValidFlag(RegistryHive.CurrentUser, "AllowExtend", "AllowExtendUtc", "AllowExtendSid");
                return user.HasValue && user.Value;
            }
        }

        public static void Set(bool allow)
        {
            WriteFlag(RegistryHive.CurrentUser, "AllowExtend", "AllowExtendUtc", "AllowExtendSid", allow);
            try
            {
                if (IsAdmin()) WriteFlag(RegistryHive.LocalMachine, "AllowExtend", "AllowExtendUtc", "AllowExtendSid", allow);
            }
            catch (Exception) { }
        }

        /// <summary>启动/停止协助时调用：清掉本机所有账号可见的授权状态（N02-1: 删除 HKLM 标志而非写死 0 锁死普通用户）。</summary>
        public static void Clear()
        {
            DeleteFlag(RegistryHive.CurrentUser, "AllowExtend", "AllowExtendUtc", "AllowExtendSid");
            try
            {
                if (IsAdmin()) DeleteFlag(RegistryHive.LocalMachine, "AllowExtend", "AllowExtendUtc", "AllowExtendSid");
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 统一清理扩展屏、多屏协同与应用共享三类“本次协助”授权，并写入全局撤销时间戳（VS-04），
        /// 即使由提权子进程或 SYSTEM 服务停止/到期，也能立即作废普通用户 HKCU 中残留的旧授权。
        /// </summary>
        public static void ClearAllAssistConsents()
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            WriteRevokedMarker(RegistryHive.CurrentUser, nowTicks);
            try
            {
                if (IsAdmin()) WriteRevokedMarker(RegistryHive.LocalMachine, nowTicks);
            }
            catch (Exception) { }
            Clear();
            try { NewLanVnc.Collab.CollabConsent.Clear(); } catch (Exception) { }
            try { NewLanVnc.AppShare.AppShareConsent.Clear(); } catch (Exception) { }
        }

        /// <summary>P2-54: 同步当前协助会话 ID 到 HKLM（显式保证普通用户只读可见，供 AgentHost 严格校验跨会话失效）。</summary>
        public static void PublishActiveSessionId(string sessionId)
        {
            try
            {
                if (!IsAdmin()) return;
                using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default))
                using (RegistryKey k = root.CreateSubKey(KeyPath))
                {
                    k.SetValue("ActiveSessionId", sessionId ?? "", RegistryValueKind.String);
                    k.SetValue("ActiveSessionStartUtc", string.IsNullOrEmpty(sessionId) ? 0L : DateTime.UtcNow.Ticks, RegistryValueKind.QWord);
                }
                RegStore.EnsurePublicReadConsentKeys();
            }
            catch (Exception) { }
        }

        internal const string PendingNextSessionSid = "PENDING_NEXT";

        /// <summary>P2-54 / N02-2 / N02-3 / R3-02-1: 统一解析当前会话 ID；服务模式下同时报告 HKLM 读取是否被 ACL 拒绝。</summary>
        internal static string ResolveCurrentSessionId()
        {
            bool denied;
            return ResolveCurrentSessionId(out denied);
        }

        internal static string ResolveCurrentSessionId(out bool hklmAccessDenied)
        {
            hklmAccessDenied = false;
            string sid = AssistState.CurrentSessionId;
            if (!string.IsNullOrEmpty(sid)) return sid;
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default))
                using (RegistryKey k = root.OpenSubKey(KeyPath))
                {
                    string v = k == null ? null : k.GetValue("ActiveSessionId") as string;
                    if (!string.IsNullOrEmpty(v)) return v;
                }
            }
            catch (UnauthorizedAccessException)
            {
                hklmAccessDenied = true;
            }
            catch (System.Security.SecurityException)
            {
                hklmAccessDenied = true;
            }
            catch (Exception) { }
            return "";
        }

        internal static string ResolveSessionIdForGrant()
        {
            string cur = ResolveCurrentSessionId();
            return string.IsNullOrEmpty(cur) ? PendingNextSessionSid : cur;
        }

        internal static bool IsConsentStillFresh(long grantedTicks, string grantedSid)
        {
            return IsConsentStillFresh(grantedTicks, grantedSid, null);
        }

        internal static bool IsConsentStillFresh(long grantedTicks, string grantedSid, Action<string> onBindPendingSid)
        {
            if (grantedTicks <= 0) return false;
            bool revokedDenied;
            long revokedTicks = ReadMaxRevokedTicks(out revokedDenied);
            if (revokedTicks > 0 && grantedTicks <= revokedTicks)
                return false;

            bool sidDenied;
            string curSid = ResolveCurrentSessionId(out sidDenied);
            // P2-54 / R3-02-1: 服务模式会话助手（UseMachineScope）若读 HKLM 授权状态遭权限拒绝，fail-closed 不得退化通配放行
            if (UseMachineScope && (sidDenied || revokedDenied))
                return false;

            if (!string.IsNullOrEmpty(curSid))
            {
                if (string.Equals(grantedSid, curSid, StringComparison.Ordinal))
                    return true;
                if (string.Equals(grantedSid, PendingNextSessionSid, StringComparison.Ordinal))
                {
                    // N02-3 / R3-02-1: PENDING_NEXT 仅在首次命中当前会话时一次性消费并原地绑定为 curSid，
                    // 彻底杜绝同一条预授权跨停服、跨新会话无限延续！
                    if (onBindPendingSid != null)
                    {
                        try { onBindPendingSid(curSid); } catch (Exception) { }
                    }
                    return true;
                }
                return false;
            }
            // 停服态仅允许处于预授权态的 PENDING_NEXT（历史旧 GUID SID 在停服态一律无效）
            return string.Equals(grantedSid, PendingNextSessionSid, StringComparison.Ordinal);
        }

        static long ReadMaxRevokedTicks(out bool hklmDenied)
        {
            hklmDenied = false;
            bool ignored;
            long a = ReadLong(RegistryHive.CurrentUser, KeyPath, "ConsentRevokedUtc", out ignored);
            long b = ReadLong(RegistryHive.LocalMachine, KeyPath, "ConsentRevokedUtc", out hklmDenied);
            return a > b ? a : b;
        }

        static void WriteRevokedMarker(RegistryHive hive, long ticks)
        {
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Default))
                using (RegistryKey k = root.CreateSubKey(KeyPath))
                    k.SetValue("ConsentRevokedUtc", ticks, RegistryValueKind.QWord);
                if (hive == RegistryHive.LocalMachine)
                    RegStore.EnsurePublicReadConsentKeys();
            }
            catch (Exception) { }
        }

        static void TryBindSidValue(RegistryHive hive, string path, string sidName, string newSid)
        {
            if (string.IsNullOrEmpty(newSid)) return;
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Default))
                using (RegistryKey k = root.OpenSubKey(path, true))
                {
                    if (k != null) k.SetValue(sidName, newSid, RegistryValueKind.String);
                }
            }
            catch (Exception) { }
        }

        static bool? ReadValidFlag(RegistryHive hive, string flagName, string utcName, string sidName)
        {
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Default))
                using (RegistryKey k = root.OpenSubKey(KeyPath))
                {
                    if (k == null) return null;
                    object v = k.GetValue(flagName);
                    if (!(v is int)) return null;
                    if ((int)v == 0) return false;
                    long ticks = 0;
                    object tv = k.GetValue(utcName);
                    if (tv is long) ticks = (long)tv;
                    string sid = k.GetValue(sidName) as string ?? "";
                    return IsConsentStillFresh(ticks, sid, delegate(string boundSid)
                    {
                        TryBindSidValue(hive, KeyPath, sidName, boundSid);
                    });
                }
            }
            catch (Exception) { }
            return null;
        }

        static void DeleteFlag(RegistryHive hive, string flagName, string utcName, string sidName)
        {
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Default))
                using (RegistryKey k = root.OpenSubKey(KeyPath, true))
                {
                    if (k == null) return;
                    try { k.DeleteValue(flagName, false); } catch (Exception) { }
                    try { k.DeleteValue(utcName, false); } catch (Exception) { }
                    try { k.DeleteValue(sidName, false); } catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        static void WriteFlag(RegistryHive hive, string flagName, string utcName, string sidName, bool allow)
        {
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Default))
                using (RegistryKey k = root.CreateSubKey(KeyPath))
                {
                    k.SetValue(flagName, allow ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue(utcName, allow ? DateTime.UtcNow.Ticks : 0L, RegistryValueKind.QWord);
                    k.SetValue(sidName, allow ? ResolveSessionIdForGrant() : "", RegistryValueKind.String);
                }
            }
            catch (Exception) { }
        }

        static long ReadLong(RegistryHive hive, string path, string name, out bool accessDenied)
        {
            accessDenied = false;
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Default))
                using (RegistryKey k = root.OpenSubKey(path))
                {
                    object v = k == null ? null : k.GetValue(name);
                    if (v is long) return (long)v;
                }
            }
            catch (UnauthorizedAccessException) { accessDenied = true; }
            catch (System.Security.SecurityException) { accessDenied = true; }
            catch (Exception) { }
            return 0;
        }

        static bool IsAdmin()
        {
            try
            {
                using (System.Security.Principal.WindowsIdentity id =
                    System.Security.Principal.WindowsIdentity.GetCurrent())
                {
                    System.Security.Principal.WindowsPrincipal p =
                        new System.Security.Principal.WindowsPrincipal(id);
                    return p.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                }
            }
            catch (Exception) { return false; }
        }
    }
}
