using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;

namespace NewLanVncViewer
{
    /// <summary>
    /// 控制端主机 A 内置的 TightVNC 引擎（GPL-2.0），只用于本机采集虚拟屏，
    /// 用户态 -run、仅回环；附源码 offer。不从网络下载。
    /// </summary>
    internal static class EnginePackage
    {
        public const string Version = "2.8.88-newlanvnc3";

        static readonly string[] Files64 =
        {
            "tvnserver.exe", "screenhooks32.dll", "screenhooks64.dll",
            "hookldr.exe", "sas.dll", "LICENSE.txt"
        };

        static readonly string[] Files32 =
        {
            "tvnserver.exe", "screenhooks32.dll", "sas.dll", "LICENSE.txt"
        };

        static bool Is64 { get { return Environment.Is64BitOperatingSystem; } }
        static string ArchDir { get { return Is64 ? "engine64" : "engine32"; } }

        public static string EngineDir
        {
            get
            {
                // 合二为一后与被控端普通模式共用同一个用户目录（服务模式的引擎在 ProgramData，不冲突）。
                return Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                    "NewLanVNC", "engine");
            }
        }

        public static string EnginePath { get { return Path.Combine(EngineDir, "tvnserver.exe"); } }

        public static string Ensure()
        {
            string dest = EngineDir;
            string marker = Path.Combine(dest, "engine.version");
            string want = Version + "-" + (Is64 ? "x64" : "x86");
            bool stale = !File.Exists(EnginePath) || !File.Exists(marker) ||
                File.ReadAllText(marker).Trim() != want;
            if (!stale) stale = !Verify(dest);
            if (!stale) return EnginePath;

            Directory.CreateDirectory(dest);
            // 资源只内嵌一份（NewLanVnc.* 前缀），控制端和被控端共用，不再各嵌一份。
            foreach (string name in (Is64 ? Files64 : Files32))
                Extract("NewLanVnc." + ArchDir + "." + name, Path.Combine(dest, name));
            Extract("NewLanVnc.engine.LICENSE-GPL-2.0.txt",
                Path.Combine(dest, "LICENSE-GPL-2.0.txt"));
            Extract("NewLanVnc.engine.SOURCE-OFFER.txt",
                Path.Combine(dest, "SOURCE-OFFER.txt"));
            File.WriteAllText(marker, want);
            if (!Verify(dest)) throw new IOException("引擎文件校验失败");
            Log.Write("engine extracted to " + dest + " (" + want + ")");
            return EnginePath;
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
                        Log.Write("engine verify failed: " + name);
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
                    case "tvnserver.exe": return "93022B6CADFF7908197775ABDF9631C9C8B3B5EFBA27772A9F1B0D2C202F1B0D";
                    case "screenhooks64.dll": return "70CE60044718C25CBF64FA3CE273213B3358D6670876533F1DD56992B95EF859";
                    case "screenhooks32.dll": return "4B03C66E415681EC182846FA10C7362786462DB193C375170A62E8C3AE52B9D7";
                    case "hookldr.exe": return "F5C3EBB552944C275475E0BA204E65F7AD64C6C1DF61090329BCFB9C5F456A7F";
                    case "sas.dll": return "212CDB17AC4E8FE6DB2D7ECEF95905F92F79F9785D4977ADF6E2173A957D3B20";
                }
            }
            else
            {
                switch (name)
                {
                    case "tvnserver.exe": return "07E2DDCE91F8E35381BDE6450A336C399FA6CCF4F38A8556C5FA3C436864B90B";
                    case "screenhooks32.dll": return "4B03C66E415681EC182846FA10C7362786462DB193C375170A62E8C3AE52B9D7";
                    case "sas.dll": return "C2904B2822B3C1B003A72F84D42FFBFDEFD253F322C99B77CF8A950F37C716E6";
                }
            }
            return null;
        }

        static void Extract(string resource, string target)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (Stream src = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
                    {
                        if (src == null) throw new IOException("缺少引擎资源: " + resource);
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
            throw new IOException("无法释放引擎文件: " + target);
        }
    }
}
