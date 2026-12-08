using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace NewLanVnc
{
    /// <summary>
    /// 协助会话状态（跨重启恢复的依据）：到期时间、启动信息、时钟校正标记。
    /// 服务启动时校验：缺失/过期 → 拒绝提供服务；未过期 → 继续，并到期自停。
    /// 文件在 DataDir 下，只有 SYSTEM/Administrators 可写（与目录 ACL 一致）。
    /// </summary>
    internal static class AssistState
    {
        public const int LifetimeHours = 24;

        // 正常关机过夜（十几小时）不算跳变；只有超过 24 小时的空档且已判过期才怀疑时钟被跳。
        const long ClockJumpSeconds = 24 * 3600;
        const long ClockBackSeconds = 5 * 60;

        public static string FilePath
        {
            get { return Path.Combine(ServicePaths.DataDir, "assist.state"); }
        }

        public sealed class State
        {
            public DateTime ExpireUtc;
            public DateTime StartedUtc;
            public DateTime LastCheckUtc;
            public long LastRemainingSeconds;
            public int Port;
            public string StartedBy = "";
            public bool ClockFixUsed;
            public bool Extended;   // 是否已用过「延长 24 小时」（只允许一次）
            /// <summary>不限期：为 true 时忽略 ExpireUtc（不能用 ExpireUtc=0 表示，0 会被当成损坏）。</summary>
            public bool Unlimited;
        }

        /// <summary>
        /// 「启动协助」时写入。lifetimeHours ≤ 0 表示不限期（unlimited=1），
        /// 否则从当前时刻起算，不因重连延长。
        /// </summary>
        public static void Begin(int port, string startedBy, int lifetimeHours = LifetimeHours)
        {
            DateTime now = DateTime.UtcNow;
            State s = new State();
            s.StartedUtc = now;
            if (lifetimeHours <= 0)
            {
                s.Unlimited = true;
                s.ExpireUtc = DateTime.MaxValue;
                s.LastRemainingSeconds = long.MaxValue;
            }
            else
            {
                s.ExpireUtc = now.AddHours(lifetimeHours);
                s.LastRemainingSeconds = (long)TimeSpan.FromHours(lifetimeHours).TotalSeconds;
            }
            s.LastCheckUtc = now;
            s.Port = port;
            s.StartedBy = startedBy ?? "";
            s.ClockFixUsed = false;
            s.Extended = false;
            Write(s);
            Log.Info("assist state begin port=" + port + " expire=" + s.ExpireUtc.ToString("u"));
        }

        public static void Clear()
        {
            try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch (Exception) { }
        }

        /// <summary>
        /// 读取并判断是否仍有效。返回 null 表示无状态/已过期（不提供服务）。
        ///
        /// 时钟跳变兜底：加域后可能向域控同步 NTP 导致系统时间前跳。
        /// - 回拨（now &lt; lastCheck - 5min）或前跳超过 24h，且已判过期；
        /// - 整个会话只允许校正一次；
        /// - 校正后只补 min(剩余, 1 小时)，避免"停机一周后满血复活"。
        /// </summary>
        public static State LoadValid()
        {
            State s = Read();
            if (s == null) return null;
            if (s.Unlimited)
            {
                // 不限期：只刷新检查时间，供托盘/审计显示；不参与过期判断
                s.LastCheckUtc = DateTime.UtcNow;
                s.LastRemainingSeconds = long.MaxValue;
                Write(s);
                return s;
            }
            DateTime now = DateTime.UtcNow;
            long remain = (long)(s.ExpireUtc - now).TotalSeconds;

            bool back = now < s.LastCheckUtc.AddSeconds(-ClockBackSeconds);
            long elapsed = (long)(now - s.LastCheckUtc).TotalSeconds;
            bool forwardJump = elapsed > ClockJumpSeconds;

            // 回拨会让 remain 变成极大正数，必须在"未过期直接返回"之前处理，
            // 否则后面的 back 检测永远走不到（时钟被往回调就能无限续命）。
            // 前跳只有在"确实已经过期"时才校正：笔记本合盖 >24 小时唤醒时 remain 通常还很大，
            // 直接按跳变砍到 1 小时会白白缩短有效期（2026-12-07 实测）。
            bool forwardSuspect = forwardJump && remain <= 0;
            if ((back || forwardSuspect) && !s.ClockFixUsed && s.LastRemainingSeconds > 600)
            {
                s.ClockFixUsed = true;
                long give = Math.Min(s.LastRemainingSeconds, 3600);
                s.ExpireUtc = now.AddSeconds(give);
                s.LastCheckUtc = now;
                s.LastRemainingSeconds = give;
                Write(s);
                Log.Info("assist state clock fix applied (" + (back ? "back" : "forward") +
                    "), remaining=" + give + "s");
                return s;
            }

            if (remain > 0) return s;

            Clear();
            return null;
        }

        /// <summary>
        /// 只读快照：给主界面显示剩余时间。不做时钟校正、不写文件、不清过期状态，
        /// 避免 UI 进程与服务进程并发写 assist.state。
        /// </summary>
        public static State Peek()
        {
            try { return Read(); } catch (Exception) { return null; }
        }

        /// <summary>
        /// 本机手动「延长 24 小时」：整个会话只允许一次，在原到期时间上加 24 小时。
        /// 不能写成 now+24h：那会把默认 7 天反手砍成 1 天（W3）。
        /// 返回 false 表示无有效会话、已过期或已经延长过。
        /// </summary>
        public static bool ExtendOnce(out long remainingSeconds)
        {
            remainingSeconds = 0;
            State s = Read();
            if (s == null || s.Extended || s.Unlimited) return false;   // 不限期无需延长
            DateTime now = DateTime.UtcNow;
            if (s.ExpireUtc <= now) return false;                        // 已过期，没有可延长的会话
            s.Extended = true;
            s.ExpireUtc = s.ExpireUtc.AddHours(LifetimeHours);
            s.LastCheckUtc = now;
            s.LastRemainingSeconds = (long)(s.ExpireUtc - now).TotalSeconds;
            Write(s);
            remainingSeconds = s.LastRemainingSeconds;
            Log.Info("assist state extended by 24h, remaining=" + remainingSeconds + "s");
            Log.Audit("assist_extend", "by", "local_user");
            return true;
        }

        /// <summary>运行中定期刷新"最后检查时间 + 剩余秒数"，供下次启动判断时钟跳变。</summary>
        public static void Touch()
        {
            State s = Read();
            if (s == null) return;
            DateTime now = DateTime.UtcNow;
            s.LastCheckUtc = now;
            long remain = (long)(s.ExpireUtc - now).TotalSeconds;
            s.LastRemainingSeconds = remain > 0 ? remain : 0;
            Write(s);
        }

        static State Read()
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                State s = new State();
                foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    string k = line.Substring(0, i).Trim();
                    string v = line.Substring(i + 1).Trim();
                    switch (k)
                    {
                        case "expireUtc": s.ExpireUtc = FromTicks(v); break;
                        case "startedUtc": s.StartedUtc = FromTicks(v); break;
                        case "lastCheckUtc": s.LastCheckUtc = FromTicks(v); break;
                        case "lastRemaining":
                            {
                                long t;
                                if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out t))
                                    s.LastRemainingSeconds = t;
                                break;
                            }
                        case "port":
                            {
                                int p;
                                if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out p))
                                    s.Port = p;
                                break;
                            }
                        case "startedBy": s.StartedBy = v; break;
                        case "clockFixUsed": s.ClockFixUsed = v == "1"; break;
                        case "extended": s.Extended = v == "1"; break;
                        case "unlimited": s.Unlimited = v == "1"; break;
                    }
                }
                if (s.ExpireUtc == DateTime.MinValue) return null;
                return s;
            }
            catch (Exception) { return null; }
        }

        static DateTime FromTicks(string v)
        {
            long t;
            if (!long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out t)) return DateTime.MinValue;
            if (t <= 0) return DateTime.MinValue;
            return new DateTime(t, DateTimeKind.Utc);
        }

        static void Write(State s)
        {
            try
            {
                Directory.CreateDirectory(ServicePaths.DataDir);
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("expireUtc=" + s.ExpireUtc.Ticks.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("startedUtc=" + s.StartedUtc.Ticks.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("lastCheckUtc=" + s.LastCheckUtc.Ticks.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("lastRemaining=" + s.LastRemainingSeconds.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("port=" + s.Port.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("startedBy=" + (s.StartedBy ?? ""));
                sb.AppendLine("clockFixUsed=" + (s.ClockFixUsed ? "1" : "0"));
                sb.AppendLine("extended=" + (s.Extended ? "1" : "0"));
                sb.AppendLine("unlimited=" + (s.Unlimited ? "1" : "0"));
                // 原子写：强制断电/重启时不会留下半截状态文件（.tmp + Replace）。
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(FilePath))
                {
                    try { File.Replace(tmp, FilePath, null); }
                    catch (Exception)
                    {
                        File.Copy(tmp, FilePath, true);
                        try { File.Delete(tmp); } catch (Exception) { }
                    }
                }
                else File.Move(tmp, FilePath);
            }
            catch (Exception e) { Log.Info("assist state write: " + e.Message); }
        }
    }
}
