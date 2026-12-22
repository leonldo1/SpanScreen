using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;

namespace NewLanVnc
{
    /// <summary>
    /// Ctrl+Alt+Del 通道：15900 TLS 上 SNI nlv2-sas.local。
    /// 被控端以 SYSTEM 服务运行时调用 SendSAS 才能真正发到安全桌面。
    /// </summary>
    internal static class SasChannel
    {
        [DllImport("sas.dll", SetLastError = true)]
        static extern void SendSAS(bool asUser);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibrary(string path);

        static readonly object loadLock = new object();
        static bool sasLoaded;

        /// <summary>
        /// sas.dll 只在引擎目录里，而进程内的 SetDllDirectory 指向 native 目录（解码/采集 DLL）。
        /// 裸名 DllImport 会抛 DllNotFoundException，异常被吞掉后"远程 Ctrl+Alt+Del"就静默失效。
        /// 这里先按全路径 LoadLibrary：模块已加载后，DllImport 按名字就能找到它。
        /// </summary>
        static void EnsureSasLoaded()
        {
            lock (loadLock)
            {
                if (sasLoaded) return;
                try
                {
                    string[] candidates =
                    {
                        Path.Combine(ServicePaths.EngineDir, "sas.dll"),
                        Path.Combine(Environment.GetFolderPath(
                            Environment.SpecialFolder.LocalApplicationData), "NewLanVNC", "engine", "sas.dll")
                    };
                    foreach (string p in candidates)
                    {
                        if (!File.Exists(p)) continue;
                        if (LoadLibrary(p) != IntPtr.Zero)
                        {
                            // AG-20: 仅在真正加载成功后置位，避免首次未解压即永久置死不再重试。
                            sasLoaded = true;
                            return;
                        }
                        Log.Info("sas.dll load failed: " + p);
                    }
                    Log.Info("sas.dll not found in engine dir");
                }
                catch (Exception e) { Log.Info("sas.dll preload: " + e.Message); }
            }
        }

        /// <summary>返回认证是否通过；SAS 命令本身的结果仍通过状态字节回给控制端。</summary>
        public static bool Handle(Stream s, Func<string> passwordProvider)
        {
            bool viewOnlyRejected;
            return Handle(s, passwordProvider, out viewOnlyRejected);
        }

        public static bool Handle(Stream s, Func<string> passwordProvider, out bool viewOnlyRejected)
        {
            viewOnlyRejected = false;
            try
            {
                byte[] challenge = new byte[16];
                using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(challenge);
                s.Write(challenge, 0, challenge.Length);
                s.Flush();
                byte[] response = new byte[16];
                if (ChatFrames.ReadExact(s, response, 0, 16) < 16) return false;
                string pw = passwordProvider != null ? passwordProvider() : null;
                if (string.IsNullOrEmpty(pw)) { s.WriteByte(1); s.Flush(); return false; }
                byte[] expected = VncCrypto.RfbResponse(pw, challenge);
                int diff = 0;
                for (int i = 0; i < 16; i++) diff |= expected[i] ^ response[i];
                if (diff != 0)
                {
                    string vo = RegStore.ReadEffectiveViewOnlyPassword();
                    if (!string.IsNullOrEmpty(vo))
                    {
                        byte[] voExp = VncCrypto.RfbResponse(vo, challenge);
                        int voDiff = 0;
                        for (int i = 0; i < 16; i++) voDiff |= voExp[i] ^ response[i];
                        if (voDiff == 0) viewOnlyRejected = true;
                    }
                    s.WriteByte(1);
                    s.Flush();
                    return false;
                }
                s.WriteByte(0);
                s.Flush();
            }
            catch (Exception) { return false; }

            try
            {
                int cmd = s.ReadByte();
                if (cmd != 1)
                {
                    s.WriteByte(1);
                    s.Flush();
                    return true;
                }
                if (!IsSystem())
                {
                    s.WriteByte(2);
                    s.Flush();
                    return true;
                }
                // 「允许远程 Ctrl+Alt+Del」开关已移除：恒允许，不再读注册表。
                try
                {
                    EnsureSasLoaded();
                    SendSAS(false);
                    s.WriteByte(0);
                }
                catch (Exception e)
                {
                    Log.Info("SendSAS failed: " + e.Message);
                    s.WriteByte(1);
                }
                s.Flush();
            }
            catch (Exception) { }
            return true;
        }

        static bool IsSystem()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                    return id.User != null && id.User.IsWellKnown(WellKnownSidType.LocalSystemSid);
            }
            catch (Exception) { return false; }
        }
    }
}
