using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace NewLanVncViewer
{
    /// <summary>隐藏 CLI，用于测试机验证内置驱动包/安装/布局；正式 UI 后续复用同一 API。</summary>
    internal static class VddCli
    {
        public static int Status()
        {
            List<string> lines = new List<string>();
            lines.Add("admin=" + VddInstaller.IsAdmin);
            lines.Add("device=" + VddController.IsDevicePresent());
            lines.Add("pipe=" + VddController.Ping());
            foreach (string s in VddController.GetScreens()) lines.Add("screen=" + s);
            Write("vddstatus.txt", lines);
            return 0;
        }

        public static int Install()
        {
            List<string> lines = new List<string>();
            int code;
            try
            {
                bool reboot;
                string error;
                bool ok = VddInstaller.Install(out reboot, out error);
                lines.Add("install=" + ok);
                lines.Add("reboot=" + reboot);
                lines.Add("error=" + (error ?? ""));
                if (ok)
                {
                    WaitDisplay(15);
                    lines.Add("device=" + VddController.IsDevicePresent());
                    lines.Add("pipe=" + VddController.Ping());
                    foreach (string s in VddController.GetScreens()) lines.Add("screen=" + s);
                    code = 0;
                }
                else code = VddInstaller.IsAdmin ? 3 : 2;
            }
            catch (Exception e)
            {
                lines.Add("exception=" + e.Message);
                code = 4;
            }
            Write("vddinstall.txt", lines);
            return code;
        }

        public static int Reload()
        {
            List<string> lines = new List<string>();
            try
            {
                string error;
                bool ok = VddInstaller.Reload(out error);
                lines.Add("reload=" + ok);
                lines.Add("error=" + (error ?? ""));
                if (ok)
                {
                    lines.Add("device=" + VddController.IsDevicePresent());
                    lines.Add("pipe=" + VddController.Ping());
                    foreach (string s in VddController.GetScreens()) lines.Add("screen=" + s);
                }
                Write("vddreload.txt", lines);
                return ok ? 0 : (VddInstaller.IsAdmin ? 3 : 2);
            }
            catch (Exception e)
            {
                lines.Add("exception=" + e.Message);
                Write("vddreload.txt", lines);
                return 4;
            }
        }

        public static int Remove()
        {
            List<string> lines = new List<string>();
            try
            {
                bool reboot;
                string error;
                bool ok = VddInstaller.Remove(out reboot, out error);
                lines.Add("remove=" + ok);
                lines.Add("reboot=" + reboot);
                lines.Add("error=" + (error ?? ""));
                lines.Add("device=" + VddController.IsDevicePresent());
                Write("vddremove.txt", lines);
                return ok ? 0 : (VddInstaller.IsAdmin ? 3 : 2);
            }
            catch (Exception e)
            {
                lines.Add("exception=" + e.Message);
                Write("vddremove.txt", lines);
                return 4;
            }
        }

        public static int Place(int width, int height)
        {
            bool ok = VddController.PlaceRightOfPrimary(width, height);
            Write("vddplace.txt", new List<string> {
                "place=" + ok, "width=" + width, "height=" + height,
                "device=" + VddController.IsDevicePresent(),
                "pipe=" + VddController.Ping()
            });
            return ok ? 0 : 3;
        }

        public static int Disable()
        {
            bool ok = VddController.DisableDisplay();
            Write("vdddisable.txt", new List<string> {
                "disable=" + ok, "device=" + VddController.IsDevicePresent()
            });
            return ok ? 0 : 3;
        }

        /// <summary>
        /// 极轻量看门狗：盯住控制端 PID，进程消失后关闭/移除虚拟屏。
        /// 由扩展屏启用时单独启动；不能放进会随控制端一起被杀的 Job Object。
        /// </summary>
        public static int Watchdog(int pid)
        {
            List<string> lines = new List<string>();
            try
            {
                using (System.Diagnostics.Process p = System.Diagnostics.Process.GetProcessById(pid))
                {
                    lines.Add("watch=" + pid);
                    p.WaitForExit();
                }
                lines.Add("target_exited");
                // 控制端被强杀时引擎可能刚被 Job Object 结束，等钩子卸载后再拔屏。
                Thread.Sleep(300);
                // P2-35: 拆屏前必须先申请排他 VddLease，拿不到说明已有新会话合法接管虚拟屏，立即退出绝不误拆！
                string busy;
                using (VddLease lease = VddLease.TryAcquire("VDD看门狗清理", out busy))
                {
                    if (lease == null)
                    {
                        lines.Add("skip_busy=" + (busy ?? ""));
                        Write("vddwatchdog.txt", lines);
                        return 0;
                    }
                    bool ok = false;
                    for (int i = 0; i < 3 && !ok; i++)
                    {
                        ok = VddController.DisableDisplay();
                        lines.Add("disable_try" + i + "=" + ok);
                        if (!ok) Thread.Sleep(500);
                    }
                    if (!ok && VddInstaller.IsAdmin)
                    {
                        bool reboot;
                        string error;
                        bool removed = VddInstaller.Remove(out reboot, out error);
                        lines.Add("remove=" + removed + " error=" + (error ?? ""));
                    }
                }
                Write("vddwatchdog.txt", lines);
                return 0;
            }
            catch (Exception e)
            {
                lines.Add("exception=" + e.Message);
                Write("vddwatchdog.txt", lines);
                return 1;
            }
        }

        static void WaitDisplay(int seconds)
        {
            DateTime end = DateTime.Now.AddSeconds(seconds);
            while (DateTime.Now < end)
            {
                if (VddController.FindVddDisplay() != null) return;
                Thread.Sleep(500);
            }
        }

        static void Write(string name, List<string> lines)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "NewLanVNC");
                Directory.CreateDirectory(dir);
                File.WriteAllLines(Path.Combine(dir, name), lines.ToArray(), new UTF8Encoding(false));
            }
            catch (Exception) { }
            Log.Write(name + ": " + string.Join("; ", lines.ToArray()));
        }
    }
}
