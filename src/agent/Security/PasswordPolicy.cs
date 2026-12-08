using System;
using System.Security.Cryptography;

namespace NewLanVnc
{
    /// <summary>
    /// 连接密码策略：不再使用固定默认密码；首次启动/老版本弱密码自动升级为 8 位随机密码。
    /// 只在内存/注册表中持有密码，不写日志、不写源码常量。
    /// </summary>
    internal static class PasswordPolicy
    {
        // 去掉 0/O/1/l/I 等易混淆字符，8 位随机；VNC 密码上限就是 8 位。
        const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        public const int Length = 8;

        /// <summary>启动时自动升级密码的结果，供主界面提示（不包含密码本身）。</summary>
        public static string StartupNotice;
        /// <summary>启动时自动升级失败的原因；主界面用错误横幅提示。</summary>
        public static string StartupWarning;

        public static string NewPassword()
        {
            byte[] b = new byte[Length];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
                rng.GetBytes(b);
            char[] c = new char[Length];
            for (int i = 0; i < c.Length; i++) c[i] = Alphabet[b[i] % Alphabet.Length];
            return new string(c);
        }

        /// <summary>空、短于 8 位、纯数字、全同字符都认为弱，启动时自动升级。</summary>
        public static bool IsWeak(string pw)
        {
            if (string.IsNullOrEmpty(pw)) return true;
            if (pw.Length < Length) return true;
            bool allDigit = true;
            bool allSame = true;
            for (int i = 0; i < pw.Length; i++)
            {
                if (!char.IsDigit(pw[i])) allDigit = false;
                if (pw[i] != pw[0]) allSame = false;
            }
            return allDigit || allSame;
        }

        /// <summary>普通模式（HKCU）：弱密码就地升级并返回可用的密码。</summary>
        public static string EnsureNormal(int port)
        {
            string pw = RegStore.ReadPassword();
            if (!IsWeak(pw)) return pw;
            string np = NewPassword();
            RegStore.WriteSettings(port, port + 10, np);
            Log.Info("weak password upgraded (normal)");
            return np;
        }

        /// <summary>服务模式（HKLM）：弱密码就地升级；调用方负责在服务运行中重启引擎/隧道。</summary>
        public static string EnsureService(int port)
        {
            string pw = RegStore.ReadServicePassword();
            if (!IsWeak(pw)) return pw;
            string np = NewPassword();
            RegStore.WriteServiceSettings(port, port + 10, np);
            Log.Info("weak password upgraded (service)");
            return np;
        }

        /// <summary>
        /// 程序启动时调用：老机器的 12345678/其它弱密码自动换掉。
        /// 服务模式且服务正在运行时会走 SetPassword 重启一次（会断开当前会话），确保引擎也换密码。
        /// </summary>
        public static void EnsureAtStartup(bool serviceMode)
        {
            StartupNotice = null;
            StartupWarning = null;
            try
            {
                if (!serviceMode)
                {
                    if (IsWeak(RegStore.ReadPassword()))
                    {
                        EnsureNormal(RegStore.ReadPort());
                        StartupNotice = "检测到弱密码，已自动更换为新的 8 位随机密码，请重新复制给对方。";
                    }
                    return;
                }

                int port = RegStore.ReadServicePort();
                if (!IsWeak(RegStore.ReadServicePassword())) return;
                string np = NewPassword();
                if (ServiceInstaller.IsRunning)
                {
                    string error = ServiceInstaller.SetPassword(np);
                    if (error != null)
                    {
                        StartupWarning = error;
                        Log.Info("startup password upgrade failed: " + error);
                        return;
                    }
                }
                else
                {
                    RegStore.WriteServiceSettings(port, port + 10, np);
                    Log.Info("weak password upgraded (service startup)");
                }
                StartupNotice = "检测到弱密码，已自动更换为新的 8 位随机密码，请重新复制给对方。";
            }
            catch (Exception e)
            {
                StartupWarning = e.Message;
                Log.Info("startup password upgrade error: " + e.Message);
            }
        }
    }
}
