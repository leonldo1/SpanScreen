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

        static void AssertNoReparsePoint(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (Directory.Exists(path) || File.Exists(path))
            {
                FileAttributes attr = File.GetAttributes(path);
                if ((attr & FileAttributes.ReparsePoint) != 0)
                    throw new UnauthorizedAccessException("安全拦截：驱动目录或父目录为符号链接/目录联接：" + path);
            }
        }

        /// <summary>
        /// P2-37: 管理员提权安装专用——逐级校验并接管 NewLanVNC -> vdd -> Version 整条父链（拒绝一切目录联接），
        /// 清除子文件显式 ACE 后以 FileShare.Read 锁定核心驱动文件直到 SetupAPI 安装结束，彻底消除联接改向与 TOCTOU。
        /// </summary>
        public static string EnsureElevatedLocked(out string infPath, out List<FileStream> readLocks)
        {
            readLocks = new List<FileStream>();
            string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string appDir = Path.Combine(progData, "NewLanVNC");
            string vddRoot = Path.Combine(appDir, "vdd");
            string dir = Path.Combine(vddRoot, Version);

            // 逐级防目录联接 + 逐级接管属主与仅 SYSTEM/Administrators ACL，杜绝低权用户重命名父联接改向！
            AssertNoReparsePoint(appDir);
            Directory.CreateDirectory(appDir);
            NewLanVnc.ServiceInstaller.ProtectDirectoryTree(appDir, true, false);

            AssertNoReparsePoint(vddRoot);
            Directory.CreateDirectory(vddRoot);
            NewLanVnc.ServiceInstaller.ProtectDirectoryTree(vddRoot, true, false);

            AssertNoReparsePoint(dir);
            Directory.CreateDirectory(dir);
            NewLanVnc.ServiceInstaller.ProtectDirectoryTree(dir, true, true);

            if (!Verify(dir))
            {
                foreach (string name in Files)
                    Extract(ResourcePrefix + name, Path.Combine(dir, name));
                NewLanVnc.ServiceInstaller.ProtectDirectoryTree(dir, true, true);
            }
            try
            {
                foreach (KeyValuePair<string, string> kv in Hashes)
                {
                    string fp = Path.Combine(dir, kv.Key);
                    AssertNoReparsePoint(fp);
                    FileStream lockStream = new FileStream(fp, FileMode.Open, FileAccess.Read, FileShare.Read);
                    readLocks.Add(lockStream);
                    using (SHA256 sha = SHA256.Create())
                    {
                        string hex = BitConverter.ToString(sha.ComputeHash(lockStream)).Replace("-", "").ToLowerInvariant();
                        if (!string.Equals(hex, kv.Value, StringComparison.OrdinalIgnoreCase))
                            throw new IOException("虚拟显示驱动文件哈希校验失败: " + kv.Key);
                    }
                }
            }
            catch (Exception)
            {
                foreach (FileStream fs in readLocks) { try { fs.Dispose(); } catch (Exception) { } }
                readLocks.Clear();
                throw;
            }
            infPath = Path.Combine(dir, "MttVDD.inf");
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
