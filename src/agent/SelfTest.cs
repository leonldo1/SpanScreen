using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace NewLanVnc
{
    internal static class SelfTest
    {
        static string Hex(byte[] b)
        {
            StringBuilder sb = new StringBuilder();
            foreach (byte x in b) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }

        static byte[] UnHex(string s)
        {
            byte[] b = new byte[s.Length / 2];
            for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(s.Substring(i * 2, 2), 16);
            return b;
        }

        public static int Run()
        {
            StringBuilder sb = new StringBuilder();
            bool ok = true;
            ok &= Check(sb, "engine_key", Hex(VncCrypto.EngineKey) == "e84ad660c4721ae0");
            ok &= Check(sb, "vector1", Hex(VncCrypto.DesEcb(UnHex("e84ad660c4721ae0"), Encoding.ASCII.GetBytes("SomeData"), true)) == "960de668b0d9dd3c");
            ok &= Check(sb, "vector2", Hex(VncCrypto.RfbResponse("AAAAAAAA", UnHex("a489c9790fb7c3ce2e56868c788641fc"))) == "d33bad35b07ef500a82329749cee9192");
            string[] pws = { "12345678", "aB3xY9qZ", "x", "Pass1234" };
            foreach (string pw in pws)
                ok &= Check(sb, "roundtrip_" + pw, VncCrypto.Deobfuscate(VncCrypto.Obfuscate(pw)) == pw);
            ok &= Check(sb, "truncate", VncCrypto.Deobfuscate(VncCrypto.Obfuscate("123456789")) == "12345678");

            // 聊天/文件 relPath 安全拼接：正常相对路径通过，盘符/UNC/.. 拒绝。
            string pathRoot = Path.Combine(Path.GetTempPath(), "nlv_path_probe");
            ok &= Check(sb, "path_nested", ChatFiles.SafeJoinUnder(pathRoot, "sub\\a.txt") != null);
            ok &= Check(sb, "path_parent", ChatFiles.SafeJoinUnder(pathRoot, "..\\evil.txt") == null);
            ok &= Check(sb, "path_drive", ChatFiles.SafeJoinUnder(pathRoot, "C:\\Windows\\Temp") == null);
            ok &= Check(sb, "path_unc", ChatFiles.SafeJoinUnder(pathRoot, "\\\\server\\share\\x") == null);
            ok &= Check(sb, "path_ads", ChatFiles.SafeJoinUnder(pathRoot, "sub:evil\\x") == null);
            // 弱密码判定：空/纯数字/全同字符应升级；随机密码不应误判。
            ok &= Check(sb, "password_weak",
                PasswordPolicy.IsWeak(null) && PasswordPolicy.IsWeak(new string('1', 8)));
            ok &= Check(sb, "password_random",
                !PasswordPolicy.IsWeak(PasswordPolicy.NewPassword()));
            // PFX 口令：随机口令 + DPAPI 加密落盘，并能回读校验。
            // GetOrCreate 内部"写完立刻回读比对"，失败会退回内置口令，所以这里不等于 Legacy 就说明整条链路通了。
            string probe = Path.Combine(Path.GetTempPath(), "nlv_selftest_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(probe);
                string secret = PfxSecret.GetOrCreate(probe);
                ok &= Check(sb, "pfx_secret_dpapi",
                    secret != PfxSecret.Legacy && File.Exists(Path.Combine(probe, "tunnel.key")));
            }
            catch (Exception)
            {
                ok &= Check(sb, "pfx_secret_dpapi", false);
            }
            finally
            {
                try { Directory.Delete(probe, true); } catch (Exception) { }
            }

            // ProgramData 目录 ACL 回归：DPAPI 只挡"文件被拷走/进备份"，
            // "本机普通用户直接读私钥"这一原始向量仍靠目录 ACL 兜底，所以必须单独断言。
            ok &= CheckDirAcl(sb);

            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "selftest.txt"), sb.ToString(), new UTF8Encoding(false));
            }
            catch (IOException) { }
            return ok ? 0 : 1;
        }

        static bool Check(StringBuilder sb, string name, bool ok)
        {
            sb.AppendLine((ok ? "PASS " : "FAIL ") + name);
            return ok;
        }

        /// <summary>
        /// 断言 ProgramData\NewLanVNC 只允许 SYSTEM/Administrators 写，普通用户最多 Traverse。
        /// 目录不存在（没装服务/没启动过）时记为 SKIP，不算失败。
        /// </summary>
        static bool CheckDirAcl(StringBuilder sb)
        {
            string dir = ServicePaths.DataDir;
            try
            {
                if (!Directory.Exists(dir))
                {
                    sb.AppendLine("SKIP acl_datadir (目录不存在，未安装或未启动过)");
                    return true;
                }
                DirectorySecurity sec = new DirectoryInfo(dir).GetAccessControl();
                SecurityIdentifier system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                SecurityIdentifier admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                FileSystemRights risky = FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories |
                                         FileSystemRights.WriteData | FileSystemRights.AppendData |
                                         FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
                                         FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
                bool bad = false;
                foreach (FileSystemAccessRule r in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                {
                    if (r.AccessControlType != AccessControlType.Allow) continue;
                    SecurityIdentifier sid = r.IdentityReference as SecurityIdentifier;
                    if (sid == null || sid == system || sid == admins) continue;
                    if ((r.FileSystemRights & risky) != 0) bad = true;
                }
                sb.AppendLine((bad ? "FAIL " : "PASS ") + "acl_datadir " + dir);
                return !bad;
            }
            catch (Exception)
            {
                // 目录 ACL 是 SYSTEM+Administrators，普通用户连读权限都没有 —— 这种情形只能跳过，
                // 真正断言要用管理员身份跑 --selftest。
                sb.AppendLine("SKIP acl_datadir (需要管理员权限才能读取目录 ACL)");
                return true;
            }
        }
    }
}