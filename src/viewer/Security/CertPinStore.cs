using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace NewLanVncViewer
{
    internal sealed class CertCheckResult
    {
        public bool Ok;
        public bool FirstUse;
        public bool Mismatch;
        public string Fingerprint;
        public string KnownFingerprint;
    }

    /// <summary>首次连接未获得用户确认（或没有确认回调）：调用方据此区分"证书类拒绝"。</summary>
    internal sealed class CertNotTrustedException : Exception
    {
        public CertNotTrustedException(string message) : base(message) { }
    }

    internal sealed class CertMismatchException : Exception
    {
        public string Host;
        public int Port;
        public string OldFingerprint;
        public string NewFingerprint;

        public CertMismatchException(string host, int port, string oldFingerprint, string newFingerprint)
            : base("TLS 证书指纹已变化")
        {
            Host = host;
            Port = port;
            OldFingerprint = oldFingerprint;
            NewFingerprint = newFingerprint;
        }
    }

    internal static class CertPinStore
    {
        static readonly object Lk = new object();

        // P1-01/P1-02: 内存级期望指纹表（粘贴含指纹的邀请信息时记入，15 分钟有效、不直接落盘）：
        // 首次连接匹配则 0 弹窗离线验证通过并落盘；不匹配则作为 MITM 警报拦截。
        sealed class ExpectedPinEntry
        {
            public string Fingerprint;
            public long ExpireUtcTicks;
        }
        static readonly Dictionary<string, ExpectedPinEntry> ExpectedPins =
            new Dictionary<string, ExpectedPinEntry>(StringComparer.OrdinalIgnoreCase);

        static string NormalizeFingerprint(string fp)
        {
            if (string.IsNullOrEmpty(fp)) return "";
            System.Text.StringBuilder sb = new System.Text.StringBuilder(fp.Length);
            for (int i = 0; i < fp.Length; i++)
            {
                char c = fp[i];
                if ((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))
                    sb.Append(char.ToUpperInvariant(c));
            }
            return sb.ToString();
        }

        public static void RememberExpectedFingerprint(string host, int port, string fingerprint)
        {
            if (string.IsNullOrEmpty(host) || port < 1 || port > 65535) return;
            string norm = NormalizeFingerprint(fingerprint);
            if (norm.Length < 16) return;
            string key = host.Trim() + ":" + port;
            long now = DateTime.UtcNow.Ticks;
            lock (Lk)
            {
                if (ExpectedPins.Count >= 64)
                {
                    List<string> stale = new List<string>();
                    foreach (KeyValuePair<string, ExpectedPinEntry> kv in ExpectedPins)
                        if (kv.Value.ExpireUtcTicks <= now) stale.Add(kv.Key);
                    foreach (string k in stale) ExpectedPins.Remove(k);
                    if (ExpectedPins.Count >= 64) ExpectedPins.Clear();
                }
                ExpectedPinEntry e = new ExpectedPinEntry();
                e.Fingerprint = norm;
                e.ExpireUtcTicks = now + TimeSpan.FromMinutes(15).Ticks;
                ExpectedPins[key] = e;
            }
        }

        /// <summary>
        /// 检查首次连接证书是否匹配来自邀请信息的期望指纹。
        /// hadExpected=true 且返回 true 表示离线验证通过（0 弹窗）；
        /// hadExpected=true 且返回 false 表示与邀请指纹冲突（疑似 MITM），out expectedFp 返回期望值。
        /// </summary>
        public static bool CheckExpectedFingerprint(string host, int port, string actualFingerprint,
            out bool hadExpected, out string expectedFp)
        {
            hadExpected = false;
            expectedFp = null;
            if (string.IsNullOrEmpty(host)) return false;
            string key = host.Trim() + ":" + port;
            long now = DateTime.UtcNow.Ticks;
            lock (Lk)
            {
                ExpectedPinEntry e;
                if (!ExpectedPins.TryGetValue(key, out e)) return false;
                if (e.ExpireUtcTicks <= now)
                {
                    ExpectedPins.Remove(key);
                    return false;
                }
                hadExpected = true;
                expectedFp = e.Fingerprint;
                string actual = NormalizeFingerprint(actualFingerprint);
                if (actual.Length < 16) return false;
                // 支持完整 64 位精确匹配或 >=16 位前缀匹配（兼容人读短码）
                if (e.Fingerprint.Length >= 64)
                    return string.Equals(actual, e.Fingerprint, StringComparison.OrdinalIgnoreCase);
                return actual.StartsWith(e.Fingerprint, StringComparison.OrdinalIgnoreCase);
            }
        }

        static string PinPath
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NewLanVNC");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "known_hosts.txt");
            }
        }

        public static CertCheckResult Check(string host, int port, X509Certificate cert)
        {
            CertCheckResult r = new CertCheckResult();
            if (cert == null) return r;
            using (SHA256 sha = SHA256.Create())
                r.Fingerprint = BitConverter.ToString(sha.ComputeHash(cert.GetRawCertData())).Replace("-", "");
            string key = host + ":" + port;
            lock (Lk)
            {
                Dictionary<string, string> map = Load();
                string known;
                if (!map.TryGetValue(key, out known))
                {
                    // 不在这里落盘：首次信任必须先让用户核对指纹，
                    // 确认后由调用方调用 Trust() 写入；取消则下次还会提示。
                    r.FirstUse = true;
                    r.Ok = true;
                    return r;
                }
                if (string.Equals(known, r.Fingerprint, StringComparison.OrdinalIgnoreCase))
                {
                    r.Ok = true;
                    return r;
                }
                r.Mismatch = true;
                r.KnownFingerprint = known;
                return r;
            }
        }

        public static void Trust(string host, int port, string fingerprint)
        {
            lock (Lk)
            {
                Dictionary<string, string> map = Load();
                map[host + ":" + port] = fingerprint;
                Save(map);
            }
        }

        static Dictionary<string, string> Load()
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string path = PinPath;
            if (!File.Exists(path)) return map;
            // VR-05: 仅 FileNotFoundException 返回空表；杀软/并发瞬时文件锁重试 3 次，
            // 仍失败时 Fail-Closed 抛异常，绝不静默返回空字典放行 MITM 或覆盖清空 known_hosts.txt。
            Exception lastErr = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    map.Clear();
                    foreach (string line in File.ReadAllLines(path))
                    {
                        int idx = line.IndexOf('=');
                        if (idx <= 0) continue;
                        map[line.Substring(0, idx).Trim()] = line.Substring(idx + 1).Trim();
                    }
                    return map;
                }
                catch (FileNotFoundException)
                {
                    return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
                catch (Exception e)
                {
                    lastErr = e;
                    System.Threading.Thread.Sleep(50);
                }
            }
            Log.Write("pin load fail-closed: " + (lastErr != null ? lastErr.Message : "unknown"));
            throw new IOException("无法读取已信任主机证书库 known_hosts.txt（已中止连接以防降级）：" +
                (lastErr != null ? lastErr.Message : "I/O 错误"), lastErr);
        }

        static void Save(Dictionary<string, string> map)
        {
            string path = PinPath;
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            Exception lastErr = null;
            // P2-03: 证书钉扎保存失败绝不能静默吞掉放行，重试 3 次仍失败时抛出异常中止连接。
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    List<string> lines = new List<string>();
                    foreach (KeyValuePair<string, string> kv in map) lines.Add(kv.Key + "=" + kv.Value);
                    File.WriteAllLines(tmp, lines.ToArray());
                    // VR-05: 原子替换落盘，避免并发读或崩溃时留下半截文件。
                    if (File.Exists(path)) File.Replace(tmp, path, null);
                    else File.Move(tmp, path);
                    return;
                }
                catch (Exception e)
                {
                    lastErr = e;
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }
                    System.Threading.Thread.Sleep(50);
                }
            }
            Log.Write("pin save fail-closed: " + (lastErr != null ? lastErr.Message : "unknown"));
            throw new IOException("无法保存已信任主机证书库 known_hosts.txt（已中止连接以防降级）：" +
                (lastErr != null ? lastErr.Message : "I/O 错误"), lastErr);
        }
    }
}
