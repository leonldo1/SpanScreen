using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace NewLanVnc
{
    /// <summary>
    /// 崩溃取证：
    /// 1) 外壳自己挂 MiniDumpWriteDump，异常时写 dumps\app-crash-*.dmp；
    /// 2) 引擎（tvnserver）自带 CrashHook，默认写 %APPDATA%\TightVNC\crash.dmp
    ///    （服务模式在 systemprofile 下，运维根本找不到），服务下次启动时把它收进 dumps 目录——
    ///    配合 SCM 失败恢复动作，崩溃被自动拉起后正好完成搬运。
    /// 注意：dump 含屏幕内容与进程内存（可能有密码），属敏感文件，只在本机保留，不要随日志外发。
    /// </summary>
    internal static class CrashDump
    {
        [DllImport("dbghelp.dll", SetLastError = true)]
        static extern bool MiniDumpWriteDump(IntPtr hProcess, uint processId, IntPtr hFile,
            int dumpType, IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);

        const int MiniDumpNormal = 0;
        static int written;
        static string dumpDir;

        /// <summary>启动时指定 dump 目录：服务模式用 ProgramData\NewLanVNC\dumps（SYSTEM/Admins），普通模式用用户目录。</summary>
        public static void Init(string dataDir)
        {
            try
            {
                dumpDir = Path.Combine(dataDir, "dumps");
                Directory.CreateDirectory(dumpDir);
                if (string.Equals(Path.GetFullPath(dataDir).TrimEnd('\\'),
                    Path.GetFullPath(ServicePaths.DataDir).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase))
                    Protect(dumpDir);
            }
            catch (Exception e) { Log.Info("dump dir init: " + e.Message); }
        }

        static string DumpDir
        {
            get
            {
                return string.IsNullOrEmpty(dumpDir)
                    ? Path.Combine(ServicePaths.DataDir, "dumps")
                    : dumpDir;
            }
        }

        /// <summary>写当前进程的崩溃转储；失败只记日志，不影响主流程。同一进程只写一次。</summary>
        public static void WriteCurrent(string tag)
        {
            if (Interlocked.Exchange(ref written, 1) != 0) return;
            try
            {
                string dir = DumpDir;
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, string.Format("{0}-crash-{1:yyyyMMdd_HHmmss}.dmp",
                    string.IsNullOrEmpty(tag) ? "app" : tag, DateTime.Now));
                using (Process self = Process.GetCurrentProcess())
                using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    bool ok = MiniDumpWriteDump(self.Handle, (uint)self.Id,
                        fs.SafeFileHandle.DangerousGetHandle(), MiniDumpNormal,
                        IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    if (!ok) { Log.Info("crash dump failed: " + Marshal.GetLastWin32Error()); return; }
                }
                Log.Info("crash dump written: " + path);
                EventLogger.Error("程序异常，已写入崩溃转储：" + path);
            }
            catch (Exception e) { Log.Info("crash dump error: " + e.Message); }
        }

        /// <summary>
        /// 把引擎的 crash.dmp 收到 dumps 目录（服务模式与普通模式各一个候选路径）。
        /// 搬运成功会删掉原文件，避免下次重复搬运。
        /// </summary>
        public static void AdoptEngineDump()
        {
            try
            {
                string[] candidates = new string[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "TightVNC", "crash.dmp"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                        "System32", "config", "systemprofile", "AppData", "Roaming", "TightVNC", "crash.dmp")
                };
                foreach (string src in candidates)
                {
                    if (!File.Exists(src)) continue;
                    try
                    {
                        Directory.CreateDirectory(DumpDir);
                        string dst = Path.Combine(DumpDir,
                            string.Format("engine-crash-{0:yyyyMMdd_HHmmss}.dmp", File.GetLastWriteTime(src)));
                        File.Copy(src, dst, true);
                        Log.Info("engine crash dump adopted: " + src + " -> " + dst);
                        EventLogger.Warn("检测到引擎崩溃转储，已归档到 " + dst);
                        try { File.Delete(src); } catch (Exception) { }
                    }
                    catch (Exception e) { Log.Info("adopt engine dump failed: " + e.Message); }
                }
            }
            catch (Exception e) { Log.Info("adopt engine dump error: " + e.Message); }
        }

        /// <summary>服务模式 dump 目录只允许 SYSTEM/Administrators 读写。</summary>
        static void Protect(string dir)
        {
            try
            {
                DirectoryInfo info = new DirectoryInfo(dir);
                DirectorySecurity sec = info.GetAccessControl();
                sec.SetAccessRuleProtection(true, false);
                SecurityIdentifier system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                SecurityIdentifier admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                sec.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                sec.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                info.SetAccessControl(sec);
            }
            catch (Exception e) { Log.Info("protect dump dir: " + e.Message); }
        }
    }
}
