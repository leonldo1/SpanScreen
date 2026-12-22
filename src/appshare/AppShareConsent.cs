using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using NewLanVnc.Collab;

namespace NewLanVnc.AppShare
{
    internal sealed class ShareableAppInfo
    {
        public ulong Hwnd;
        public uint Pid;
        public string ProcessName = "";
        public string Title = "";
        public override string ToString()
        {
            return string.IsNullOrEmpty(Title) ? ProcessName : (Title + " (" + ProcessName + ")");
        }
    }

    internal sealed class AppShareTargetEntry
    {
        public ulong Hwnd;
        public uint Pid;
        public string ProcessName = "";
    }

    /// <summary>
    /// 宿主（A 端）应用共享白名单与授权管理：
    /// - 仅共享 A 端明确勾选的应用窗口（按 HWND+PID 精确绑定，防同进程名未勾选私密窗泄露与句柄复用）；
    /// - 停止协助或到期时自动通过全局撤销时间戳作废本次共享授权（VS-04）。
    /// </summary>
    internal static class AppShareConsent
    {
        const string KeyPath = @"Software\NewLanVNC\AppShare";

        public static bool? DebugOverride;

        public static bool Allow
        {
            get
            {
                if (DebugOverride.HasValue) return DebugOverride.Value;
                bool? v = ReadValidAllow(RegistryHive.CurrentUser);
                if (!v.HasValue && DisplayConsent.UseMachineScope)
                    v = ReadValidAllow(RegistryHive.LocalMachine);
                return v.HasValue && v.Value;
            }
        }

        public static List<AppShareTargetEntry> ReadTargetEntries()
        {
            string raw = ReadStr(RegistryHive.CurrentUser, "Targets");
            if (string.IsNullOrEmpty(raw) && DisplayConsent.UseMachineScope)
                raw = ReadStr(RegistryHive.LocalMachine, "Targets");
            List<AppShareTargetEntry> list = new List<AppShareTargetEntry>();
            if (!string.IsNullOrEmpty(raw))
            {
                foreach (string part in raw.Split('|'))
                {
                    string[] cols = part.Split(':');
                    if (cols.Length < 3) continue;
                    ulong h; uint p;
                    if (!ulong.TryParse(cols[0].Trim(), out h) || h == 0) continue;
                    if (!uint.TryParse(cols[1].Trim(), out p) || p == 0) continue;
                    string proc = string.Join(":", cols, 2, cols.Length - 2).Trim();
                    if (proc.Length == 0) continue;
                    AppShareTargetEntry e = new AppShareTargetEntry();
                    e.Hwnd = h; e.Pid = p; e.ProcessName = proc;
                    list.Add(e);
                }
            }
            return list;
        }

        public static List<string> ReadAllowedProcesses()
        {
            string raw = ReadStr(RegistryHive.CurrentUser, "Processes");
            if (string.IsNullOrEmpty(raw) && DisplayConsent.UseMachineScope)
                raw = ReadStr(RegistryHive.LocalMachine, "Processes");
            List<string> list = new List<string>();
            if (!string.IsNullOrEmpty(raw))
            {
                foreach (string part in raw.Split('|'))
                {
                    string s = part.Trim();
                    if (s.Length > 0 && !list.Contains(s)) list.Add(s);
                }
            }
            return list;
        }

        public static List<ulong> ReadAllowedHwnds()
        {
            string raw = ReadStr(RegistryHive.CurrentUser, "Hwnds");
            if (string.IsNullOrEmpty(raw) && DisplayConsent.UseMachineScope)
                raw = ReadStr(RegistryHive.LocalMachine, "Hwnds");
            List<ulong> list = new List<ulong>();
            if (!string.IsNullOrEmpty(raw))
            {
                foreach (string part in raw.Split('|'))
                {
                    ulong h;
                    if (ulong.TryParse(part.Trim(), out h) && h != 0 && !list.Contains(h))
                        list.Add(h);
                }
            }
            return list;
        }

