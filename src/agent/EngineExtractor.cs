using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;

namespace NewLanVnc
{
    internal static class EngineExtractor
    {
        public const string EngineVersion = "2.8.88-newlanvnc4";

        static readonly string[] Files64 =
        {
            "tvnserver.exe", "screenhooks32.dll", "screenhooks64.dll",
            "hookldr.exe", "sas.dll", "LICENSE.txt"
        };

        static readonly string[] Files32 =
        {
            "tvnserver.exe", "screenhooks32.dll", "sas.dll", "LICENSE.txt"
        };

        static bool Is64
        {
            get { return Environment.Is64BitOperatingSystem; }
        }

        static string ArchDir
        {
            get { return Is64 ? "engine64" : "engine32"; }
        }

        public static string Ensure(string dataDir)
        {
            string dest = Path.Combine(dataDir, "engine");
            string exe = Path.Combine(dest, "tvnserver.exe");
            string marker = Path.Combine(dest, "engine.version");
            string want = EngineVersion + "-" + (Is64 ? "x64" : "x86");
            bool stale = !File.Exists(exe) || !File.Exists(marker) ||
                File.ReadAllText(marker).Trim() != want;
            if (!stale) stale = !Verify(dest);
            if (stale)
            {
                if (File.Exists(exe)) StopLeftover(exe, dataDir);
                Directory.CreateDirectory(dest);
                foreach (string name in (Is64 ? Files64 : Files32))
                    CopyResource("NewLanVnc." + ArchDir + "." + name, Path.Combine(dest, name));
                CopyResource("NewLanVnc.engine.LICENSE-GPL-2.0.txt",
                    Path.Combine(dest, "LICENSE-GPL-2.0.txt"));
                CopyResource("NewLanVnc.engine.SOURCE-OFFER.txt",
                    Path.Combine(dest, "SOURCE-OFFER.txt"));
                File.WriteAllText(marker, want);
                if (Program.IsAdmin() && string.Equals(Path.GetFullPath(dataDir).TrimEnd('\\'),
                    Path.GetFullPath(ServicePaths.DataDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    ServiceInstaller.ProtectDirectoryTree(dest, true, true);
                }
                if (!Verify(dest)) throw new IOException("引擎文件校验失败");
                Log.Info("engine extracted to " + dest + " (" + want + ")");
            }
            return exe;
        }

        static bool Verify(string dest)
        {
            foreach (string name in (Is64 ? Files64 : Files32))
            {
                string expected = ExpectedHash(name);
                if (expected == null) continue;
                string path = Path.Combine(dest, name);
                try
                {
                    if (!File.Exists(path) || Sha256Hex(path) != expected)
                    {
                        Log.Info("engine verify failed: " + name);
                        return false;
                    }
                }
                catch (Exception) { return false; }
            }
            return true;
        }

        static string Sha256Hex(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
        }

        static string ExpectedHash(string name)
        {
            if (Is64)
            {
                switch (name)
                {
                    case "tvnserver.exe": return "9F8BD21633976ECF7C0FD004D4307B72C7601A7AB62CE487A5F8F0C2583916B7";
                    case "screenhooks64.dll": return "6BAB412C9386A780A6F87E25F631B6936012AD1A0C09278DFDAB2265069A5337";
                    case "screenhooks32.dll": return "E077FBCADB3143CB92BF2329FC03C777EB2DADC5A5B8E18833FFBA7034BFDDDA";
                    case "hookldr.exe": return "F5C3EBB552944C275475E0BA204E65F7AD64C6C1DF61090329BCFB9C5F456A7F";
                    case "sas.dll": return "212CDB17AC4E8FE6DB2D7ECEF95905F92F79F9785D4977ADF6E2173A957D3B20";
                }
            }
            else
            {
                switch (name)
                {
                    case "tvnserver.exe": return "9CC86BD51DF0E8400C1A25DEC5605CCCD2998D51571B5EFABD3FA28F58B1DEF3";
                    case "screenhooks32.dll": return "E077FBCADB3143CB92BF2329FC03C777EB2DADC5A5B8E18833FFBA7034BFDDDA";
                    case "sas.dll": return "C2904B2822B3C1B003A72F84D42FFBFDEFD253F322C99B77CF8A950F37C716E6";
                }
            }
            return null;
        }

        static void CopyResource(string name, string target)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (Stream src = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
                    {
                        if (src == null) throw new IOException("缺少引擎资源: " + name);
                        using (FileStream dst = File.Create(target))
                            src.CopyTo(dst);
                    }
                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(500);
                }
            }
            throw new IOException("无法释放引擎文件: " + target);
        }

        static void StopLeftover(string exe, string dataDir)
        {
            int pid;
            try { pid = int.Parse(File.ReadAllText(Path.Combine(dataDir, "server.pid")).Trim()); }
            catch (Exception) { return; }
            string path = NetInfo.ProcessImagePath(pid);
            if (path == null || !string.Equals(path, exe, StringComparison.OrdinalIgnoreCase)) return;
            // P1-03: 严禁以管理员/SYSTEM 身份执行哈希校验失败或被篡改的磁盘 tvnserver.exe！
            // 仅当磁盘映像与内嵌官方 SHA-256 完全一致时才优雅 shutdown；否则直接按 PID 终止。
            bool hashTrusted = false;
            try
            {
                string want = ExpectedHash("tvnserver.exe");
                hashTrusted = !string.IsNullOrEmpty(want) && File.Exists(exe) && Sha256Hex(exe) == want;
            }
            catch (Exception) { hashTrusted = false; }
            if (hashTrusted)
            {
                try
                {
                    SafeProcess.RunHidden(exe, "-controlapp -shutdown", 3000);
                }
                catch (Exception) { }
            }
            else
            {
                Log.Info("engine leftover hash mismatch, skipping -shutdown execution and terminating pid=" + pid);
            }
            if (!hashTrusted || !NetInfo.WaitPortFree(RegStore.ReadPort() + 10, 3))
            {
                IntPtr h = NativeMethods.OpenProcess(NativeMethods.PROCESS_TERMINATE, false, pid);
                if (h != IntPtr.Zero)
                {
                    NativeMethods.TerminateProcess(h, 0);
                    NativeMethods.CloseHandle(h);
                }
            }
        }
    }
}
