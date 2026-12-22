using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;
using NewLanVnc.Collab;

namespace NewLanVnc.AppShare
{
    /// <summary>
    /// B 端文件沙箱路径守卫：
    /// 严防目录穿越（..）、同前缀目录绕过（AI协作_evil）、UNC 路径、NTFS 数据流（ADS）与符号链接逃逸。
    /// </summary>
    internal static class SandboxPathGuard
    {
        public static bool ResolveSafePath(string rootDir, string inputPath, out string fullPath, out string error)
        {
            fullPath = null;
            error = null;
            if (string.IsNullOrEmpty(rootDir))
            {
                error = "B 端未配置授权工作目录";
                return false;
            }
            string canonRoot;
            try { canonRoot = Path.GetFullPath(rootDir).TrimEnd('\\', '/'); }
            catch (Exception e) { error = "工作目录无效: " + e.Message; return false; }

            string raw = (inputPath ?? "").Trim();
            if (raw.IndexOf('\0') >= 0) { error = "路径包含非法字符"; return false; }
            // P2-44: 同时拦截 \\、//、/\、\/ 混合斜杠 UNC 与设备路径前缀（\\?\、\\.\）
            string slashNorm = raw.Replace('/', '\\');
            if (slashNorm.StartsWith("\\\\", StringComparison.Ordinal))
            {
                error = "禁止访问网络 UNC 或设备路径";
                return false;
            }

            // 禁止 NTFS Alternate Data Streams（允许合法的盘符冒号，如 C:\...）
            int colonIdx = raw.IndexOf(':');
            if (colonIdx >= 0 && !(colonIdx == 1 && raw.Length >= 2 && char.IsLetter(raw[0]) &&
                raw.IndexOf(':', 2) < 0))
            {
                error = "路径包含非法冒号";
                return false;
            }

            string combined;
            try
            {
                if (string.IsNullOrEmpty(raw) || raw == "." || raw == "/" || raw == "\\")
                    combined = canonRoot;
                else if (Path.IsPathRooted(raw))
                    combined = Path.GetFullPath(raw);
                else
                    combined = Path.GetFullPath(Path.Combine(canonRoot, raw));
            }
            catch (Exception e)
            {
                error = "路径解析失败: " + e.Message;
                return false;
            }

            string trimmed = combined.TrimEnd('\\', '/');
            string rootWithSlash = canonRoot + Path.DirectorySeparatorChar;
            bool inside = string.Equals(trimmed, canonRoot, StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith(rootWithSlash, StringComparison.OrdinalIgnoreCase);
            if (!inside)
            {
                error = "访问拒绝：路径超出 B 端授权工作目录范围，仅允许访问 " + canonRoot + " 内";
                return false;
            }

            // 检查从根目录到目标路径中已存在的各级目录/文件，拒绝符号链接/目录联接逃逸。
            string cur = trimmed;
            while (cur.Length >= canonRoot.Length)
            {
                try
                {
                    if (Directory.Exists(cur) || File.Exists(cur))
                    {
                        FileAttributes attrs = File.GetAttributes(cur);
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                        {
                            error = "访问拒绝：禁止穿越符号链接或目录联接";
                            return false;
                        }
                    }
                }
                catch (Exception)
                {
                    error = "访问拒绝：无法校验路径属性";
                    return false;
                }
                if (string.Equals(cur, canonRoot, StringComparison.OrdinalIgnoreCase)) break;
                string parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent) || parent == cur) break;
                cur = parent;
            }

