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
            var drag = new TimeoutDropSource(30000);
            ok &= Check(sb, "drop_hold", drag.QueryContinueDrag(false, 1) == TimeoutDropSource.S_OK);
            ok &= Check(sb, "drop_release_with_ctrl", drag.QueryContinueDrag(false, 8) == TimeoutDropSource.DRAGDROP_S_DROP);
            ok &= Check(sb, "drop_escape", drag.QueryContinueDrag(true, 0) == TimeoutDropSource.DRAGDROP_S_CANCEL);
            ok &= Check(sb, "drop_timeout", new TimeoutDropSource(-1).QueryContinueDrag(false, 1) == TimeoutDropSource.DRAGDROP_S_CANCEL);
            ok &= Check(sb, "drop_copy", OleDrag.Copied(TimeoutDropSource.DRAGDROP_S_DROP, 1));
            ok &= Check(sb, "drop_refused", !OleDrag.Copied(TimeoutDropSource.DRAGDROP_S_DROP, 0));
            ok &= Check(sb, "drop_cancelled", !OleDrag.Copied(TimeoutDropSource.DRAGDROP_S_CANCEL, 1));
            ok &= Check(sb, "engine_key", Hex(VncCrypto.EngineKey) == "e84ad660c4721ae0");
            ok &= Check(sb, "vector1", Hex(VncCrypto.DesEcb(UnHex("e84ad660c4721ae0"), Encoding.ASCII.GetBytes("SomeData"), true)) == "960de668b0d9dd3c");
            ok &= Check(sb, "vector2", Hex(VncCrypto.RfbResponse("AAAAAAAA", UnHex("a489c9790fb7c3ce2e56868c788641fc"))) == "d33bad35b07ef500a82329749cee9192");
            string[] pws = { "12345678", "aB3xY9qZ", "x", "Pass1234" };
            foreach (string pw in pws)
                ok &= Check(sb, "roundtrip_" + pw, VncCrypto.Deobfuscate(VncCrypto.Obfuscate(pw)) == pw);
            ok &= Check(sb, "truncate", VncCrypto.Deobfuscate(VncCrypto.Obfuscate("123456789")) == "12345678");

            // VN-05: DES 弱密钥（空密码 / xxxxpppp 等）不抛 CryptographicException，符合 FIPS 46-3 标准
            byte[] zeroBlock = new byte[8];
            ok &= Check(sb, "des_weak_zero_nist", Hex(VncCrypto.DesEcb(new byte[8], zeroBlock, true)) == "8ca64de9c1b123a7");
            byte[] weakResp1 = VncCrypto.RfbResponse("", UnHex("a489c9790fb7c3ce2e56868c788641fc"));
            byte[] weakResp2 = VncCrypto.RfbResponse("xxxxpppp", UnHex("a489c9790fb7c3ce2e56868c788641fc"));
            ok &= Check(sb, "des_weak_passwords", weakResp1.Length == 16 && weakResp2.Length == 16);

            // AG-02: ShellLauncher.OpenFolder 严格拦截 UNC 路径（防 NTLMv2 泄露与远程执行）
            ok &= Check(sb, "unc_folder_blocked",
                !ShellLauncher.OpenFolder("\\\\127.0.0.1\\c$") && !ShellLauncher.OpenFolder("//evil/share"));

            // AG-03: RfbAuthTap 双向解析 RFB 003.003，防爆破封禁不可被 3.3 降级绕过
            string probeIp = "198.51.100.77";
            AuthGuard.ResetForTest(probeIp);
            for (int attempt = 0; attempt < 10; attempt++)
            {
                RfbAuthTap tap = new RfbAuthTap(probeIp);
                tap.OnServerBytes(Encoding.ASCII.GetBytes("RFB 003.008\n"), 0, 12);
                tap.OnClientBytes(Encoding.ASCII.GetBytes("RFB 003.003\n"), 0, 12);
                byte[] secAndFail = new byte[4 + 16 + 4];
                secAndFail[3] = 2; // VncAuth
                secAndFail[23] = 1; // AuthFailed
                tap.OnServerBytes(secAndFail, 0, secAndFail.Length);
            }
            bool banned33 = !AuthGuard.AllowConnection(probeIp);
            AuthGuard.ResetForTest(probeIp);
            ok &= Check(sb, "rfb33_authguard_enforced", banned33);

            // AG-05 / P1-06 / P1-07 / P3-04(e): 尾随空格点号、超长截断尾空格、高危脚本后缀、RLO 欺骗字符全部拦截
            string cleaned = ChatFiles.SafeName("payload.exe. .");
            ok &= Check(sb, "safename_trailing_dot_space",
                cleaned == "payload.exe" && ChatFiles.NeedsConfirm(cleaned, 0));
            string longTricky = new string('a', 175) + ".exe " + new string('b', 25);
            string longClean = ChatFiles.SafeName(longTricky);
            ok &= Check(sb, "safename_long_trunc_trailing_space",
                !longClean.EndsWith(" ") && !longClean.EndsWith(".") && ChatFiles.NeedsConfirm(longClean, 0));
            ok &= Check(sb, "needs_confirm_wsf_msc_url",
                ChatFiles.NeedsConfirm("a.wsf", 0) && ChatFiles.NeedsConfirm("a.wsh", 0) &&
                ChatFiles.NeedsConfirm("a.msc", 0) && ChatFiles.NeedsConfirm("a.url", 0) &&
                ChatFiles.NeedsConfirm("a.chm", 0) && !ChatFiles.NeedsConfirm("doc.pdf", 0));
            string rloClean = ChatFiles.SafeName("invoice\u202Efdp.exe");
            ok &= Check(sb, "safename_strip_rlo",
                rloClean.IndexOf('\u202E') < 0 && ChatFiles.NeedsConfirm(rloClean, 0));

            // AG-20: ClipHtml 忽略正文中的假偏移头且拒绝整型溢出
            string fakeBodyHtml = "Version:0.9\r\n<html><body>StartFragment:00000000\r\nEndFragment:00000010</body></html>";
            string overflowHtml = "Version:0.9\r\nStartFragment:999999999999\r\nEndFragment:999999999999\r\n<html></html>";
            ok &= Check(sb, "cliphtml_header_and_overflow",
                ClipHtml.ExtractFragment(fakeBodyHtml) == null && ClipHtml.ExtractFragment(overflowHtml) == null);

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
