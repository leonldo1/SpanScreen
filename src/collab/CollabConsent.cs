using System;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace NewLanVnc.Collab
{
    /// <summary>
    /// 本机会话是否允许对端开启“多屏协同”。
    /// 与 DisplayConsent 一致：优先 HKCU，服务模式回退 HKLM；
    /// 若本机未预先开启，接受端在收到协同请求时可弹窗即时征询用户确认。
    /// </summary>
    internal static class CollabConsent
    {
        const string KeyPath = @"Software\NewLanVNC\Display";
        const string ValueName = "AllowCollab";

        /// <summary>自检模式可覆盖（null=正常读注册表/弹窗；true/false=直接返回）。</summary>
        public static bool? DebugOverride;

        public static bool Allow
        {
            get
            {
                if (DebugOverride.HasValue) return DebugOverride.Value;
                bool? v = ReadValid(RegistryHive.CurrentUser);
                if (!v.HasValue && DisplayConsent.UseMachineScope) v = ReadValid(RegistryHive.LocalMachine);
                return v.HasValue && v.Value;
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

        public static void Clear()
        {
            Write(RegistryHive.CurrentUser, false);
            try
            {
                if (IsAdmin()) Write(RegistryHive.LocalMachine, false);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 收到来自 peerHost 的多屏协同请求时核验授权：
        /// 1) 已预授权（或已允许扩展屏且用户本次同意）直接放行；
        /// 2) 否则在独立 STA 线程弹出置顶确认框（30 秒内人工点击允许/拒绝）。
        /// </summary>
        public static bool RequestApproval(string peerHost, string peerSideText)
        {
            if (DebugOverride.HasValue) return DebugOverride.Value;
            if (Allow) return true;

            string host = AppShare.AppSharePromptBuilder.SanitizeUntrustedText(peerHost, 64);
            if (string.IsNullOrEmpty(host)) host = "对端电脑";
            string msg = string.Format(
                "「{0}」请求与本机开启【多屏协同】。\r\n\r\n" +
                "开启后：\r\n" +
                "· 两台电脑均保留各自原生桌面\r\n" +
                "· 鼠标键盘可在两块屏幕间无缝穿越（对方位于本机{1}）\r\n" +
                "· 双方窗口可互拖到对方显示器独立显示与操作\r\n\r\n" +
                "随时可按 Ctrl+Alt+Shift+F12 释放键鼠或点击悬浮条断开。\r\n是否允许？",
                host, string.IsNullOrEmpty(peerSideText) ? "侧边" : peerSideText);
            return AppShare.AppShareConsent.ShowTimedConfirmDialog("SpanScreen 多屏协同请求", msg, 45);
        }

        static bool? ReadValid(RegistryHive hive)
        {
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Default))
                using (RegistryKey k = root.OpenSubKey(KeyPath))
                {
                    if (k == null) return null;
                    object v = k.GetValue(ValueName);
                    if (!(v is int)) return null;
                    if ((int)v == 0) return false;
                    long ticks = 0;
                    object tv = k.GetValue("AllowCollabUtc");
                    if (tv is long) ticks = (long)tv;
                    string sid = k.GetValue("AllowCollabSid") as string ?? "";
                    return DisplayConsent.IsConsentStillFresh(ticks, sid, delegate(string boundSid)
                    {
                        try
                        {
                            using (RegistryKey rw = root.OpenSubKey(KeyPath, true))
                            {
                                if (rw != null) rw.SetValue("AllowCollabSid", boundSid, RegistryValueKind.String);
                            }
                        }
                        catch (Exception) { }
                    });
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
                {
                    k.SetValue(ValueName, allow ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("AllowCollabUtc", allow ? DateTime.UtcNow.Ticks : 0L, RegistryValueKind.QWord);
                    k.SetValue("AllowCollabSid", allow ? DisplayConsent.ResolveSessionIdForGrant() : "", RegistryValueKind.String);
                }
            }
            catch (Exception) { }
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