            fullPath = trimmed;
            return true;
        }
    }

    internal sealed class PeerToolException : Exception
    {
        public readonly string ErrorCode;
        public readonly string Hint;

        public PeerToolException(string code, string message, string hint = null)
            : base(message)
        {
            ErrorCode = code ?? "ERR_EXEC_FAILED";
            Hint = hint;
        }
    }

    /// <summary>
    /// 运行在借用方（B 端）用户会话内的沙箱化 AI 工具执行器：
    /// - 严格校验 AppSharePermissions（Paused / AllowFs / AllowGui / AllowExec / WorkDir）；
    /// - 高危操作（删文件、覆盖已有文件、启动程序）支持 B 端弹窗二次确认；
    /// - 不调用 PowerShell / cmd.exe，兼容企业终端安全软件/EDR 环境；
    /// - 全程记录审计日志。
    /// </summary>
    internal sealed class AppSharePeerExecutor
    {
        static readonly HashSet<string> DangerousExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".com", ".bat", ".cmd", ".ps1", ".psm1", ".psd1",
            ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta",
            ".scr", ".pif", ".msi", ".msp", ".mst", ".lnk", ".url",
            ".reg", ".inf", ".cpl", ".dll", ".sys", ".ocx", ".jar",
            ".scf", ".application", ".appref-ms", ".msc"
        };

        static readonly HashSet<string> BlockedInterpreters = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "powershell.exe", "powershell_ise.exe", "pwsh.exe", "cmd.exe", "wscript.exe", "cscript.exe",
            "mshta.exe", "rundll32.exe", "regsvr32.exe", "certutil.exe", "bitsadmin.exe",
            "msiexec.exe", "reg.exe", "sc.exe", "schtasks.exe", "wmic.exe",
            "conhost.exe", "wt.exe", "windowsterminal.exe", "bash.exe", "wsl.exe",
            "python.exe", "pythonw.exe", "py.exe", "node.exe", "java.exe", "javaw.exe",
            "perl.exe", "ruby.exe", "php.exe", "msbuild.exe", "installutil.exe",
            "regasm.exe", "regsvcs.exe", "forfiles.exe", "pcalua.exe",
            "ftp.exe", "ssh.exe", "sftp.exe", "scp.exe", "curl.exe", "tar.exe", "certreq.exe",
            "hh.exe", "mmc.exe", "control.exe"
        };

        readonly AppSharePermissions perms;
        readonly CollabInputInjector injector = new CollabInputInjector();
        readonly Action<string> onActivityNotice;
        // P1-08: 高危安全确认弹窗计数 + 原子互斥门，彻底消除确认检查与 SendInput 之间的 25ms TOCTOU 窗口。
        readonly object guiConfirmLock = new object();
        readonly ManualResetEvent confirmCancelEvent = new ManualResetEvent(false);
        int activeConfirmCount;
        static readonly int SelfProcessId = Process.GetCurrentProcess().Id;

        /// <summary>P3-01(d): 暂停或断开应用共享时立即中断全部正在等待人工点击的高危确认弹窗。</summary>
        public void CancelPendingConfirms()
        {
            try { confirmCancelEvent.Set(); } catch (Exception) { }
        }

        public void ResetConfirmCancel()
        {
            try { confirmCancelEvent.Reset(); } catch (Exception) { }
        }

        static bool IsDangerousExtension(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string trimmed = path.TrimEnd('.', ' ');
            string ext = Path.GetExtension(trimmed);
            return !string.IsNullOrEmpty(ext) && DangerousExtensions.Contains(ext);
        }

        /// <summary>单机自检用：替代弹窗直接决定高危确认结果（null=正常弹框）。</summary>
        public Func<string, bool> DebugConfirmHook;

        public AppSharePeerExecutor(AppSharePermissions permissions, Action<string> noticeCallback)
        {
            perms = permissions;
            onActivityNotice = noticeCallback;
        }

        public void Execute(string toolName, string argsJson, out bool ok, out string resultJson)
        {
            ok = false;
            Dictionary<string, object> args = null;
            try { args = MiniJson.ParseObject(argsJson ?? "{}") ?? new Dictionary<string, object>(); }
            catch (Exception e)
            {
                resultJson = MakeError("ERR_INVALID_ARGS", "参数 JSON 无效: " + e.Message, "请检查参数 JSON 语法或运行 `--peer tools` 查看 Schema。");
                return;
            }

            if (perms.Paused)
            {
                Log.Audit("ai_tool_blocked", "tool", toolName, "reason", "paused");
                resultJson = MakeError("ERR_PAUSED", "B 端已暂停 AI 操作（等待用户恢复）", "请等待对端用户点击「恢复 AI」后再继续，切勿反复重试。");
                return;
            }

            Notify("AI 正在执行：" + toolName);
            try
            {
                switch (toolName)
                {
                    // ---- 文件系统（严格锁死 WorkDir） ----
                    case "spanscreen_peer_fs_list":
                        EnsurePerm(perms.AllowFs, "文件读写");
                        resultJson = DoFsList(args);
                        ok = true;
                        break;
                    case "spanscreen_peer_fs_stat":
                        EnsurePerm(perms.AllowFs, "文件读写");
                        resultJson = DoFsStat(args);
                        ok = true;
                        break;
                    case "spanscreen_peer_fs_read":
                        EnsurePerm(perms.AllowFs, "文件读写");
                        resultJson = DoFsRead(args);
                        ok = true;
                        break;
                    case "spanscreen_peer_fs_write":
                        EnsurePerm(perms.AllowFs, "文件读写");
                        resultJson = DoFsWrite(args);
                        ok = true;
                        break;
                    case "spanscreen_peer_fs_mkdir":
                        EnsurePerm(perms.AllowFs, "文件读写");
                        resultJson = DoFsMkdir(args);
                        ok = true;
                        break;
                    case "spanscreen_peer_fs_move":
                        EnsurePerm(perms.AllowFs, "文件读写");
                        resultJson = DoFsMove(args);
                        ok = true;
                        break;
                    case "spanscreen_peer_fs_delete":
                        EnsurePerm(perms.AllowFs, "文件读写");
                        resultJson = DoFsDelete(args);
                        ok = true;
                        break;

                    // ---- 界面视觉、UIA 控件树与键鼠 ----
                    case "spanscreen_peer_screenshot":
                        EnsurePerm(perms.AllowGui, "屏幕查看与界面操控");
                        resultJson = DoScreenshot(args);
                        ok = true;
                        break;
                    case "spanscreen_peer_list_windows":
                        EnsurePerm(perms.AllowGui, "屏幕查看与界面操控");
                        resultJson = DoListWindows();
                        ok = true;
                        break;
                    case "spanscreen_peer_ui_tree":
                        EnsurePerm(perms.AllowGui, "屏幕查看与界面操控");
                        EnsureNotConfirming("ui_tree");
                        resultJson = DoUiTree(args);
                        ok = true;
                        break;
                    case "spanscreen_peer_focus_window":
                        EnsurePerm(perms.AllowGui, "屏幕查看与界面操控");
                        EnsureNotConfirming("focus_window");
                        resultJson = DoFocusWindow(args);
                        ok = true;
                        break;
                    case "spanscreen_peer_mouse":
                        EnsurePerm(perms.AllowGui, "屏幕查看与界面操控");
                        EnsureNotConfirming("mouse");
                        resultJson = DoMouse(args);
                        ok = true;
                        break;
                    case "spanscreen_peer_keyboard":
                        EnsurePerm(perms.AllowGui, "屏幕查看与界面操控");
                        EnsureNotConfirming("keyboard");
                        resultJson = DoKeyboard(args);
                        ok = true;
                        break;

                    // ---- 受控打开文件/程序（默认关闭，禁 PowerShell/CMD） ----
                    case "spanscreen_peer_launch":
                        EnsurePerm(perms.AllowExec, "受控打开程序/文档");
                        resultJson = DoLaunch(args);
                        ok = true;
                        break;

                    default:
                        resultJson = MakeError("ERR_UNKNOWN_TOOL", "未知工具: " + toolName, "请运行 `--peer tools` 查看当前会话已授权的全部工具。");
                        ok = false;
                        break;
                }
                Log.Audit("ai_tool_exec", "tool", toolName, "ok", ok ? 1 : 0);
            }
            catch (PeerToolException pe)
            {
                ok = false;
                Log.Audit("ai_tool_error", "tool", toolName, "code", pe.ErrorCode, "err", pe.Message);
                resultJson = MakeError(pe.ErrorCode, pe.Message, pe.Hint);
            }
            catch (FileNotFoundException fnf)
            {
                ok = false;
                Log.Audit("ai_tool_error", "tool", toolName, "err", fnf.Message);
                resultJson = MakeError("ERR_NOT_FOUND", fnf.Message, "可用 `--peer fs-list` 检查工作目录内的实际文件列表。");
            }
            catch (DirectoryNotFoundException dnf)
            {
                ok = false;
                Log.Audit("ai_tool_error", "tool", toolName, "err", dnf.Message);
                resultJson = MakeError("ERR_NOT_FOUND", dnf.Message, "可用 `--peer fs-list` 检查目录结构。");
            }
            catch (ArgumentException ae)
            {
                ok = false;
                Log.Audit("ai_tool_error", "tool", toolName, "err", ae.Message);
                resultJson = MakeError("ERR_INVALID_ARGS", ae.Message, "请运行 `--peer tools` 或 `--peer help` 核对参数。");
            }
            catch (UnauthorizedAccessException ue)
            {
                ok = false;
                Log.Audit("ai_tool_error", "tool", toolName, "err", ue.Message);
                resultJson = MakeError("ERR_PERM_DENIED", ue.Message, "请如实向用户说明权限限制，切勿尝试绕过。");
            }
            catch (Exception e)
            {
                ok = false;
                Log.Audit("ai_tool_error", "tool", toolName, "err", e.Message);
                resultJson = MakeError("ERR_EXEC_FAILED", e.Message, null);
            }
        }

        static void EnsurePerm(bool allowed, string label)
        {
            if (!allowed)
                throw new PeerToolException("ERR_PERM_DENIED", "B 端未开启「" + label + "」权限",
                    "请向用户说明当前共享会话未授权「" + label + "」。");
        }

        string ResolveOrThrow(string inputPath)
        {
            string full, err;
            if (!SandboxPathGuard.ResolveSafePath(perms.WorkDir, inputPath, out full, out err))
                throw new PeerToolException("ERR_SANDBOX_DENIED", err,
                    "文件操作仅允许在 B 端授权工作目录（" + (perms.WorkDir ?? "") + "）内进行，请使用相对路径或该目录内路径。");
            return full;
        }

        void EnsureNotPaused()
        {
            if (perms.Paused)
                throw new PeerToolException("ERR_PAUSED", "B 端已暂停 AI 操作，已中止执行",
                    "请等待对端恢复 AI 后再继续。");
        }

        void EnsureNotConfirming(string op)
        {
            if (Interlocked.CompareExchange(ref activeConfirmCount, 0, 0) > 0)
                throw new PeerToolException("ERR_BUSY",
                    "B 端正在等待人工安全确认，确认期间禁止执行界面或键鼠操作（" + op + "）",
                    "请等待用户手动点击确认框后再继续操作。");
        }

        void EnsureConfirmed(string summary, bool allowSessionOverwriteRemember = false)
        {
            // P3-01(d): 先检查暂停态，绝不允许 SessionAutoApproveOverwrite 早退绕过暂停！
            if (perms.Paused)
                throw new PeerToolException("ERR_PAUSED", "B 端已暂停 AI 操作，已中止执行",
                    "请等待对端恢复 AI 后再继续。");
            if (!perms.ConfirmHighRisk) return;
            if (allowSessionOverwriteRemember && perms.SessionAutoApproveOverwrite) return;
            if (DebugConfirmHook != null)
            {
                if (!DebugConfirmHook(summary))
                    throw new PeerToolException("ERR_CONFIRM_REJECTED", "B 端用户拒绝了该高危操作：" + summary,
                        "请如实告知用户该操作被拒绝，切勿自动重试。");
                if (perms.Paused)
                    throw new PeerToolException("ERR_PAUSED", "确认期间 B 端已暂停 AI 操作，已中止执行",
                        "请等待对端恢复 AI 后再继续。");
                return;
            }
            bool remember = false;
            bool approved = false;
            // P1-08: 在 guiConfirmLock 内置位 activeConfirmCount，确保与任意在途 SendInput 严格互斥
            lock (guiConfirmLock)
            {
                Interlocked.Increment(ref activeConfirmCount);
            }
            try
            {
                bool dummyRem;
                approved = allowSessionOverwriteRemember
                    ? AppShareConsent.ShowTimedConfirmDialog(
                        "SpanScreen AI 安全确认",
                        "共享 AI 请求在你的电脑上执行高危操作：\r\n\r\n" + summary + "\r\n\r\n是否允许执行？",
                        45,
                        "本会话内允许自动覆盖工作目录中的已有文件（删文件与启动程序仍弹窗确认）",
                        out remember,
                        confirmCancelEvent)
                    : AppShareConsent.ShowTimedConfirmDialog(
                        "SpanScreen AI 安全确认",
                        "共享 AI 请求在你的电脑上执行高危操作：\r\n\r\n" + summary + "\r\n\r\n是否允许执行？",
                        45,
                        null,
                        out dummyRem,
                        confirmCancelEvent);
            }
            finally
            {
                lock (guiConfirmLock)
                {
                    Interlocked.Decrement(ref activeConfirmCount);
                }
            }
            // P3-01(d): 确认期间若 B 端已暂停 AI，则即使用户点允许也必须立即中止
            if (perms.Paused)
                throw new PeerToolException("ERR_PAUSED", "确认期间 B 端已暂停 AI 操作，已中止执行",
                    "请等待对端恢复 AI 后再继续。");
            if (!approved)
                throw new PeerToolException("ERR_CONFIRM_REJECTED", "B 端用户拒绝了该高危操作：" + summary,
                    "请如实告知用户该操作被拒绝或超时，切勿自动重试。");
            if (allowSessionOverwriteRemember && remember)
            {
                perms.SessionAutoApproveOverwrite = true;
                Log.Audit("ai_session_auto_overwrite_enabled");
            }
        }

        // ------------------------------------------------------------------
        // 文件系统工具
        // ------------------------------------------------------------------
        string DoFsList(Dictionary<string, object> args)
        {
            string rel = MiniJson.GetString(args, "path", "");
            bool recursive = MiniJson.GetBool(args, "recursive", false);
            int maxEntries = Math.Max(1, Math.Min(500, MiniJson.GetInt(args, "maxEntries", 200)));
            string dir = ResolveOrThrow(rel);
            if (!Directory.Exists(dir)) throw new DirectoryNotFoundException("目录不存在: " + rel);

            string rootNorm = Path.GetFullPath(perms.WorkDir).TrimEnd('\\', '/');
            List<object> items = new List<object>();

            // P2-41: 放弃 SearchOption.AllDirectories（会先穿透 junction/symlink 列出外部文件），
            // 改用手写队列逐层扫描，遇到 ReparsePoint 目录直接跳过绝不下降。
            Queue<string> pendingDirs = new Queue<string>();
            pendingDirs.Enqueue(dir);
            while (pendingDirs.Count > 0 && items.Count < maxEntries)
            {
                // P3-01(d): 递归枚举中途检测暂停态，及时中断长任务
                EnsureNotPaused();
                string curDir = pendingDirs.Dequeue();
                IEnumerable<string> entries;
                try { entries = Directory.EnumerateFileSystemEntries(curDir, "*", SearchOption.TopDirectoryOnly); }
                catch (Exception) { continue; }

                foreach (string entry in entries)
                {
                    if (items.Count >= maxEntries) break;
                    if ((items.Count & 31) == 0) EnsureNotPaused();
                    try
                    {
                        FileAttributes attr = File.GetAttributes(entry);
                        if ((attr & FileAttributes.ReparsePoint) != 0) continue;
                        bool isDir = (attr & FileAttributes.Directory) != 0;
                        string relPath = entry.Length > rootNorm.Length
                            ? entry.Substring(rootNorm.Length).TrimStart('\\', '/')
                            : "";
                        Dictionary<string, object> row = new Dictionary<string, object>();
                        row["path"] = relPath;
                        row["type"] = isDir ? "dir" : "file";
                        if (!isDir)
                        {
                            FileInfo fi = new FileInfo(entry);
                            row["size"] = fi.Length;
                            row["modified"] = fi.LastWriteTime.ToString("yyyy-MM-ddTHH:mm:sszzz");
                        }
                        else
                        {
                            DirectoryInfo di = new DirectoryInfo(entry);
                            row["modified"] = di.LastWriteTime.ToString("yyyy-MM-ddTHH:mm:sszzz");
                            if (recursive) pendingDirs.Enqueue(entry);
                        }
                        items.Add(row);
                    }
                    catch (Exception) { }
                }
            }

            Dictionary<string, object> res = new Dictionary<string, object>();
            res["workDir"] = rootNorm;
            res["count"] = items.Count;
            res["truncated"] = items.Count >= maxEntries;
            res["items"] = items;
            return MiniJson.Serialize(res);
        }

        string DoFsStat(Dictionary<string, object> args)
        {
            string rel = MiniJson.GetString(args, "path", "");
            if (string.IsNullOrEmpty(rel)) throw new ArgumentException("缺少 path 参数");
            string full = ResolveOrThrow(rel);
            string rootNorm = Path.GetFullPath(perms.WorkDir).TrimEnd('\\', '/');
            string normRel = full.Length > rootNorm.Length
                ? full.Substring(rootNorm.Length).TrimStart('\\', '/')
                : "";

            Dictionary<string, object> res = new Dictionary<string, object>();
            res["path"] = normRel;
            res["workDir"] = rootNorm;

            if (File.Exists(full))
            {
                FileInfo fi = new FileInfo(full);
                res["exists"] = true;
                res["type"] = "file";
                res["size"] = fi.Length;
                res["modified"] = fi.LastWriteTime.ToString("yyyy-MM-ddTHH:mm:sszzz");
                if (fi.Length <= 32L * 1024L * 1024L)
                {
                    res["sha256"] = ComputeFileSha256(full);
                }
                else
                {
                    res["sha256"] = "";
                    res["sha256Skipped"] = true;
                }
            }
            else if (Directory.Exists(full))
            {
                DirectoryInfo di = new DirectoryInfo(full);
                res["exists"] = true;
                res["type"] = "dir";
                res["modified"] = di.LastWriteTime.ToString("yyyy-MM-ddTHH:mm:sszzz");
            }
            else
            {
                res["exists"] = false;
                res["type"] = "none";
            }
            return MiniJson.Serialize(res);
        }

        string DoFsRead(Dictionary<string, object> args)
        {
            string rel = MiniJson.GetString(args, "path", "");
            string encoding = MiniJson.GetString(args, "encoding", "utf8");
            int maxBytes = Math.Max(1024, Math.Min(1024 * 1024, MiniJson.GetInt(args, "maxBytes", 128 * 1024)));
            long offset = Math.Max(0, MiniJson.GetLong(args, "offset", 0));
            string full = ResolveOrThrow(rel);
            if (!File.Exists(full)) throw new FileNotFoundException("文件不存在: " + rel);

            FileInfo fi = new FileInfo(full);
            byte[] buf;
            int read;
            using (FileStream fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (offset > fs.Length) offset = fs.Length;
                fs.Seek(offset, SeekOrigin.Begin);
                int toRead = (int)Math.Min(maxBytes, fs.Length - offset);
                buf = new byte[toRead];
                read = fs.Read(buf, 0, toRead);
            }

            bool isB64 = string.Equals(encoding, "base64", StringComparison.OrdinalIgnoreCase);
            string text = isB64 ? Convert.ToBase64String(buf, 0, read) : DecodeSmartText(buf, read);
            Dictionary<string, object> res = new Dictionary<string, object>();
            res["path"] = rel;
            res["encoding"] = isB64 ? "base64" : "utf8";
            res["totalBytes"] = fi.Length;
            res["offset"] = offset;
            res["bytesRead"] = read;
            res["truncated"] = (offset + read) < fi.Length;
            res["content"] = text;
            return MiniJson.Serialize(res);
        }

        static string DecodeSmartText(byte[] buf, int count)
        {
            if (count <= 0) return "";
            if (count >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF)
                return Encoding.UTF8.GetString(buf, 3, count - 3);
            try
            {
                UTF8Encoding strictUtf8 = new UTF8Encoding(false, true);
                return strictUtf8.GetString(buf, 0, count);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.Default.GetString(buf, 0, count);
            }
        }

        string DoFsWrite(Dictionary<string, object> args)
        {
            string rel = MiniJson.GetString(args, "path", "");
            string content = MiniJson.GetString(args, "content", "");
            string encoding = MiniJson.GetString(args, "encoding", "utf8");
            string onConflict = MiniJson.GetString(args, "onConflict", "confirm");
            if (string.IsNullOrEmpty(onConflict)) onConflict = "confirm";
            onConflict = onConflict.Trim().ToLowerInvariant();
            if (onConflict != "confirm" && onConflict != "rename" && onConflict != "fail")
                throw new ArgumentException("onConflict 仅支持 confirm / rename / fail");
            bool append = MiniJson.GetBool(args, "append", false);
            if (string.IsNullOrEmpty(rel)) throw new ArgumentException("缺少 path 参数");
            string full = ResolveOrThrow(rel);

            // CA-03: 禁止安全模式下落盘可执行/脚本文件；允许执行模式也必须经高危确认（不可被会话自动覆盖跳过）
            bool dangerous = IsDangerousExtension(full);
            if (dangerous)
            {
                if (!perms.AllowExec)
                    throw new UnauthorizedAccessException("安全模式下禁止写入可执行或脚本类文件：" + Path.GetFileName(full));
                EnsureConfirmed("写入可执行/脚本文件：\r\n" + full, false);
            }

            bool isB64 = string.Equals(encoding, "base64", StringComparison.OrdinalIgnoreCase);
            byte[] data;
            if (isB64)
            {
                try { data = Convert.FromBase64String(content ?? ""); }
                catch (FormatException) { throw new ArgumentException("base64 内容格式无效"); }
            }
            else
            {
                data = new UTF8Encoding(false).GetBytes(content);
            }
            if (data.Length > 10 * 1024 * 1024) throw new ArgumentException("单次写入不得超过 10MB");

            bool exists = File.Exists(full);
            bool overwritten = false;
            string renamedFrom = null;
            if (exists)
            {
                if (append)
                {
                    long curLen = new FileInfo(full).Length;
                    if (curLen + data.Length > 16L * 1024L * 1024L)
                        throw new ArgumentException("追加后文件总大小不得超过 16MB");
                    EnsureConfirmed("追加修改已有文件：\r\n" + full, !dangerous);
                    overwritten = true;
                }
                else if (onConflict == "fail")
                {
                    throw new PeerToolException("ERR_FILE_EXISTS", "目标文件已存在：" + rel,
                        "如需自动另存新版本可传 onConflict=\"rename\"，或使用默认 onConflict=\"confirm\" 请求对端确认覆盖。");
                }
                else if (onConflict == "rename")
                {
                    string dirPath = Path.GetDirectoryName(full);
                    string stem = Path.GetFileNameWithoutExtension(full);
                    string ext = Path.GetExtension(full);
                    string candidate = null;
                    for (int n = 1; n <= 999; n++)
                    {
                        string tryPath = Path.Combine(dirPath, string.Format("{0} ({1}){2}", stem, n, ext));
                        if (!File.Exists(tryPath) && !Directory.Exists(tryPath))
                        {
                            candidate = ResolveOrThrow(tryPath);
                            break;
                        }
                    }
                    if (candidate == null)
                        throw new PeerToolException("ERR_FILE_EXISTS", "自动重命名已达到 999 次上限，请清理目录或指定新文件名");
                    renamedFrom = rel;
                    full = candidate;
                    exists = false;
                }
                else
                {
                    EnsureConfirmed("覆盖修改已有文件：\r\n" + full, !dangerous);
                    overwritten = true;
                }
            }

            string parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
            {
                ResolveOrThrow(parent);
                Directory.CreateDirectory(parent);
            }

            // P3-01(d): 实际落盘前复核暂停态
            EnsureNotPaused();
            if (append)
            {
                using (FileStream fs = new FileStream(full, FileMode.Append, FileAccess.Write, FileShare.Read))
                    fs.Write(data, 0, data.Length);
            }
            else
            {
                File.WriteAllBytes(full, data);
            }

            string rootNorm = Path.GetFullPath(perms.WorkDir).TrimEnd('\\', '/');
            string finalRel = full.Length > rootNorm.Length
                ? full.Substring(rootNorm.Length).TrimStart('\\', '/')
                : rel;
            string sha256 = append ? ComputeFileSha256(full) : ComputeBytesSha256(data);

            Dictionary<string, object> res = new Dictionary<string, object>();
            res["path"] = finalRel;
            res["bytes"] = data.Length;
            res["encoding"] = isB64 ? "base64" : "utf8";
            res["existed"] = exists;
            res["overwritten"] = overwritten;
            res["sha256"] = sha256;
            if (!string.IsNullOrEmpty(renamedFrom)) res["renamedFrom"] = renamedFrom;
            return MiniJson.Serialize(res);
        }

        static string ComputeBytesSha256(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(data ?? new byte[0]);
                return BitConverter.ToString(h).Replace("-", "").ToLowerInvariant();
            }
        }

        string ComputeFileSha256(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                // P3-01(d): 分块哈希循环内实时响应暂停态，不把 32MB 读完才发现已暂停
                byte[] buf = new byte[65536];
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    EnsureNotPaused();
                    sha.TransformBlock(buf, 0, n, null, 0);
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        string DoFsMkdir(Dictionary<string, object> args)
        {
            string rel = MiniJson.GetString(args, "path", "");
            if (string.IsNullOrEmpty(rel)) throw new ArgumentException("缺少 path 参数");
            string full = ResolveOrThrow(rel);
            Directory.CreateDirectory(full);
            Dictionary<string, object> res = new Dictionary<string, object>();
            res["created"] = rel;
            return MiniJson.Serialize(res);
        }

        string DoFsMove(Dictionary<string, object> args)
        {
            string srcRel = MiniJson.GetString(args, "source", "");
            string dstRel = MiniJson.GetString(args, "destination", "");
            if (string.IsNullOrEmpty(srcRel) || string.IsNullOrEmpty(dstRel))
                throw new ArgumentException("缺少 source 或 destination");
            string src = ResolveOrThrow(srcRel);
            string dst = ResolveOrThrow(dstRel);
            string canonRoot = Path.GetFullPath(perms.WorkDir).TrimEnd('\\', '/');
            if (string.Equals(src, canonRoot, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("禁止移动工作根目录本身");
            if (IsDangerousExtension(dst))
            {
                if (!perms.AllowExec)
                    throw new UnauthorizedAccessException("安全模式下禁止将文件重命名为可执行/脚本后缀");
                // P2-42: 即使 AllowExec=true，重命名/移动为可执行或脚本后缀也必须二次确认
                EnsureConfirmed("将文件重命名/移动为可执行或脚本后缀：\r\n" + src + "\r\n→ " + dst);
            }

            // CA-15: 同路径或仅大小写改名绝不可先 File.Delete(dst) 误删源文件
            bool sameCaseInsensitive = string.Equals(src, dst, StringComparison.OrdinalIgnoreCase);
            if (sameCaseInsensitive)
            {
                if (string.Equals(src, dst, StringComparison.Ordinal))
                {
                    Dictionary<string, object> noop = new Dictionary<string, object>();
                    noop["moved"] = srcRel + " -> " + dstRel;
                    return MiniJson.Serialize(noop);
                }
                string tmp = src + ".nlvren_" + Guid.NewGuid().ToString("N");
                if (File.Exists(src)) { File.Move(src, tmp); File.Move(tmp, dst); }
                else if (Directory.Exists(src)) { Directory.Move(src, tmp); Directory.Move(tmp, dst); }
                else throw new FileNotFoundException("源路径不存在: " + srcRel);
            }
            else
            {
                if (File.Exists(dst)) EnsureConfirmed("移动并覆盖目标文件：\r\n" + dst);
                if (File.Exists(src))
                {
                    string parent = Path.GetDirectoryName(dst);
                    if (!string.IsNullOrEmpty(parent)) { ResolveOrThrow(parent); Directory.CreateDirectory(parent); }
                    if (File.Exists(dst)) File.Delete(dst);
                    File.Move(src, dst);
                }
                else if (Directory.Exists(src))
                {
                    Directory.Move(src, dst);
                }
                else
                {
                    throw new FileNotFoundException("源路径不存在: " + srcRel);
                }
            }

            Dictionary<string, object> res = new Dictionary<string, object>();
            res["moved"] = srcRel + " -> " + dstRel;
            return MiniJson.Serialize(res);
        }

        string DoFsDelete(Dictionary<string, object> args)
        {
            string rel = MiniJson.GetString(args, "path", "");
            if (string.IsNullOrEmpty(rel)) throw new ArgumentException("缺少 path 参数");
            string full = ResolveOrThrow(rel);
            string canonRoot = Path.GetFullPath(perms.WorkDir).TrimEnd('\\', '/');
            if (string.Equals(full, canonRoot, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("禁止删除工作根目录本身");
            if (!File.Exists(full)) throw new FileNotFoundException("文件不存在: " + rel);

            EnsureConfirmed("永久删除文件：\r\n" + full);
            File.Delete(full);
            Dictionary<string, object> res = new Dictionary<string, object>();
            res["deleted"] = rel;
            return MiniJson.Serialize(res);
        }

        // ------------------------------------------------------------------
        // 桌面截图、窗口枚举、原生 UI Automation 控件树、键鼠
        // ------------------------------------------------------------------
        string DoScreenshot(Dictionary<string, object> args)
        {
            int maxWidth = Math.Max(320, Math.Min(1920, MiniJson.GetInt(args, "maxWidth", 1280)));
            long hwndArg = MiniJson.GetLong(args, "hwnd", 0);
            Rectangle region = Screen.PrimaryScreen.Bounds;
            if (hwndArg != 0)
            {
                Rectangle wr = CollabStage.GetVisualBounds(new IntPtr(hwndArg));
                if (wr.Width >= 40 && wr.Height >= 40) region = wr;
            }

            using (Bitmap raw = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(raw))
                    g.CopyFromScreen(region.Left, region.Top, 0, 0, region.Size, CopyPixelOperation.SourceCopy);

                int outW = raw.Width;
                int outH = raw.Height;
                Bitmap target = raw;
                bool scaled = false;
                if (outW > maxWidth)
                {
                    outH = Math.Max(1, (int)Math.Round(raw.Height * (double)maxWidth / raw.Width));
                    outW = maxWidth;
                    target = new Bitmap(outW, outH, PixelFormat.Format24bppRgb);
                    scaled = true;
                    using (Graphics g2 = Graphics.FromImage(target))
                    {
                        g2.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g2.DrawImage(raw, 0, 0, outW, outH);
                    }
                }
                try
                {
                    using (MemoryStream ms = new MemoryStream())
                    {
                        target.Save(ms, ImageFormat.Png);
                        Dictionary<string, object> res = new Dictionary<string, object>();
                        res["__mcp_image_base64"] = Convert.ToBase64String(ms.ToArray());
                        res["__mcp_mime"] = "image/png";
                        res["originX"] = region.Left;
                        res["originY"] = region.Top;
                        res["screenW"] = region.Width;
                        res["screenH"] = region.Height;
                        res["imageW"] = outW;
                        res["imageH"] = outH;
                        return MiniJson.Serialize(res);
                    }
                }
                finally
                {
                    if (scaled) target.Dispose();
                }
            }
        }

        string DoListWindows()
        {
            List<ShareableAppInfo> apps = AppShareConsent.EnumShareableApps();
            IntPtr fg = GetForegroundWindow();
            List<object> arr = new List<object>();
            for (int i = 0; i < apps.Count; i++)
            {
                ShareableAppInfo a = apps[i];
                Rectangle r = CollabStage.GetVisualBounds(new IntPtr(unchecked((long)a.Hwnd)));
                Dictionary<string, object> row = new Dictionary<string, object>();
                row["hwnd"] = (long)a.Hwnd;
                row["process"] = a.ProcessName;
                row["title"] = a.Title;
                row["x"] = r.Left; row["y"] = r.Top; row["w"] = r.Width; row["h"] = r.Height;
                row["active"] = ((long)a.Hwnd == fg.ToInt64());
                arr.Add(row);
            }
            Dictionary<string, object> res = new Dictionary<string, object>();
            res["count"] = arr.Count;
            res["windows"] = arr;
            return MiniJson.Serialize(res);
        }

        string DoUiTree(Dictionary<string, object> args)
        {
            long hwndArg = MiniJson.GetLong(args, "hwnd", 0);
            int maxDepth = Math.Max(1, Math.Min(6, MiniJson.GetInt(args, "maxDepth", 4)));
            int maxNodes = Math.Max(10, Math.Min(200, MiniJson.GetInt(args, "maxNodes", 100)));

            IntPtr targetHwnd = hwndArg != 0 ? new IntPtr(hwndArg) : GetForegroundWindow();
            if (targetHwnd == IntPtr.Zero) throw new Exception("未找到目标窗口");

            AutomationElement root = AutomationElement.FromHandle(targetHwnd);
            if (root == null) throw new Exception("无法读取该窗口的 UI Automation 树");

            int count = 0;
            object tree = WalkUia(root, 0, maxDepth, maxNodes, ref count);
            Dictionary<string, object> res = new Dictionary<string, object>();
            res["hwnd"] = targetHwnd.ToInt64();
            res["nodeCount"] = count;
            res["root"] = tree;
            return MiniJson.Serialize(res);
        }

        static Dictionary<string, object> WalkUia(AutomationElement el, int depth, int maxDepth, int maxNodes, ref int count)
        {
            count++;
            Dictionary<string, object> node = new Dictionary<string, object>();
            try
            {
                node["name"] = el.Current.Name ?? "";
                node["type"] = el.Current.ControlType != null ? el.Current.ControlType.ProgrammaticName : "";
                string aid = el.Current.AutomationId ?? "";
                if (aid.Length > 0) node["id"] = aid;
                System.Windows.Rect br = el.Current.BoundingRectangle;
                if (!br.IsEmpty && !double.IsInfinity(br.X) && !double.IsInfinity(br.Width))
                {
                    node["rect"] = new int[]
                    {
                        (int)Math.Round(br.X), (int)Math.Round(br.Y),
                        (int)Math.Round(br.Width), (int)Math.Round(br.Height)
                    };
                }
            }
            catch (Exception) { }

            if (depth >= maxDepth || count >= maxNodes) return node;

            List<object> children = new List<object>();
            try
            {
                TreeWalker walker = TreeWalker.ControlViewWalker;
                AutomationElement child = walker.GetFirstChild(el);
                while (child != null && count < maxNodes)
                {
                    children.Add(WalkUia(child, depth + 1, maxDepth, maxNodes, ref count));
                    child = walker.GetNextSibling(child);
                }
            }
            catch (Exception) { }
            if (children.Count > 0) node["children"] = children;
            return node;
        }

        string DoFocusWindow(Dictionary<string, object> args)
        {
            long hwndArg = MiniJson.GetLong(args, "hwnd", 0);
            if (hwndArg == 0) throw new ArgumentException("缺少 hwnd");
            IntPtr h = new IntPtr(hwndArg);
            EnsureGuiTargetAllowed(h, "focus_window");
            CollabStage.ForceForeground(h);
            Dictionary<string, object> res = new Dictionary<string, object>();
            res["focused"] = hwndArg;
            return MiniJson.Serialize(res);
        }

        bool CheckGuiTargetAllowed(IntPtr hwnd, string op, out string reason)
        {
            reason = null;
            if (hwnd == IntPtr.Zero) return true;
            IntPtr root = GetAncestor(hwnd, GA_ROOT);
            if (root == IntPtr.Zero) root = hwnd;

            uint pid;
            GetWindowThreadProcessId(root, out pid);
            // P1-08: 绝对禁止 AI 向本进程自身窗口（含高危确认弹窗/共享栏）注入任何点击或按键！
            if ((int)pid == SelfProcessId)
            {
                reason = "安全拦截：禁止 AI 操控 SpanScreen 自身窗口与安全确认弹窗（" + op + "）";
                return false;
            }
            if (perms.AllowExec) return true;

            // P1-09: AllowExec=false 时拦截任务栏、开始菜单、系统搜索、运行框与命令解释器终端
            string cls = GetWindowClassName(root);
            if (IsBlockedShellClass(cls))
            {
                reason = "安全模式下（未授权启动程序）禁止操控任务栏/开始菜单/系统壳界面（" + cls + "）";
                return false;
            }
            string procName = GetProcessNameSafe((int)pid);
            if (IsBlockedGuiProcess(procName))
            {
                reason = "安全模式下（未授权启动程序）禁止向系统搜索/开始菜单/命令终端注入操作（" + procName + "）";
                return false;
            }
            // P1-09: AllowExec=false 时拦截全部 explorer.exe 顶层窗口（桌面图标、资源管理器、运行框），防止双击快捷方式或 Ctrl+L 逃逸
            if (string.Equals(procName, "explorer", StringComparison.OrdinalIgnoreCase))
            {
                reason = "安全模式下（未授权启动程序）禁止操控桌面与资源管理器窗口";
                return false;
            }
            return true;
        }

        static bool IsBlockedShellClass(string cls)
        {
            if (string.IsNullOrEmpty(cls)) return false;
            return string.Equals(cls, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cls, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cls, "NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cls, "TopLevelWindowForOverflowXamlIsland", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cls, "Start", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cls, "LauncherTipWnd", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cls, "Shell_InputSwitchTopLevelWindow", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cls, "CabinetWClass", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cls, "Progman", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cls, "WorkerW", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsBlockedGuiProcess(string procName)
        {
            if (string.IsNullOrEmpty(procName)) return false;
            string exe = procName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? procName : (procName + ".exe");
            if (BlockedInterpreters.Contains(exe)) return true;
            return string.Equals(procName, "StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase)
                || string.Equals(procName, "ShellExperienceHost", StringComparison.OrdinalIgnoreCase)
                || string.Equals(procName, "SearchHost", StringComparison.OrdinalIgnoreCase)
                || string.Equals(procName, "SearchApp", StringComparison.OrdinalIgnoreCase)
                || string.Equals(procName, "SearchUI", StringComparison.OrdinalIgnoreCase)
                || string.Equals(procName, "Taskmgr", StringComparison.OrdinalIgnoreCase);
        }

        static string GetWindowClassName(IntPtr hwnd)
        {
            try
            {
                StringBuilder sb = new StringBuilder(128);
                int n = GetClassName(hwnd, sb, sb.Capacity);
                return n > 0 ? sb.ToString() : "";
            }
            catch (Exception) { return ""; }
        }

        static string GetProcessNameSafe(int pid)
        {
            if (pid <= 0) return "";
            try
            {
                using (Process p = Process.GetProcessById(pid))
                    return p.ProcessName ?? "";
            }
            catch (Exception) { return ""; }
        }

        void EnsureGuiTargetAllowed(IntPtr hwnd, string op)
        {
            string reason;
            if (!CheckGuiTargetAllowed(hwnd, op, out reason))
                throw new PeerToolException("ERR_PERM_DENIED", reason,
                    "当前会话未授权启动系统程序，且禁止操作 SpanScreen 安全确认窗口。");
        }

        void RunAtomicGuiAction(string op, POINT? screenPt, bool checkForeground, Action sendAction)
        {
            // P1-08: 确认计数检查、暂停态检查、目标窗口安全检查与 SendInput 放在同一把原子门内，彻底消除 TOCTOU 窗口！
            lock (guiConfirmLock)
            {
                if (perms.Paused)
                    throw new PeerToolException("ERR_PAUSED", "B 端已暂停 AI 操作（等待用户恢复）", "请等待对端用户恢复后再继续。");
                EnsureNotConfirming(op);
                if (screenPt.HasValue)
                    EnsureGuiTargetAllowed(WindowFromPoint(screenPt.Value), op);
                if (checkForeground)
                    EnsureGuiTargetAllowed(GetForegroundWindow(), op);
                sendAction();
            }
        }

        string DoMouse(Dictionary<string, object> args)
        {
            string action = MiniJson.GetString(args, "action", "click").ToLowerInvariant();
            int x = MiniJson.GetInt(args, "x", 0);
            int y = MiniJson.GetInt(args, "y", 0);
            int delta = MiniJson.GetInt(args, "delta", 0);

            Rectangle vs = SystemInformation.VirtualScreen;
            x = Math.Max(vs.Left, Math.Min(vs.Right - 1, x));
            y = Math.Max(vs.Top, Math.Min(vs.Bottom - 1, y));

            POINT pt; pt.X = x; pt.Y = y;
            RunAtomicGuiAction("mouse:" + action, pt, false, delegate { injector.MoveAbsolute(x, y); });
            Thread.Sleep(25);
            if (action == "move") { }
            else if (action == "click" || action == "left_click")
            {
                RunAtomicGuiAction("mouse:click", pt, false, delegate { injector.MouseButton(1, true); });
                Thread.Sleep(25);
                injector.MouseButton(1, false);
            }
            else if (action == "double_click")
            {
                RunAtomicGuiAction("mouse:double_click", pt, false, delegate { injector.MouseButton(1, true); });
                Thread.Sleep(20);
                injector.MouseButton(1, false);
                Thread.Sleep(50);
                RunAtomicGuiAction("mouse:double_click", pt, false, delegate { injector.MouseButton(1, true); });
                Thread.Sleep(20);
                injector.MouseButton(1, false);
            }
            else if (action == "right_click")
            {
                RunAtomicGuiAction("mouse:right_click", pt, false, delegate { injector.MouseButton(2, true); });
                Thread.Sleep(25);
                injector.MouseButton(2, false);
            }
            else if (action == "wheel")
            {
                RunAtomicGuiAction("mouse:wheel", pt, false, delegate { injector.MouseWheel(delta != 0 ? delta : -120, false); });
            }
            else if (action == "drag")
            {
                int toX = Math.Max(vs.Left, Math.Min(vs.Right - 1, MiniJson.GetInt(args, "toX", x)));
                int toY = Math.Max(vs.Top, Math.Min(vs.Bottom - 1, MiniJson.GetInt(args, "toY", y)));
                POINT pt2; pt2.X = toX; pt2.Y = toY;
                RunAtomicGuiAction("mouse:drag", pt, false, delegate
                {
                    EnsureGuiTargetAllowed(WindowFromPoint(pt2), "mouse:drag_to");
                    injector.MouseButton(1, true);
                });
                try
                {
                    Thread.Sleep(40);
                    RunAtomicGuiAction("mouse:drag_move", pt2, false, delegate { injector.MoveAbsolute(toX, toY); });
                    Thread.Sleep(40);
                }
                finally
                {
                    injector.MouseButton(1, false);
                }
            }
            else
            {
                throw new ArgumentException("不支持的鼠标动作: " + action);
            }

            Dictionary<string, object> res = new Dictionary<string, object>();
            res["action"] = action; res["x"] = x; res["y"] = y;
            return MiniJson.Serialize(res);
        }

        string DoKeyboard(Dictionary<string, object> args)
        {
            string text = MiniJson.GetString(args, "text", "");
            string hotkey = MiniJson.GetString(args, "hotkey", "");
            if (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(hotkey))
                throw new ArgumentException("需提供 text 或 hotkey 参数");
            if (!string.IsNullOrEmpty(text))
            {
                RunAtomicGuiAction("keyboard:text", null, true, delegate { injector.UnicodeText(text); });
            }
            if (!string.IsNullOrEmpty(hotkey))
            {
                SendHotkeyString(hotkey);
            }

            Dictionary<string, object> res = new Dictionary<string, object>();
            res["ok"] = true;
            return MiniJson.Serialize(res);
        }

        void SendHotkeyString(string combo)
        {
            string[] parts = combo.Split('+');
            List<ushort> vks = new List<ushort>();
            bool hasWin = false, hasCtrl = false, hasAlt = false, hasShift = false, hasEsc = false, hasF4 = false, hasTab = false;
            for (int i = 0; i < parts.Length; i++)
            {
                ushort vk = ParseKeyName(parts[i].Trim());
                if (vk != 0)
                {
                    vks.Add(vk);
                    if (vk == 0x5B || vk == 0x5C) hasWin = true;
                    else if (vk == 0x11) hasCtrl = true;
                    else if (vk == 0x12) hasAlt = true;
                    else if (vk == 0x10) hasShift = true;
                    else if (vk == 0x1B) hasEsc = true;
                    else if (vk == 0x73) hasF4 = true;
                    else if (vk == 0x09) hasTab = true;
                }
            }
            if (vks.Count == 0) throw new ArgumentException("无法识别快捷键: " + combo);

            // CA-03 / P1-09: 阻止安全模式下通过 Win+R / Ctrl+Esc / Ctrl+Shift+Esc / Alt+F4 / Alt+Tab / Alt+Esc 绕过 AllowExec=false
            bool isSystemEscape = hasWin
                || (hasCtrl && hasEsc)
                || (hasCtrl && hasShift && hasEsc)
                || (hasAlt && hasF4)
                || (hasAlt && hasTab)
                || (hasAlt && hasEsc);
            if (isSystemEscape)
            {
                if (!perms.AllowExec)
                    throw new UnauthorizedAccessException("安全模式下禁止发送系统级快捷键（如 Win/Ctrl+Esc/Ctrl+Shift+Esc/Alt+Tab/Alt+F4）：" + combo);
                EnsureConfirmed("向本机发送系统级快捷键：" + combo);
            }

            int pressed = 0;
            try
            {
                for (int i = 0; i < vks.Count; i++)
                {
                    ushort vk = vks[i];
                    RunAtomicGuiAction("keyboard:hotkey", null, true, delegate
                    {
                        injector.Key(vk, 0, true, IsExtendedVk(vk));
                    });
                    pressed = i + 1;
                    Thread.Sleep(15);
                }
            }
            finally
            {
                for (int i = pressed - 1; i >= 0; i--)
                {
                    injector.Key(vks[i], 0, false, IsExtendedVk(vks[i]));
                    Thread.Sleep(15);
                }
            }
        }

        static bool IsExtendedVk(ushort vk)
        {
            return vk == 0x5B || vk == 0x5C || vk == 0x2E || vk == 0x24 || vk == 0x23 ||
                   vk == 0x21 || vk == 0x22 || (vk >= 0x25 && vk <= 0x28);
        }

        static ushort ParseKeyName(string k)
        {
            string u = k.ToUpperInvariant();
            switch (u)
            {
                case "CTRL": case "CONTROL": return 0x11;
                case "ALT": return 0x12;
                case "SHIFT": return 0x10;
                case "WIN": case "LWIN": return 0x5B;
                case "RWIN": return 0x5C;
                case "ENTER": case "RETURN": return 0x0D;
                case "TAB": return 0x09;
                case "ESC": case "ESCAPE": return 0x1B;
                case "BACK": case "BACKSPACE": return 0x08;
                case "SPACE": return 0x20;
                case "DEL": case "DELETE": return 0x2E;
                case "HOME": return 0x24;
                case "END": return 0x23;
                case "PGUP": case "PAGEUP": return 0x21;
                case "PGDN": case "PAGEDOWN": return 0x22;
                case "LEFT": return 0x25;
                case "UP": return 0x26;
                case "RIGHT": return 0x27;
                case "DOWN": return 0x28;
            }
            if (u.Length == 1 && ((u[0] >= 'A' && u[0] <= 'Z') || (u[0] >= '0' && u[0] <= '9')))
                return (ushort)u[0];
            if (u.StartsWith("F", StringComparison.Ordinal) && u.Length <= 3)
            {
                int fn;
                if (int.TryParse(u.Substring(1), out fn) && fn >= 1 && fn <= 24)
                    return (ushort)(0x6F + fn);
            }
            return 0;
        }

        string DoLaunch(Dictionary<string, object> args)
        {
            string target = MiniJson.GetString(args, "path", "");
            if (string.IsNullOrEmpty(target)) throw new ArgumentException("缺少 path");

            string fileName = Path.GetFileName(target.TrimEnd('.', ' '));
            if (!string.IsNullOrEmpty(fileName) && BlockedInterpreters.Contains(fileName))
                throw new UnauthorizedAccessException("出于企业安全规范（防 EDR 拦截），禁止启动脚本解释器或系统工具");

            // 优先按工作目录内安全文档/文件夹打开（严禁脚本与可执行后缀，防止 CA-03 绕过）
            string safeDoc, err;
            if (SandboxPathGuard.ResolveSafePath(perms.WorkDir, target, out safeDoc, out err) &&
                (File.Exists(safeDoc) || Directory.Exists(safeDoc)))
            {
                if (File.Exists(safeDoc) && IsDangerousExtension(safeDoc))
                    throw new UnauthorizedAccessException("禁止在协作目录内直接执行脚本或可执行文件：" + Path.GetFileName(safeDoc));
                EnsureConfirmed("打开协作目录中的文件/文件夹：\r\n" + safeDoc);
                bool opened = Directory.Exists(safeDoc)
                    ? ShellLauncher.OpenFolder(safeDoc)
                    : ShellLauncher.OpenFile(safeDoc);
                if (!opened) throw new Exception("打开失败");
                Dictionary<string, object> r1 = new Dictionary<string, object>();
                r1["opened"] = safeDoc;
                return MiniJson.Serialize(r1);
            }

            // P2-44: 先将 / 统一替换为 \ 拦截一切混合斜杠 UNC（/\、\/、\\、//、\\?\、\\.\），
            // 严禁在规范化检查前调用 File.Exists 触发 SMB 连接泄露 NTLMv2！
            string normTarget = target.Trim().Replace('/', '\\');
            if (normTarget.StartsWith("\\\\", StringComparison.Ordinal))
                throw new UnauthorizedAccessException("禁止访问网络 UNC 或设备路径");

            string fullTarget = null;
            try
            {
                if (Path.IsPathRooted(normTarget))
                    fullTarget = Path.GetFullPath(normTarget);
            }
            catch (Exception) { fullTarget = null; }

            if (!string.IsNullOrEmpty(fullTarget) &&
                !fullTarget.StartsWith("\\\\", StringComparison.Ordinal) &&
                fullTarget.Length >= 3 && char.IsLetter(fullTarget[0]) && fullTarget[1] == ':' && fullTarget[2] == '\\' &&
                fullTarget.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                string realName = Path.GetFileName(fullTarget.TrimEnd('.', ' '));
                if (!string.IsNullOrEmpty(realName) &&
                    (BlockedInterpreters.Contains(realName) ||
                     string.Equals(realName, "explorer.exe", StringComparison.OrdinalIgnoreCase)))
                    throw new UnauthorizedAccessException("出于企业安全规范（防 EDR 拦截与壳逃逸），禁止直接启动脚本解释器或系统外壳程序");
                if (File.Exists(fullTarget))
                {
                    EnsureConfirmed("启动本地应用程序：\r\n" + fullTarget);
                    EnsureNotPaused();
                    if (!ShellLauncher.OpenFile(fullTarget)) throw new Exception("启动程序失败");
                    Dictionary<string, object> r2 = new Dictionary<string, object>();
                    r2["launched"] = fullTarget;
                    return MiniJson.Serialize(r2);
                }
            }

            throw new UnauthorizedAccessException("仅允许打开协作目录内安全文档或已存在的本地 .exe 程序");
        }

        void Notify(string msg)
        {
            Action<string> cb = onActivityNotice;
            if (cb != null) { try { cb(msg); } catch (Exception) { } }
        }

        static string MakeError(string code, string msg, string hint)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["errorCode"] = string.IsNullOrEmpty(code) ? "ERR_EXEC_FAILED" : code;
            d["error"] = msg ?? "执行失败";
            if (!string.IsNullOrEmpty(hint)) d["hint"] = hint;
            return MiniJson.Serialize(d);
        }

        const uint GA_ROOT = 2;

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X; public int Y; }

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        static extern IntPtr WindowFromPoint(POINT pt);

        [DllImport("user32.dll")]
        static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr hwnd, StringBuilder lpClassName, int nMaxCount);
    }
}
