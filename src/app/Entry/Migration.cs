using System;
using System.IO;

namespace NewLanVnc.Entry
{
    /// <summary>
    /// 旧数据无感迁移：把旧版控制端（%APPDATA%\NewLanVncViewer）里的常用主机、已信任证书指纹、
    /// 画质/界面偏好、缩略图搬到合并后的 %APPDATA%\NewLanVNC。
    ///
    /// - 只复制、不删除：旧目录原样保留，方便回退；确认没问题后可以手工删。
    /// - 同名文件不覆盖：合并后新写入的数据优先。
    /// - 跑一次后写标记，不重复搬。
    /// 被控端那边不需要搬：它的配置在 HKCU\Software\NewLanVNC\Engine（路径没变），
    /// 引擎/原生 DLL 会按哈希自动重新释放。
    /// </summary>
    internal static class Migration
    {
        static string LocalDir
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
            }
        }

        internal static void RunOnce()
        {
            try
            {
                Directory.CreateDirectory(LocalDir);

                string marker = Path.Combine(LocalDir, "migrated.txt");
                if (File.Exists(marker)) return;

                // 5.8.0 起默认端口是 16000；V4 时代留下过 15900，这里一次性纠正。
                // 必须放在 marker 之后：否则用户升级后主动把端口设回 15900，
                // 每次启动都会被再改回 16000（W6）。迁移完成时端口已经纠正过。
                try
                {
                    if (NewLanVnc.RegStore.ReadPort() == 15900)
                    {
                        NewLanVnc.RegStore.WritePort(16000);
                        NewLanVnc.Log.Info("migrated legacy port 15900 -> 16000");
                    }
                }
                catch (Exception) { }

                string roamingNew = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.ApplicationData), "NewLanVNC");
                string roamingOld = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.ApplicationData), "NewLanVncViewer");

                int copied = 0;
                int failed = 0;
                if (Directory.Exists(roamingOld))
                {
                    Directory.CreateDirectory(roamingNew);
                    copied = CopyTree(roamingOld, roamingNew, ref failed);
                }

                if (failed > 0)
                {
                    // 有文件暂时被占用/复制失败：不写完成标记，下次启动继续补迁（D5）。
                    NewLanVnc.Log.Info("migration incomplete, retry next start: copied=" +
                        copied + " failed=" + failed);
                    return;
                }

                File.WriteAllText(marker, DateTime.UtcNow.ToString("o") + " copied=" + copied);
                NewLanVnc.Log.Info("migration done, copied=" + copied);
            }
            catch (Exception e)
            {
                try { NewLanVnc.Log.Info("migration failed: " + e.Message); } catch (Exception) { }
            }
        }

        static int CopyTree(string from, string to, ref int failed)
        {
            int n = 0;
            try
            {
                foreach (string file in Directory.GetFiles(from))
                {
                    string dest = Path.Combine(to, Path.GetFileName(file));
                    if (File.Exists(dest)) continue;
                    try { File.Copy(file, dest, false); n++; }
                    catch (Exception e)
                    {
                        failed++;
                        NewLanVnc.Log.Info("migration copy failed: " + file + " " + e.Message);
                    }
                }
                foreach (string dir in Directory.GetDirectories(from))
                {
                    string dest = Path.Combine(to, Path.GetFileName(dir));
                    try { Directory.CreateDirectory(dest); }
                    catch (Exception e)
                    {
                        failed++;
                        NewLanVnc.Log.Info("migration mkdir failed: " + dest + " " + e.Message);
                        continue;
                    }
                    n += CopyTree(dir, dest, ref failed);
                }
            }
            catch (Exception e)
            {
                failed++;
                NewLanVnc.Log.Info("migration scan failed: " + from + " " + e.Message);
            }
            return n;
        }
    }
}
