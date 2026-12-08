using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;

namespace NewLanVncViewer
{
    /// <summary>
    /// 内置的 Virtual-Display-Driver 24.12.24 x64（MIT，SignPath UMDF 签名）。
    /// 只从 exe 资源释放，不从网络下载；释放后逐个校验 SHA-256。
    /// </summary>
    internal static class VddPackage
    {
        public const string Version = "24.12.24-x64";
        public const string HardwareId = @"Root\MttVDD";
        public const string DisplayName = "MttVDD";
        const string ResourcePrefix = "NewLanVncViewer.vdd.";

        static readonly string[] Files =
        {
            "MttVDD.dll", "MttVDD.inf", "mttvdd.cat", "vdd_settings.xml",
            "LICENSE.txt", "NOTICE.txt"
        };

        static readonly Dictionary<string, string> Hashes =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "MttVDD.dll", "c9ca837f57a98fbd43bc416a7f535a95843626e7759eaf85cf0cd7ce334dbb05" },
                { "MttVDD.inf", "550d211fe481e74dfe3f9d724ed78be48b3a9113405965d683d9373e8d672f5d" },
                { "mttvdd.cat", "08a0093fc9b2e32b287a6f8a77ca4de0a31830d29fc33d2b13a918dc859468f6" },
                { "vdd_settings.xml", "edb2501d6d5da17f66d15d4b97a6f4a3f0d8963165ac4a6a6259d95118288020" },
            };

        public static string DriverDir
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "NewLanVNC", "vdd", Version);
            }
        }

        public static string InfPath { get { return Path.Combine(DriverDir, "MttVDD.inf"); } }

        public static string Ensure()
        {
            string dir = DriverDir;
            if (Verify(dir)) return dir;
            Directory.CreateDirectory(dir);
            foreach (string name in Files)
                Extract(ResourcePrefix + name, Path.Combine(dir, name));
            if (!Verify(dir)) throw new IOException("虚拟显示驱动包校验失败");
            Log.Write("vdd package extracted: " + dir);
            return dir;
        }

        public static bool Verify(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            foreach (KeyValuePair<string, string> kv in Hashes)
            {
                string path = Path.Combine(dir, kv.Key);
                try
                {
                    if (!File.Exists(path) || Sha256Hex(path) != kv.Value) return false;
                }
                catch (Exception) { return false; }
            }
            return true;
        }

        static string Sha256Hex(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        }

        static void Extract(string resource, string target)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (Stream src = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
                    {
                        if (src == null) throw new IOException("缺少驱动资源: " + resource);
                        using (FileStream dst = File.Create(target))
                            src.CopyTo(dst);
                    }
                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(300);
                }
            }
            throw new IOException("无法释放驱动文件: " + target);
        }
    }
}