        public static void SaveConfig(bool allow, List<string> processes, List<ulong> hwnds,
            List<AppShareTargetEntry> targets = null)
        {
            string ps = processes == null ? "" : string.Join("|", processes.ToArray());
            List<string> hs = new List<string>();
            if (hwnds != null)
            {
                for (int i = 0; i < hwnds.Count; i++) hs.Add(hwnds[i].ToString());
            }
            string hstr = string.Join("|", hs.ToArray());
            List<string> ts = new List<string>();
            if (targets != null)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    AppShareTargetEntry e = targets[i];
                    if (e != null && e.Hwnd != 0 && e.Pid != 0 && !string.IsNullOrEmpty(e.ProcessName))
                        ts.Add(e.Hwnd + ":" + e.Pid + ":" + e.ProcessName.Replace("|", ""));
                }
            }
            string tstr = string.Join("|", ts.ToArray());

            WriteConfig(RegistryHive.CurrentUser, allow, ps, hstr, tstr);
            try
            {
                if (IsAdmin()) WriteConfig(RegistryHive.LocalMachine, allow, ps, hstr, tstr);
            }
            catch (Exception) { }
        }

        public static void Clear()
        {
            SaveConfig(false, new List<string>(), new List<ulong>(), new List<AppShareTargetEntry>());
        }

        /// <summary>枚举当前桌面可供共享的普通应用窗口（排除桌面、任务栏和 SpanScreen 自身）。</summary>
        public static List<ShareableAppInfo> EnumShareableApps()
        {
            List<ShareableAppInfo> list = new List<ShareableAppInfo>();
            uint selfPid = (uint)Process.GetCurrentProcess().Id;
            EnumWindows(delegate(IntPtr hwnd, IntPtr lp)
            {
                if (!IsWindowVisible(hwnd)) return true;
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0 || pid == selfPid) return true;
                int style = GetWindowLongW(hwnd, -16);
                int ex = GetWindowLongW(hwnd, -20);
                if ((style & 0x40000000) != 0) return true; // WS_CHILD
                if ((ex & 0x00000080) != 0 && (ex & 0x00040000) == 0) return true; // toolwindow

                StringBuilder sb = new StringBuilder(256);
                GetWindowTextW(hwnd, sb, sb.Capacity);
                string title = sb.ToString().Trim();
                if (string.IsNullOrEmpty(title)) return true;

                StringBuilder csb = new StringBuilder(128);
                GetClassNameW(hwnd, csb, csb.Capacity);
                string cls = csb.ToString();
                if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" ||
                    cls == "ApplicationFrameWindow" && title == "Program Manager") return true;

                Rectangle vis = CollabStage.GetVisualBounds(hwnd);
                if (vis.Width < 120 || vis.Height < 80) return true;

                string procName = "";
                try
                {
                    using (Process p = Process.GetProcessById((int)pid))
                        procName = p.ProcessName;
                }
                catch (Exception) { procName = "pid:" + pid; }

                ShareableAppInfo info = new ShareableAppInfo();
                info.Hwnd = (ulong)hwnd.ToInt64();
                info.Pid = pid;
                info.ProcessName = procName;
                info.Title = title;
                list.Add(info);
                return true;
            }, IntPtr.Zero);
            return list;
        }

        public static bool RequestHostApproval(string borrowerName, string sharedSummary, AppShareHello req)
        {
            if (DebugOverride.HasValue) return DebugOverride.Value;
            string who = AppSharePromptBuilder.SanitizeUntrustedText(borrowerName, 64);
            if (string.IsNullOrEmpty(who)) who = "同事电脑";
            string workDir = req != null ? AppSharePromptBuilder.SanitizeUntrustedText(req.WorkDir, 260) : "";
            string msg = string.Format(
                "「{0}」请求借用你已勾选共享的应用：\r\n" +
                "  · 共享应用：{1}\r\n" +
                "  · 隔离范围：仅共享所选应用窗口，对方无法看到本机桌面与其他程序\r\n" +
                "  · 防抢保护：你操作本机鼠标键盘时，对方点击自动礼让暂停\r\n" +
                "  · 对方开放的 AI 协作目录：{2}\r\n\r\n" +
                "随时可按 Ctrl+Alt+Shift+F12 或点击悬浮条立即收回应用。\r\n是否允许本次借用？",
                who,
                string.IsNullOrEmpty(sharedSummary) ? "已选应用" : sharedSummary,
                string.IsNullOrEmpty(workDir) ? "（未开放文件）" : workDir);
            return ShowTimedConfirmDialog("SpanScreen 应用共享请求", msg, 45);
        }

        /// <summary>
        /// 可定时自动关闭的置顶确认对话框（CA-10）：
        /// 替代永不超时的 Win32 MessageBox(ServiceNotification)，倒计时归零自动按「拒绝」关闭。
        /// </summary>
        internal static bool ShowTimedConfirmDialog(string title, string message, int timeoutSeconds)
        {
            bool ignored;
            return ShowTimedConfirmDialog(title, message, timeoutSeconds, null, out ignored);
        }

        internal static bool ShowTimedConfirmDialog(string title, string message, int timeoutSeconds,
            string rememberCheckText, out bool rememberChecked)
        {
            return ShowTimedConfirmDialog(title, message, timeoutSeconds, rememberCheckText, out rememberChecked, null);
        }

        internal static bool ShowTimedConfirmDialog(string title, string message, int timeoutSeconds,
            string rememberCheckText, out bool rememberChecked, ManualResetEvent cancelEvent)
        {
            if (timeoutSeconds <= 0) timeoutSeconds = 45;
            bool approved = false;
            bool rem = false;
            bool hasCheck = !string.IsNullOrEmpty(rememberCheckText);
            ManualResetEvent done = new ManualResetEvent(false);
            Form activeForm = null;
            object formLk = new object();
            Thread t = new Thread(delegate()
            {
                try
                {
                    if (cancelEvent != null && cancelEvent.WaitOne(0)) return;
                    using (Form f = new Form())
                    {
                        lock (formLk) activeForm = f;
                        f.Text = title ?? "SpanScreen 安全确认";
                        f.StartPosition = FormStartPosition.CenterScreen;
                        f.FormBorderStyle = FormBorderStyle.FixedDialog;
                        f.MaximizeBox = false;
                        f.MinimizeBox = false;
                        f.TopMost = true;
                        f.ShowInTaskbar = true;
                        f.ClientSize = new Size(490, hasCheck ? 322 : 290);
                        f.Font = new Font("Microsoft YaHei UI", 9.5f);

                        Label lbl = new Label();
                        lbl.Left = 18; lbl.Top = 16; lbl.Width = 454; lbl.Height = 196;
                        lbl.Text = message ?? "";
                        f.Controls.Add(lbl);

                        CheckBox chkRemember = null;
                        if (hasCheck)
                        {
                            chkRemember = new CheckBox();
                            chkRemember.Left = 18; chkRemember.Top = 216;
                            chkRemember.Width = 454; chkRemember.Height = 28;
                            chkRemember.Text = rememberCheckText;
                            chkRemember.Checked = false;
                            f.Controls.Add(chkRemember);
                        }

                        int btnTop = hasCheck ? 264 : 234;
                        int remain = timeoutSeconds;
                        Label cd = new Label();
                        cd.Left = 18; cd.Top = btnTop + 4; cd.Width = 220; cd.Height = 26;
                        cd.ForeColor = Color.FromArgb(100, 116, 139);
                        cd.Text = remain + " 秒后自动拒绝";
                        f.Controls.Add(cd);

                        Button btnNo = new Button();
                        btnNo.Text = "拒绝";
                        btnNo.Width = 96; btnNo.Height = 32;
                        btnNo.Left = 376; btnNo.Top = btnTop;
                        btnNo.DialogResult = DialogResult.No;
                        f.Controls.Add(btnNo);

                        Button btnYes = new Button();
                        btnYes.Text = "允许";
                        btnYes.Width = 96; btnYes.Height = 32;
                        btnYes.Left = 270; btnYes.Top = btnTop;
                        btnYes.DialogResult = DialogResult.Yes;
                        f.Controls.Add(btnYes);

                        f.AcceptButton = btnNo; // 默认拒绝，回车不会误允许
                        f.CancelButton = btnNo;

                        System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
                        timer.Interval = 500;
                        int halfTicks = remain * 2;
                        timer.Tick += delegate
                        {
                            // P3-01(d): 暂停或断开共享时立刻自动关闭待确认弹窗
                            if (cancelEvent != null && cancelEvent.WaitOne(0))
                            {
                                timer.Stop();
                                f.DialogResult = DialogResult.Cancel;
                                f.Close();
                                return;
                            }
                            halfTicks--;
                            if (halfTicks <= 0)
                            {
                                timer.Stop();
                                f.DialogResult = DialogResult.No;
                                f.Close();
                            }
                            else if ((halfTicks % 2) == 0)
                            {
                                cd.Text = (halfTicks / 2) + " 秒后自动拒绝";
                            }
                        };
                        f.Shown += delegate
                        {
                            if (cancelEvent != null && cancelEvent.WaitOne(0))
                            {
                                f.DialogResult = DialogResult.Cancel;
                                f.Close();
                                return;
                            }
                            f.Activate();
                            btnNo.Focus();
                            timer.Start();
                        };
                        f.FormClosed += delegate
                        {
                            lock (formLk) activeForm = null;
                            try { timer.Stop(); timer.Dispose(); } catch (Exception) { }
                        };

                        DialogResult r = f.ShowDialog();
                        approved = (r == DialogResult.Yes) && (cancelEvent == null || !cancelEvent.WaitOne(0));
                        rem = approved && chkRemember != null && chkRemember.Checked;
                    }
                }
                catch (Exception) { approved = false; rem = false; }
                finally
                {
                    lock (formLk) activeForm = null;
                    try { done.Set(); } catch (Exception) { }
                }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();

            if (cancelEvent != null)
            {
                int idx = WaitHandle.WaitAny(new WaitHandle[] { done, cancelEvent }, (timeoutSeconds + 3) * 1000);
                if (idx != 0)
                {
                    approved = false;
                    rem = false;
                    Form fClose;
                    lock (formLk) fClose = activeForm;
                    if (fClose != null)
                    {
                        try { fClose.BeginInvoke((Action)delegate { try { fClose.DialogResult = DialogResult.Cancel; fClose.Close(); } catch (Exception) { } }); }
                        catch (Exception) { }
                    }
                    try { done.WaitOne(1500); } catch (Exception) { }
                }
            }
            else
            {
                if (!done.WaitOne((timeoutSeconds + 3) * 1000))
                {
                    approved = false;
                    rem = false;
                }
            }
            rememberChecked = rem;
            return approved;
        }

        delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr hwnd, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr hwnd, StringBuilder sb, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr hwnd, StringBuilder sb, int max);

        static bool? ReadValidAllow(RegistryHive hive)
        {
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Default))
                using (RegistryKey k = root.OpenSubKey(KeyPath))
                {
                    if (k == null) return null;
                    object v = k.GetValue("Allow");
                    if (!(v is int)) return null;
                    if ((int)v == 0) return false;
                    long ticks = 0;
                    object tv = k.GetValue("AllowUtc");
                    if (tv is long) ticks = (long)tv;
                    string sid = k.GetValue("AllowSid") as string ?? "";
                    return DisplayConsent.IsConsentStillFresh(ticks, sid, delegate(string boundSid)
                    {
                        try
                        {
                            using (RegistryKey rw = root.OpenSubKey(KeyPath, true))
                            {
                                if (rw != null) rw.SetValue("AllowSid", boundSid, RegistryValueKind.String);
                            }
                        }
                        catch (Exception) { }
                    });
                }
            }
            catch (Exception) { }
            return null;
        }

        static string ReadStr(RegistryHive hive, string name)
        {
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Default))
                using (RegistryKey k = root.OpenSubKey(KeyPath))
                {
                    object v = k == null ? null : k.GetValue(name);
                    return v == null ? "" : v.ToString();
                }
            }
            catch (Exception) { return ""; }
        }

        static void WriteConfig(RegistryHive hive, bool allow, string processes, string hwnds, string targets)
        {
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Default))
                using (RegistryKey k = root.CreateSubKey(KeyPath))
                {
                    k.SetValue("Allow", allow ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("AllowUtc", allow ? DateTime.UtcNow.Ticks : 0L, RegistryValueKind.QWord);
                    k.SetValue("AllowSid", allow ? DisplayConsent.ResolveSessionIdForGrant() : "", RegistryValueKind.String);
                    k.SetValue("Processes", processes ?? "", RegistryValueKind.String);
                    k.SetValue("Hwnds", hwnds ?? "", RegistryValueKind.String);
                    k.SetValue("Targets", targets ?? "", RegistryValueKind.String);
                }
            }
            catch (Exception) { }
        }

        static bool IsAdmin()
        {
            try
            {
                using (System.Security.Principal.WindowsIdentity id =
                    System.Security.Principal.WindowsIdentity.GetCurrent())
                {
                    System.Security.Principal.WindowsPrincipal p =
                        new System.Security.Principal.WindowsPrincipal(id);
                    return p.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                }
            }
            catch (Exception) { return false; }
        }
    }
}
