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
                // 当前用户自己的明确授权优先（界面就是在这个会话里点的"是"，不需要 UAC）；
                // 没写过才回退到 HKLM——那是"管理员账号界面 + 普通用户助手"的跨账号兜底。
                int? v = Read(RegistryHive.CurrentUser);
                if (!v.HasValue && UseMachineScope) v = Read(RegistryHive.LocalMachine);
                return v.HasValue && v.Value != 0;
            }
        }

        public static void Set(bool allow)
        {
            Write(RegistryHive.CurrentUser, allow);
            try
            {
                if (IsAdmin()) Write(RegistryHive.LocalMachine, allow);
            }
            catch (Exception) { }
        }

        /// <summary>启动/停止协助时调用：清掉本机所有账号可见的授权状态。</summary>
        public static void Clear()
        {
            Write(RegistryHive.CurrentUser, false);
            try
            {
                if (IsAdmin()) Write(RegistryHive.LocalMachine, false);
            }
            catch (Exception) { }
        }

        static int? Read(RegistryHive hive)
        {
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Default))
                using (RegistryKey k = root.OpenSubKey(KeyPath))
                {
                    object v = k == null ? null : k.GetValue("AllowExtend");
                    if (v is int) return (int)v;
                }
            }
            catch (Exception) { }
            return null;
        }

        static void Write(RegistryHive hive, bool allow)
        {
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Default))
                using (RegistryKey k = root.CreateSubKey(KeyPath))
                    k.SetValue("AllowExtend", allow ? 1 : 0, RegistryValueKind.DWord);
            }
            catch (Exception) { }
        }

        static bool IsAdmin()
        {
            try
            {
                System.Security.Principal.WindowsIdentity id =
                    System.Security.Principal.WindowsIdentity.GetCurrent();
                System.Security.Principal.WindowsPrincipal p =
                    new System.Security.Principal.WindowsPrincipal(id);
                return p.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch (Exception) { return false; }
        }
    }
}
