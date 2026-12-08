using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace NewLanVncViewer
{
    /// <summary>
    /// DXGI 采集 DLL 以资源内嵌，运行时释放到 LocalAppData\native 并加入 DLL 搜索目录。
    /// 用带版本号的文件名，避免 dist 里遗留的旧 NlvDxgiCapture.dll 抢先加载。
    /// </summary>
    internal static class NativeCapture
    {
        const string DllName = "NlvDxgiCapture_572.dll";
        const string Resource = "NewLanVncViewer.native.NlvDxgiCapture";
        const string Version = "5.7.2";
        const string Hash = "b0de6215b9d4d505db417d3e0521061e7979e29c14e58d84f38aef3ed88e7236";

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
                        Environment.SpecialFolder.LocalApplicationData),
                        "NewLanVNC", "native");
                    Directory.CreateDirectory(dir);
                    string path = Path.Combine(dir, DllName);
                    string marker = Path.Combine(dir, "capture.version");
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
                                Log.Write("native capture resource missing");
                                return false;
                            }
                            using (FileStream dst = File.Create(path)) src.CopyTo(dst);
                        }
                        if (!string.Equals(Sha256Hex(path), Hash,
                            StringComparison.OrdinalIgnoreCase))
                        {
                            Log.Write("native capture hash mismatch");
                            return false;
                        }
                        File.WriteAllText(marker, Version);
                        Log.Write("native capture extracted to " + path);
                    }

                    SetDllDirectory(dir);
                    ready = true;
                    return true;
                }
                catch (Exception e)
                {
                    Log.Write("native capture extract: " + e.Message);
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
