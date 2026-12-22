using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace NewLanVnc.Entry
{
    /// <summary>
    /// 方案 B 的协助控制。
    ///
    /// 权限边界（已确认的红线）：
    /// - 普通权限只做只读查询：SCM 状态（SC_MANAGER_CONNECT）、HKCU、TCP 连接计数。
    /// - 「开启协助 / 停止协助 / 装服务 / 改端口密码」只在提权子进程里做
    ///   （--assist-start / --assist-stop），主界面永远不会自己提权。
    ///
    /// 连接信息（端口 / 密码 / 到期）由提权子进程写进用户目录的 DPAPI 文件，
    /// 供普通权限界面显示——因为 HKLM 的服务配置被收紧成只有 SYSTEM/管理员可读。
    /// </summary>
    internal static class AssistService
    {
        internal sealed class Status
        {
            public bool Installed;
            public bool Running;
            public bool EngineRunning;
            public bool NeedsUpdate;
            public int Port = 16000;
            public string Password;
            public int Viewers;
            public string ViewerIp;
            public DateTime? ExpireUtc;
            /// <summary>本次协助是否已经用过「延长 24 小时」（assist.info 持久化，重启后仍置灰）。</summary>
            public bool Extended;
            /// <summary>连接信息是否可读（提权账户与当前账户不同的时候读不到）。</summary>
            public bool InfoReadable;
            public string PrimaryIp;
        }

        /// <summary>
        /// 「延长 24 小时」成功后同步用户目录的 assist.info：
        /// 普通权限界面读的是这份缓存，不同步的话倒计时会停在旧值。
        /// </summary>
        internal static void SyncExtendedInfo(long remainingSeconds)
        {
            try
            {
                int port;
                string pw;
                DateTime? exp;
                bool extended;
                if (!TryReadInfo(out port, out pw, out exp, out extended)) return;
                WriteInfo(port, pw, DateTime.UtcNow.AddSeconds(Math.Max(60, remainingSeconds)), true);
            }
            catch (Exception e) { NewLanVnc.Log.Info("sync extended info failed: " + e.Message); }
        }

        // ------------------------------------------------------------------
        // 只读状态（普通权限）
        // ------------------------------------------------------------------
        internal static Status Read()
        {
            Status s = new Status();
            try { s.Installed = NewLanVnc.ServiceInstaller.IsInstalled; } catch (Exception) { }
            try { s.Running = NewLanVnc.ServiceInstaller.IsRunning; } catch (Exception) { }
            try { s.EngineRunning = NewLanVnc.ServiceInstaller.EngineRunning; } catch (Exception) { }
            try { s.NeedsUpdate = s.Installed && NewLanVnc.ServiceInstaller.NeedsUpdate; } catch (Exception) { }

            int port; string pw; DateTime? exp; bool extended;
            if (s.Running && TryReadInfo(out port, out pw, out exp, out extended))
            {
                // 只有服务在跑时，assist.info 才是本次会话的真实连接信息。
                s.Port = port;
                s.Password = pw;
                s.ExpireUtc = exp;
                s.Extended = extended;
                s.InfoReadable = true;
            }
            else
            {
                // 停止状态以注册表为准（HKCU 的端口/密码就是"下次启动"要用的值）。
                // 同时删掉上次会话留下的 assist.info：否则停掉服务后界面会一直显示旧端口，
                // 也避免"刚改成 16000 却还显示 15900"这种错觉。
                if (!s.Running) DeleteInfo();
                try { s.Port = NewLanVnc.RegStore.ReadPort(); } catch (Exception) { }
                if (!s.Running)
                {
                    // 服务在跑但读不到连接信息时不回退：扩展屏主机引擎（HostEngine）会临时占用
                    // 同一个 HKCU 引擎键写随机密码，回退会把它误当成协助密码显示出来。
                    try { s.Password = NewLanVnc.RegStore.ReadPassword(); } catch (Exception) { }
                }
            }

            try
            {
                System.Collections.Generic.List<NewLanVnc.IpInfo> ips = NewLanVnc.NetInfo.ListIpv4();
                if (ips != null && ips.Count > 0) s.PrimaryIp = ips[0].Ip;
            }
            catch (Exception) { }

            if (s.Running)
            {
                // 引擎端口 = 对外端口 + 10；数已建立连接数就是"正在被查看的人数"。
                try { s.Viewers = NewLanVnc.NetInfo.CountEstablished(s.Port + 10); } catch (Exception) { }
                try { s.ViewerIp = NewLanVnc.NetInfo.FirstEstablishedRemote(s.Port + 10); } catch (Exception) { }
            }
            return s;
        }

        // ------------------------------------------------------------------
        // 敏感动作（只在提权子进程里调用）
        // ------------------------------------------------------------------
        internal static string Start(int port, int hours)
        {
            if (!NewLanVnc.Program.IsAdmin()) return "需要管理员权限。";
            if (port < 1024 || port > 65525) return "端口需在 1024–65525 之间。";

            string error;
            bool needInstall = !NewLanVnc.ServiceInstaller.IsInstalled || NewLanVnc.ServiceInstaller.NeedsUpdate;
            if (needInstall)
            {
                // 界面上的"随机"按钮生成的密码优先；没有就用策略生成的值。
                string pw = TakePendingPassword();
                if (string.IsNullOrEmpty(pw) || NewLanVnc.PasswordPolicy.IsWeak(pw))
                    pw = NewLanVnc.PasswordPolicy.EnsureService(port);
                error = NewLanVnc.ServiceInstaller.Install(port, pw, hours);
            }
            else
            {
                // 已装过服务：界面点「随机」生成的新密码也要落进服务配置，否则启动后密码弹回旧值。
                string pending = TakePendingPassword();
                if (!string.IsNullOrEmpty(pending) && !NewLanVnc.PasswordPolicy.IsWeak(pending))
                {
                    string pwErr = NewLanVnc.ServiceInstaller.SetPassword(pending);
                    if (pwErr != null) return pwErr;
                }
                error = NewLanVnc.ServiceInstaller.StartService(port, hours);
            }
            if (error != null) return error;

            // 注意：这里不要清扩展屏授权。用户可能在"停止"状态下先点「允许扩展屏」
            // 再启动协助，那是明确的下一次授权意图。上一场授权的作废在
            // Stop()（提权进程）和工作台"运行→停止/首轮"两个时机完成（W1）。

            // 让普通权限界面能显示连接信息：端口 / 密码 / 到期写进用户目录（DPAPI CurrentUser）。
            // 不限期（hours <= 0）必须写 DateTime.MaxValue：按 UtcNow 写会被界面判成"已到期"。
            string servicePw = null;
            try { servicePw = NewLanVnc.RegStore.ReadServicePassword(); } catch (Exception) { }
            if (!string.IsNullOrEmpty(servicePw))
            {
                DateTime expire = hours <= 0 ? DateTime.MaxValue : DateTime.UtcNow.AddHours(hours);
                try { WriteInfo(port, servicePw, expire); }
                catch (Exception e) { NewLanVnc.Log.Info("write assist info failed: " + e.Message); }
            }
            return null;
        }

        internal static string Stop()
        {
            if (!NewLanVnc.Program.IsAdmin()) return "需要管理员权限。";
            string error = NewLanVnc.ServiceInstaller.StopService();
            // 协助结束即撤销「仅本次」的三类授权并写全局撤销时间戳，作废普通用户 HKCU 残留（VS-04）。
            NewLanVnc.DisplayConsent.ClearAllAssistConsents();
            return error;
        }

        // ------------------------------------------------------------------
        // 结果文件：提权子进程写，普通权限界面读
        // ------------------------------------------------------------------
        static string ResultPath { get { return Path.Combine(InfoDir, "assist-result.txt"); } }

        internal static void WriteResult(string error)
        {
            try
            {
                Directory.CreateDirectory(InfoDir);
                string text = (error == null ? "ok" : "error") + "\r\n" + (error ?? "");
                File.WriteAllText(ResultPath, text, Encoding.UTF8);
            }
            catch (Exception) { }
        }

        /// <summary>拉起提权子进程之前调用：删掉上一次的结果，避免把旧结果当成本次结果。</summary>
        internal static void ClearResult()
        {
            try { if (File.Exists(ResultPath)) File.Delete(ResultPath); }
            catch (Exception) { }
        }

        /// <summary>
        /// 读提权子进程的结果。readable=false 表示读不到（文件不存在，或提权用的是另一个管理员账户）。
        /// readable=true 时 error 为 null 表示成功，否则是错误文字。
        /// </summary>
        internal static bool TryReadResult(out string error)
        {
            error = null;
            try
            {
                if (!File.Exists(ResultPath)) return false;
                string[] lines = File.ReadAllLines(ResultPath, Encoding.UTF8);
                if (lines.Length >= 1 && lines[0].Trim() == "ok") return true;
                error = lines.Length >= 2 && lines[1].Length > 0 ? lines[1] : "未知错误";
                return true;
            }
            catch (Exception) { return false; }
        }

        // ------------------------------------------------------------------
        // 连接信息（DPAPI CurrentUser）
        // ------------------------------------------------------------------
        static string InfoDir
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
            }
        }

        static string InfoPath { get { return Path.Combine(InfoDir, "assist.info"); } }

        /// <summary>删除上次会话留下的连接信息缓存（服务已停止时它不再有效）。</summary>
        static void DeleteInfo()
        {
            try { if (File.Exists(InfoPath)) File.Delete(InfoPath); } catch (Exception) { }
        }
        static string PendingPath { get { return Path.Combine(InfoDir, "assist-pending.pw"); } }

        /// <summary>界面"随机"按钮生成的下一个密码（DPAPI 存，下次启动协助时生效并删除）。</summary>
        internal static void WritePendingPassword(string pw)
        {
            try
            {
                Directory.CreateDirectory(InfoDir);
                byte[] data = ProtectedData.Protect(Encoding.UTF8.GetBytes(pw ?? ""), null,
                    DataProtectionScope.CurrentUser);
                File.WriteAllBytes(PendingPath, data);
            }
            catch (Exception e) { NewLanVnc.Log.Info("write pending password: " + e.Message); }
        }

        internal static string ReadPendingPassword()
        {
            try
            {
                if (!File.Exists(PendingPath)) return null;
                byte[] raw = ProtectedData.Unprotect(File.ReadAllBytes(PendingPath), null,
                    DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(raw).Trim();
            }
            catch (Exception) { return null; }
        }

        static string TakePendingPassword()
        {
            string pw = ReadPendingPassword();
            try { if (File.Exists(PendingPath)) File.Delete(PendingPath); } catch (Exception) { }
            return pw;
        }

        /// <summary>生成 8 位随机密码（与引擎一致：排除易混淆字符）。</summary>
        internal static string NewRandomPassword()
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";
            byte[] raw = new byte[8];
            using (System.Security.Cryptography.RNGCryptoServiceProvider rng =
                new System.Security.Cryptography.RNGCryptoServiceProvider())
                rng.GetBytes(raw);
            StringBuilder sb = new StringBuilder(8);
            foreach (byte b in raw) sb.Append(chars[b % chars.Length]);
            return sb.ToString();
        }

        static void WriteInfo(int port, string password, DateTime expireUtc, bool extended = false)
        {
            string text = port.ToString(CultureInfo.InvariantCulture) + "\n"
                        + password + "\n"
                        + expireUtc.ToString("o", CultureInfo.InvariantCulture) + "\n"
                        + (extended ? "1" : "0");
            byte[] data = ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(InfoDir);
            File.WriteAllBytes(InfoPath, data);
        }

        static bool TryReadInfo(out int port, out string password, out DateTime? expireUtc, out bool extended)
        {
            port = 0; password = null; expireUtc = null; extended = false;
            try
            {
                if (!File.Exists(InfoPath)) return false;
                byte[] raw = ProtectedData.Unprotect(File.ReadAllBytes(InfoPath), null, DataProtectionScope.CurrentUser);
                string[] lines = Encoding.UTF8.GetString(raw).Split('\n');
                if (lines.Length < 3) return false;
                if (!int.TryParse(lines[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out port)) return false;
                password = lines[1].Trim();
                DateTime d;
                if (DateTime.TryParse(lines[2].Trim(), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out d)) expireUtc = d;
                // 第四行是 extended 标记；旧版文件没有这一行，按未延长处理。
                extended = lines.Length >= 4 && lines[3].Trim() == "1";
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>不限期（assist.info 里写的是 DateTime.MaxValue）。</summary>
        internal static bool IsUnlimited(DateTime? expireUtc)
        {
            return expireUtc != null && expireUtc.Value.Year >= 9000;
        }

        /// <summary>剩余有效期文字；没有到期信息时返回空串。</summary>
        internal static string ExpiryText(DateTime? expireUtc)
        {
            if (expireUtc == null) return "";
            if (expireUtc.Value.Year >= 9000) return "不限期";
            TimeSpan left = expireUtc.Value - DateTime.UtcNow;
            if (left.TotalSeconds <= 0) return "已到期";
            if (left.TotalDays >= 1) return string.Format("剩余 {0} 天 {1} 小时", (int)left.TotalDays, left.Hours);
            return string.Format("剩余 {0} 小时 {1} 分", (int)left.TotalHours, left.Minutes);
        }
    }
}
