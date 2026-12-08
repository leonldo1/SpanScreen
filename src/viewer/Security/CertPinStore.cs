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
            try
            {
                if (!File.Exists(PinPath)) return map;
                foreach (string line in File.ReadAllLines(PinPath))
                {
                    int idx = line.IndexOf('=');
                    if (idx <= 0) continue;
                    map[line.Substring(0, idx).Trim()] = line.Substring(idx + 1).Trim();
                }
            }
            catch (Exception e) { Log.Write("pin load: " + e.Message); }
            return map;
        }

        static void Save(Dictionary<string, string> map)
        {
            try
            {
                List<string> lines = new List<string>();
                foreach (KeyValuePair<string, string> kv in map) lines.Add(kv.Key + "=" + kv.Value);
                File.WriteAllLines(PinPath, lines.ToArray());
            }
            catch (Exception e) { Log.Write("pin save: " + e.Message); }
        }
    }
}
