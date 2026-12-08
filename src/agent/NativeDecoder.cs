using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace NewLanVnc
{
    /// <summary>
    /// 5B 解码 DLL 以资源内嵌，运行时释放到 LocalAppData\native 并加入 DLL 搜索目录，
    /// 保持受控端仍是单 exe 分发。
    /// </summary>
    internal static class NativeDecoder
    {
        const string DllName = "NlvH264Decoder_566.dll";
        const string Resource = "NewLanVnc.native.NlvH264Decoder.dll";
        const string Version = "5.6.6";
        const string Hash = "5119E63AE85640490935DFA8AE5437155584A46318A45BBC38CCEE9DDF80E25D";

        static readonly object lk = new object();
        static bool ready;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetDllDirectory(string path);

        public static bool Ensure()
        {
            lock (lk)
            {
                if (ready) return true;
                try
                {
                    string dir = Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData), "NewLanVNC", "native");
                    Directory.CreateDirectory(dir);
                    string path = Path.Combine(dir, DllName);
                    string marker = Path.Combine(dir, "native.version");
                    bool stale = !File.Exists(path) || !File.Exists(marker) ||
                        File.ReadAllText(marker).Trim() != Version;
                    if (!stale)
                    {
                        try { stale = !string.Equals(Sha256Hex(path), Hash,
                            StringComparison.OrdinalIgnoreCase); }
                        catch (Exception) { stale = true; }
                    }

                    if (stale)
                    {
                        using (Stream src = Assembly.GetExecutingAssembly()
                            .GetManifestResourceStream(Resource))
                        {
                            if (src == null)
                            {
                                Log.Info("native decoder resource missing");
                                return false;
                            }
                            using (FileStream dst = File.Create(path)) src.CopyTo(dst);
                        }
                        if (!string.Equals(Sha256Hex(path), Hash,
                            StringComparison.OrdinalIgnoreCase))
                        {
                            Log.Info("native decoder hash mismatch");
                            return false;
                        }
                        File.WriteAllText(marker, Version);
                        Log.Info("native decoder extracted to " + path);
                    }

                    SetDllDirectory(dir);
                    ready = true;
                    return true;
                }
                catch (Exception e)
                {
                    Log.Info("native decoder extract: " + e.Message);
                    return false;
                }
            }
        }

        static string Sha256Hex(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
        }
    }
}
