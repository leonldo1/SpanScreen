using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace NewLanVnc.AppShare
{
    /// <summary>
    /// 内置零侵入对端协作 CLI（SpanScreen.exe --peer &lt;子命令&gt;）：
    /// 借鉴 LanHands 单文件自包含理念，全部工具与参数文档内置于 SpanScreen.exe 自身，
    /// 不向任何第三方 AI 软件写入 mcp.json 或静态 SKILL.md；任意具备终端/命令行能力的 AI
    /// （WorkBuddy / CodeBuddy / TRAE / Cursor / Claude Code / Codex 等）粘贴提示词即可直接调用，
    /// 复用本机 127.0.0.1:16099 + DPAPI 加密令牌，与对端 B 共用同一套沙箱守卫与高危确认门禁。
    /// </summary>
    internal static class AppSharePeerCli
    {
        const long MaxUploadBytes = 10 * 1024 * 1024;
        const int DownloadChunkBytes = 1024 * 1024;

        /// <summary>主程序入口调用：args[0] 为 "--peer"，后续为子命令及参数。</summary>
        public static int Run(string[] fullArgs)
        {
            List<string> rest = new List<string>();
            if (fullArgs != null)
            {
                for (int i = 1; i < fullArgs.Length; i++) rest.Add(fullArgs[i]);
            }

            int port = AppShareProtocol.DefaultMcpPort;
            List<string> cmdArgs = new List<string>();
            for (int i = 0; i < rest.Count; i++)
            {
                if ((rest[i] == "--port" || rest[i] == "-p") && i + 1 < rest.Count)
                {
                    int parsed;
                    if (int.TryParse(rest[i + 1], out parsed) && parsed > 0 && parsed <= 65535)
                        port = parsed;
                    i++;
                    continue;
                }
                cmdArgs.Add(rest[i]);
            }

            Encoding utf8 = new UTF8Encoding(false);
            using (Stream rawOut = Console.OpenStandardOutput())
            using (StreamWriter sw = new StreamWriter(rawOut, utf8))
            {
                sw.AutoFlush = true;
                int capturedPort = port;
                return Execute(cmdArgs.ToArray(), sw, delegate(string jsonReq)
                {
                    return AppShareMcpStdioBridge.TryForwardLoopback(capturedPort, jsonReq, null);
                });
            }
        }

        /// <summary>可注入 RPC 转发器的纯执行入口（同时供 CLI 进程与单机自动化自检复用）。</summary>
        internal static int Execute(string[] args, TextWriter output, Func<string, string> rpcForwarder)
        {
            try
            {
                if (args == null || args.Length == 0)
                {
                    WriteJson(output, BuildHelpResult(null));
                    return 0;
                }

                string sub = (args[0] ?? "").Trim().ToLowerInvariant();
                string[] subArgs = SliceArgs(args, 1);

                switch (sub)
                {
                    case "help":
                    case "-h":
                    case "--help":
                        WriteJson(output, BuildHelpResult(subArgs.Length > 0 ? subArgs[0] : null));
                        return 0;

                    case "tools":
                        return CmdTools(output, rpcForwarder);

                    case "status":
                        return CmdSimpleTool("spanscreen_peer_status", new Dictionary<string, object>(), output, rpcForwarder);

                    case "fs-list":
                    case "list":
                    case "ls":
                        return CmdFsList(subArgs, output, rpcForwarder);

                    case "fs-stat":
                    case "stat":
                        return CmdSinglePathTool("spanscreen_peer_fs_stat", subArgs, output, rpcForwarder);

                    case "fs-read":
                    case "read":
                        return CmdFsRead(subArgs, output, rpcForwarder);

                    case "fs-write":
                    case "write":
                        return CmdFsWrite(subArgs, output, rpcForwarder);

                    case "fs-mkdir":
                    case "mkdir":
                        return CmdSinglePathTool("spanscreen_peer_fs_mkdir", subArgs, output, rpcForwarder);

                    case "fs-move":
                    case "move":
                    case "mv":
                        return CmdFsMove(subArgs, output, rpcForwarder);

                    case "fs-delete":
                    case "delete":
                    case "rm":
                        return CmdSinglePathTool("spanscreen_peer_fs_delete", subArgs, output, rpcForwarder);

                    case "upload":
                        return CmdUpload(subArgs, output, rpcForwarder);

                    case "download":
                        return CmdDownload(subArgs, output, rpcForwarder);

                    case "screenshot":
                        return CmdScreenshot(subArgs, output, rpcForwarder);

                    case "list-windows":
                    case "windows":
                        return CmdSimpleTool("spanscreen_peer_list_windows", new Dictionary<string, object>(), output, rpcForwarder);

                    case "ui-tree":
                        return CmdUiTree(subArgs, output, rpcForwarder);

                    case "focus-window":
                        return CmdFocusWindow(subArgs, output, rpcForwarder);

                    case "mouse":
                        return CmdMouse(subArgs, output, rpcForwarder);

                    case "keyboard":
                        return CmdKeyboard(subArgs, output, rpcForwarder);

                    case "launch":
                        return CmdSinglePathTool("spanscreen_peer_launch", subArgs, output, rpcForwarder);

                    case "call":
                        return CmdRawCall(subArgs, output, rpcForwarder);

                    default:
                        WriteError(output, "ERR_UNKNOWN_COMMAND", "未知子命令: " + sub,
                            "运行 `--peer help` 查看全部子命令，或 `--peer tools` 查看当前会话已授权工具。");
                        return 1;
                }
            }
            catch (Exception e)
            {
                WriteError(output, "ERR_CLI_EXCEPTION", e.Message, "运行 `--peer help` 查看用法。");
                return 1;
            }
        }

        // ------------------------------------------------------------------
        // 自描述帮助与动态工具查询
        // ------------------------------------------------------------------
        static Dictionary<string, object> BuildHelpResult(string topic)
        {
            Dictionary<string, object> res = new Dictionary<string, object>();
            res["ok"] = true;
            res["usage"] = "SpanScreen.exe --peer <子命令> [参数...]";
            res["exitCodeRule"] = "成功退出码 0（ok=true）；任何失败均返回非零退出码 1，stdout 输出单行合法 JSON（ok=false，含 errorCode/error/hint）。";

            List<object> cmds = new List<object>();
            AddHelpItem(cmds, "status", "查询当前共享会话状态、对端主机名、授权工作目录及权限开关", "--peer status");
            AddHelpItem(cmds, "tools", "实时列出当前共享会话已授权的全部工具（含 upload/download 正式 Schema 与示例）", "--peer tools");
            AddHelpItem(cmds, "fs-list", "列出对端工作目录内的文件与子文件夹（ISO 8601 时间，别名 list / ls）", "--peer fs-list [相对路径] [--recursive] [--max 200]");
            AddHelpItem(cmds, "fs-stat", "查询对端单个文件/目录的存在性、大小、修改时间与 SHA-256（别名 stat）", "--peer fs-stat <路径>");
            AddHelpItem(cmds, "fs-read", "读取对端工作目录内文件内容（别名 read）", "--peer fs-read <路径> [--offset 0] [--max-bytes 131072] [--base64]");
            AddHelpItem(cmds, "fs-write", "创建或写入对端纯文本/小文件（大文档推荐 upload；别名 write）", "--peer fs-write <路径> (--content \"文本\" | --content-file <本机文件> | --stdin) [--on-conflict confirm|rename|fail] [--base64] [--append]");
            AddHelpItem(cmds, "fs-mkdir", "在对端工作目录内创建子目录（别名 mkdir）", "--peer fs-mkdir <目录路径>");
            AddHelpItem(cmds, "fs-move", "在对端工作目录内移动或重命名（别名 move / mv）", "--peer fs-move <源路径> <目标路径>");
            AddHelpItem(cmds, "fs-delete", "删除对端工作目录内单个文件，高危需对端确认（别名 delete / rm）", "--peer fs-delete <文件路径>");
            AddHelpItem(cmds, "upload", "把本机生成的文件（如 .docx/.pptx/.pdf，上限 10MB）直接上传到对端授权工作目录并返回对端 sha256", "--peer upload <本机文件路径> <对端相对路径> [--on-conflict confirm|rename|fail]");
            AddHelpItem(cmds, "download", "把对端工作目录内文件下载到本机路径（默认不静默覆盖，需 --overwrite）", "--peer download <对端文件路径> <本机保存路径> [--overwrite]");
            AddHelpItem(cmds, "screenshot", "截取对端屏幕或指定窗口并自动保存为本地 PNG 图片文件", "--peer screenshot [--hwnd <句柄>] [--max-width 1280] [--out <本地.png>]");
            AddHelpItem(cmds, "list-windows", "列出对端可见窗口的句柄、标题、进程名与位置（别名 windows）", "--peer list-windows");
            AddHelpItem(cmds, "ui-tree", "获取对端前台或指定窗口的 Windows UI Automation 控件树", "--peer ui-tree [--hwnd <句柄>] [--max-depth 4] [--max-nodes 100]");
            AddHelpItem(cmds, "focus-window", "将对端指定句柄窗口置顶并激活", "--peer focus-window <句柄>");
            AddHelpItem(cmds, "mouse", "在对端执行鼠标操作（click/double_click/right_click/move/drag/wheel）", "--peer mouse <动作> <x> <y> [--to-x N --to-y N] [--delta N]");
            AddHelpItem(cmds, "keyboard", "向对端前台窗口输入文本或组合快捷键", "--peer keyboard [--text \"你好\"] [--hotkey \"Ctrl+S\"]");
            AddHelpItem(cmds, "launch", "在对端打开工作目录内文档或已存在的本地程序（仅 AllowExec=true 且需确认）", "--peer launch <路径>");
            AddHelpItem(cmds, "call", "按工具名和 JSON 参数直通调用任意 spanscreen_peer_* 工具", "--peer call <toolName> '{\"key\":\"val\"}' | --args-file <json文件> | --stdin");

            if (!string.IsNullOrEmpty(topic))
            {
                string t = topic.Trim().ToLowerInvariant();
                List<object> filtered = new List<object>();
                for (int i = 0; i < cmds.Count; i++)
                {
                    Dictionary<string, object> item = (Dictionary<string, object>)cmds[i];
                    if (string.Equals(MiniJson.GetString(item, "command"), t, StringComparison.OrdinalIgnoreCase))
                        filtered.Add(item);
                }
                if (filtered.Count > 0) cmds = filtered;
            }
            res["commands"] = cmds;
            return res;
        }

        static void AddHelpItem(List<object> list, string cmd, string desc, string example)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["command"] = cmd;
            d["description"] = desc;
            d["example"] = example;
            list.Add(d);
        }

        static int CmdTools(TextWriter output, Func<string, string> rpcForwarder)
        {
            string resp = SendRpc(rpcForwarder, "tools/list", new Dictionary<string, object>());
            if (resp == null)
            {
                WriteError(output, "ERR_NOT_CONNECTED", "未检测到正在运行的 SpanScreen 应用共享宿主服务（127.0.0.1:16099 无响应）。",
                    "请确认本机 SpanScreen 协助服务已启动，且同事已连接「应用共享」。");
                return 1;
            }
            Dictionary<string, object> root = MiniJson.ParseObject(resp);
            Dictionary<string, object> result = MiniJson.GetObject(root, "result");
            List<object> tools = result != null ? result["tools"] as List<object> : null;
            if (tools == null)
            {
                WriteError(output, "ERR_RPC_INVALID", "获取工具清单失败: " + resp, null);
                return 1;
            }

            List<object> mapped = new List<object>();
            bool hasFsWrite = false;
            bool hasFsRead = false;
            for (int i = 0; i < tools.Count; i++)
            {
                Dictionary<string, object> td = tools[i] as Dictionary<string, object>;
                if (td == null) continue;
                string name = MiniJson.GetString(td, "name", "");
                if (name == "spanscreen_peer_fs_write") hasFsWrite = true;
                if (name == "spanscreen_peer_fs_read") hasFsRead = true;
                Dictionary<string, object> item = new Dictionary<string, object>();
                item["tool"] = name;
                item["cli"] = MapToolToCliHint(name);
                item["description"] = MiniJson.GetString(td, "description", "");
                if (td.ContainsKey("inputSchema")) item["inputSchema"] = td["inputSchema"];
                mapped.Add(item);
            }

            // 将 upload / download 作为带完整 inputSchema 的正式 CLI 工具一并暴露，消除工具清单不对称
            if (hasFsWrite)
            {
                mapped.Add(BuildCliTransferToolDef(
                    "spanscreen_peer_upload",
                    "--peer upload <localPath> [remotePath] [--on-conflict confirm|rename|fail]",
                    "将本机生成的二进制或大文件（如 .docx/.pptx/.pdf，上限 10MB）直接上传到对端授权工作目录，并返回对端落盘后实算的 sha256（无需再 download 校验）。",
                    new string[][] {
                        new string[] { "localPath", "string", "宿主机本地源文件路径（位置参数 1 或 --local）" },
                        new string[] { "remotePath", "string", "对端目标路径（相对工作目录或工作目录内绝对路径；省略时默认取源文件名，位置参数 2 或 --remote）" },
                        new string[] { "onConflict", "string", "重名策略（--on-conflict）：confirm（默认，已有文件触发对端确认弹窗；对端勾选本会话允许覆盖后不再重复打扰）/ rename（自动编号另存为 名称 (1).ext，免弹窗）/ fail（已有则报 ERR_FILE_EXISTS）" }
                    },
                    new string[] { "localPath" }));
            }
            if (hasFsRead)
            {
                mapped.Add(BuildCliTransferToolDef(
                    "spanscreen_peer_download",
                    "--peer download <remotePath> <localPath> [--overwrite]",
                    "将对端授权工作目录内的文件分块拉取到宿主机本地路径，并校验完整性返回 sha256（默认防覆盖本机已有文件，需显式 --overwrite）。",
                    new string[][] {
                        new string[] { "remotePath", "string", "对端文件路径（相对工作目录或工作目录内绝对路径，位置参数 1 或 --remote）" },
                        new string[] { "localPath", "string", "宿主机保存路径（位置参数 2 或 --local / --out）" },
                        new string[] { "overwrite", "boolean", "若本机目标路径已存在是否允许覆盖（--overwrite），默认 false" }
                    },
                    new string[] { "remotePath", "localPath" }));
            }

            Dictionary<string, object> outObj = new Dictionary<string, object>();
            outObj["ok"] = true;
            outObj["count"] = mapped.Count;
            outObj["exitCodeRule"] = "成功退出码 0（ok=true）；失败返回退出码 1（stdout 仍为单行合法 JSON，含 ok=false、errorCode、error、hint）。";
            outObj["tools"] = mapped;
            outObj["examples"] = new object[] {
                "SpanScreen.exe --peer status",
                "SpanScreen.exe --peer upload \"C:\\Temp\\report.docx\" \"report.docx\" --on-conflict rename",
                "SpanScreen.exe --peer fs-stat \"report.docx\""
            };
            WriteJson(output, outObj);
            return 0;
        }

        static Dictionary<string, object> BuildCliTransferToolDef(string name, string cliUsage, string desc, string[][] props, string[] required)
        {
            Dictionary<string, object> pMap = new Dictionary<string, object>();
            for (int i = 0; i < props.Length; i++)
            {
                Dictionary<string, object> f = new Dictionary<string, object>();
                f["type"] = props[i][1];
                f["description"] = props[i][2];
                pMap[props[i][0]] = f;
            }
            Dictionary<string, object> schema = new Dictionary<string, object>();
            schema["type"] = "object";
            schema["properties"] = pMap;
            if (required != null && required.Length > 0) schema["required"] = required;

            Dictionary<string, object> item = new Dictionary<string, object>();
            item["tool"] = name;
            item["cli"] = cliUsage;
            item["cliOnly"] = true;
            item["description"] = desc;
            item["inputSchema"] = schema;
            return item;
        }

        static string MapToolToCliHint(string toolName)
        {
            switch (toolName)
            {
                case "spanscreen_peer_status": return "--peer status";
                case "spanscreen_peer_fs_list": return "--peer fs-list [path] [--recursive] [--max N]";
                case "spanscreen_peer_fs_stat": return "--peer fs-stat <path>";
                case "spanscreen_peer_fs_read": return "--peer fs-read <path> [--offset N] [--max-bytes N] [--base64]";
                case "spanscreen_peer_fs_write": return "--peer fs-write <path> (--content ... | --content-file ... | --stdin) [--on-conflict confirm|rename|fail] [--base64] [--append]；大文档推荐 --peer upload";
                case "spanscreen_peer_fs_mkdir": return "--peer fs-mkdir <path>";
                case "spanscreen_peer_fs_move": return "--peer fs-move <source> <destination>";
                case "spanscreen_peer_fs_delete": return "--peer fs-delete <path>";
                case "spanscreen_peer_screenshot": return "--peer screenshot [--hwnd N] [--max-width 1280] [--out <本地.png>]";
                case "spanscreen_peer_list_windows": return "--peer list-windows";
                case "spanscreen_peer_ui_tree": return "--peer ui-tree [--hwnd N] [--max-depth 4] [--max-nodes 100]";
                case "spanscreen_peer_focus_window": return "--peer focus-window <hwnd>";
                case "spanscreen_peer_mouse": return "--peer mouse <action> <x> <y> [--to-x N --to-y N] [--delta N]";
                case "spanscreen_peer_keyboard": return "--peer keyboard [--text ...] [--hotkey ...]";
                case "spanscreen_peer_launch": return "--peer launch <path>";
                default: return "--peer call " + toolName + " '{...}'";
            }
        }

        // ------------------------------------------------------------------
        // 文件操作子命令
        // ------------------------------------------------------------------
        static int CmdFsList(string[] args, TextWriter output, Func<string, string> rpcForwarder)
        {
            Dictionary<string, object> p = new Dictionary<string, object>();
            List<string> pos = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--recursive" || a == "-r") p["recursive"] = true;
                else if ((a == "--max" || a == "--max-entries") && i + 1 < args.Length)
                {
                    int n;
                    if (int.TryParse(args[++i], out n)) p["maxEntries"] = n;
                }
                else if (a == "--path" && i + 1 < args.Length) p["path"] = args[++i];
                else if (a.StartsWith("-", StringComparison.Ordinal))
                {
                    WriteError(output, "未知参数: " + a, "用法: --peer fs-list [路径] [--recursive] [--max 200]");
                    return 1;
                }
                else pos.Add(a);
            }
            if (!p.ContainsKey("path") && pos.Count > 0) p["path"] = pos[0];
            return CmdSimpleTool("spanscreen_peer_fs_list", p, output, rpcForwarder);
        }

        static int CmdFsRead(string[] args, TextWriter output, Func<string, string> rpcForwarder)
        {
            Dictionary<string, object> p = new Dictionary<string, object>();
            List<string> pos = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--base64") p["encoding"] = "base64";
                else if (a == "--encoding" && i + 1 < args.Length) p["encoding"] = args[++i];
                else if (a == "--offset" && i + 1 < args.Length)
                {
                    long v; if (long.TryParse(args[++i], out v)) p["offset"] = v;
                }
                else if ((a == "--max-bytes" || a == "--max") && i + 1 < args.Length)
                {
                    int v; if (int.TryParse(args[++i], out v)) p["maxBytes"] = v;
                }
                else if (a == "--path" && i + 1 < args.Length) p["path"] = args[++i];
                else if (a.StartsWith("-", StringComparison.Ordinal))
                {
                    WriteError(output, "未知参数: " + a, "用法: --peer fs-read <路径> [--offset 0] [--max-bytes 131072] [--base64]");
                    return 1;
                }
                else pos.Add(a);
            }
            if (!p.ContainsKey("path") && pos.Count > 0) p["path"] = pos[0];
            if (string.IsNullOrEmpty(MiniJson.GetString(p, "path")))
            {
                WriteError(output, "缺少文件路径", "用法: --peer fs-read <路径>");
                return 1;
            }
            return CmdSimpleTool("spanscreen_peer_fs_read", p, output, rpcForwarder);
        }

        static int CmdFsWrite(string[] args, TextWriter output, Func<string, string> rpcForwarder)
        {
            Dictionary<string, object> p = new Dictionary<string, object>();
            List<string> pos = new List<string>();
            string contentFile = null;
            bool readStdin = false;
            bool hasContent = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--append") p["append"] = true;
                else if (a == "--base64") p["encoding"] = "base64";
                else if (a == "--encoding" && i + 1 < args.Length) p["encoding"] = args[++i];
                else if (a == "--on-conflict" && i + 1 < args.Length) p["onConflict"] = args[++i];
                else if (a == "--rename") p["onConflict"] = "rename";
                else if (a == "--path" && i + 1 < args.Length) p["path"] = args[++i];
                else if (a == "--content" && i + 1 < args.Length) { p["content"] = args[++i]; hasContent = true; }
                else if (a == "--content-file" && i + 1 < args.Length) contentFile = args[++i];
                else if (a == "--stdin") readStdin = true;
                else if (a.StartsWith("-", StringComparison.Ordinal))
                {
                    WriteError(output, "ERR_INVALID_ARGS", "未知参数: " + a, "用法: --peer fs-write <路径> (--content \"...\" | --content-file <本机文件> | --stdin) [--on-conflict confirm|rename|fail] [--base64] [--append]");
                    return 1;
                }
                else pos.Add(a);
            }
            if (!p.ContainsKey("path") && pos.Count > 0) p["path"] = pos[0];
            if (!hasContent && contentFile == null && !readStdin && pos.Count > 1)
            {
                p["content"] = pos[1];
                hasContent = true;
            }

            if (string.IsNullOrEmpty(MiniJson.GetString(p, "path")))
            {
                WriteError(output, "缺少目标文件路径", "用法: --peer fs-write <路径> --content \"...\"");
                return 1;
            }

            if (!string.IsNullOrEmpty(contentFile))
            {
                if (!File.Exists(contentFile))
                {
                    WriteError(output, "本机内容文件不存在: " + contentFile, null);
                    return 1;
                }
                if (string.Equals(MiniJson.GetString(p, "encoding"), "base64", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] raw = File.ReadAllBytes(contentFile);
                    if (raw.Length > MaxUploadBytes)
                    {
                        WriteError(output, "文件超过单次 10MB 传输上限", null);
                        return 1;
                    }
                    p["content"] = Convert.ToBase64String(raw);
                }
                else
                {
                    p["content"] = File.ReadAllText(contentFile, Encoding.UTF8);
                }
                hasContent = true;
            }
            else if (readStdin)
            {
                using (StreamReader sr = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8))
                    p["content"] = sr.ReadToEnd();
                hasContent = true;
            }

            if (!hasContent)
            {
                WriteError(output, "缺少写入内容（请传 --content / --content-file / --stdin）", null);
                return 1;
            }
            return CmdSimpleTool("spanscreen_peer_fs_write", p, output, rpcForwarder);
        }

        static int CmdSinglePathTool(string toolName, string[] args, TextWriter output, Func<string, string> rpcForwarder)
        {
            string path = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--path" && i + 1 < args.Length) path = args[++i];
                else if (!args[i].StartsWith("-", StringComparison.Ordinal) && path == null) path = args[i];
            }
            if (string.IsNullOrEmpty(path))
            {
                WriteError(output, "缺少路径参数", "用法: " + MapToolToCliHint(toolName));
                return 1;
            }
            Dictionary<string, object> p = new Dictionary<string, object>();
            p["path"] = path;
            return CmdSimpleTool(toolName, p, output, rpcForwarder);
        }

        static int CmdFsMove(string[] args, TextWriter output, Func<string, string> rpcForwarder)
        {
            string src = null, dst = null;
            for (int i = 0; i < args.Length; i++)
            {
                if ((args[i] == "--source" || args[i] == "--src") && i + 1 < args.Length) src = args[++i];
                else if ((args[i] == "--destination" || args[i] == "--dst") && i + 1 < args.Length) dst = args[++i];
                else if (!args[i].StartsWith("-", StringComparison.Ordinal))
                {
                    if (src == null) src = args[i];
                    else if (dst == null) dst = args[i];
                }
            }
            if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(dst))
            {
                WriteError(output, "缺少源路径或目标路径", "用法: --peer fs-move <源路径> <目标路径>");
                return 1;
            }
            Dictionary<string, object> p = new Dictionary<string, object>();
            p["source"] = src;
            p["destination"] = dst;
            return CmdSimpleTool("spanscreen_peer_fs_move", p, output, rpcForwarder);
        }

        // ------------------------------------------------------------------
        // 跨机文件互传（AI 生成 Office/PDF 后直传对端工作目录）
        // ------------------------------------------------------------------
        static int CmdUpload(string[] args, TextWriter output, Func<string, string> rpcForwarder)
        {
            string localPath = null, remotePath = null;
            string onConflict = "confirm";
            for (int i = 0; i < args.Length; i++)
            {
                if ((args[i] == "--local" || args[i] == "--src") && i + 1 < args.Length) localPath = args[++i];
                else if ((args[i] == "--remote" || args[i] == "--dst") && i + 1 < args.Length) remotePath = args[++i];
                else if (args[i] == "--on-conflict" && i + 1 < args.Length) onConflict = args[++i];
                else if (args[i] == "--rename") onConflict = "rename";
                else if (args[i].StartsWith("-", StringComparison.Ordinal))
                {
                    WriteError(output, "ERR_INVALID_ARGS", "未知参数: " + args[i], "用法: --peer upload <本机文件路径> [对端相对路径] [--on-conflict confirm|rename|fail]");
                    return 1;
                }
                else
                {
                    if (localPath == null) localPath = args[i];
                    else if (remotePath == null) remotePath = args[i];
                }
            }

            if (string.IsNullOrEmpty(localPath))
            {
                WriteError(output, "ERR_INVALID_ARGS", "缺少本机源文件路径", "用法: --peer upload <本机文件路径> [对端相对路径] [--on-conflict confirm|rename|fail]");
                return 1;
            }
            if (!File.Exists(localPath))
            {
                WriteError(output, "ERR_LOCAL_NOT_FOUND", "本机文件不存在: " + localPath, null);
                return 1;
            }
            if (string.IsNullOrEmpty(remotePath))
                remotePath = Path.GetFileName(localPath);

            FileInfo fi = new FileInfo(localPath);
            if (fi.Length > MaxUploadBytes)
            {
                WriteError(output, "ERR_FILE_TOO_LARGE", string.Format("文件大小 {0} 字节超过单次上传上限（10MB）", fi.Length), null);
                return 1;
            }

            byte[] bytes = File.ReadAllBytes(localPath);
            string localSha = ComputeSha256Hex(bytes);

            Dictionary<string, object> toolArgs = new Dictionary<string, object>();
            toolArgs["path"] = remotePath;
            toolArgs["encoding"] = "base64";
            toolArgs["onConflict"] = onConflict;
            toolArgs["content"] = Convert.ToBase64String(bytes);

            bool ok;
            string payload;
            if (!CallTool(rpcForwarder, "spanscreen_peer_fs_write", toolArgs, out ok, out payload))
            {
                WriteError(output, "ERR_NOT_CONNECTED", payload, "请确认宿主机 SpanScreen 正在运行且处于应用共享会话中。");
                return 1;
            }
            if (!ok)
            {
                WriteToolError(output, payload);
                return 1;
            }

            // P2-40: 严禁把不可解析响应或缺省 sha256 回填成 localSha 谎报校验通过！
            Dictionary<string, object> remoteObj = MiniJson.ParseObject(payload);
            if (remoteObj == null)
            {
                WriteError(output, "ERR_RPC_INVALID", "对端返回了无法解析的上传响应", "请用 `--peer fs-stat` 核实远端文件状态。");
                return 1;
            }
            string remoteSha = MiniJson.GetString(remoteObj, "sha256", "");
            bool validRemoteSha = IsSha256Hex(remoteSha);
            string finalRemotePath = MiniJson.GetString(remoteObj, "path", remotePath);
            string renamedFrom = MiniJson.GetString(remoteObj, "renamedFrom", "");

            Dictionary<string, object> res = new Dictionary<string, object>();
            res["ok"] = true;
            res["path"] = finalRemotePath;
            res["localPath"] = Path.GetFullPath(localPath);
            res["bytes"] = bytes.Length;
            res["sha256"] = validRemoteSha ? remoteSha : "";
            res["localSha256"] = localSha;
            res["sha256Verified"] = validRemoteSha && string.Equals(localSha, remoteSha, StringComparison.OrdinalIgnoreCase);
            res["existed"] = MiniJson.GetBool(remoteObj, "existed", false);
            res["overwritten"] = MiniJson.GetBool(remoteObj, "overwritten", false);
            if (!string.IsNullOrEmpty(renamedFrom)) res["renamedFrom"] = renamedFrom;
            WriteJson(output, res);
            return 0;
        }

        static bool IsSha256Hex(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length != 64) return false;
            for (int i = 0; i < 64; i++)
            {
                char c = s[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return false;
            }
            return true;
        }

        static int CmdDownload(string[] args, TextWriter output, Func<string, string> rpcForwarder)
        {
            string remotePath = null, localPath = null;
            bool overwrite = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--overwrite" || args[i] == "-f") overwrite = true;
                else if ((args[i] == "--remote" || args[i] == "--src") && i + 1 < args.Length) remotePath = args[++i];
                else if ((args[i] == "--local" || args[i] == "--dst" || args[i] == "--out") && i + 1 < args.Length) localPath = args[++i];
                else if (args[i].StartsWith("-", StringComparison.Ordinal))
                {
                    WriteError(output, "未知参数: " + args[i], "用法: --peer download <对端文件路径> <本机保存路径> [--overwrite]");
                    return 1;
                }
                else
                {
                    if (remotePath == null) remotePath = args[i];
                    else if (localPath == null) localPath = args[i];
                }
            }

            if (string.IsNullOrEmpty(remotePath) || string.IsNullOrEmpty(localPath))
            {
                WriteError(output, "缺少对端文件路径或本机保存路径", "用法: --peer download <对端文件路径> <本机保存路径> [--overwrite]");
                return 1;
            }
            if (File.Exists(localPath) && !overwrite)
            {
                WriteError(output, "本机目标文件已存在（防误覆盖，如需覆盖请加 --overwrite）: " + localPath, null);
                return 1;
            }

            string dir = Path.GetDirectoryName(Path.GetFullPath(localPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            long offset = 0;
            long totalExpected = -1;
            using (MemoryStream ms = new MemoryStream())
            {
                while (true)
                {
                    Dictionary<string, object> toolArgs = new Dictionary<string, object>();
                    toolArgs["path"] = remotePath;
                    toolArgs["encoding"] = "base64";
                    toolArgs["offset"] = offset;
                    toolArgs["maxBytes"] = DownloadChunkBytes;

                    bool ok;
                    string payload;
                    if (!CallTool(rpcForwarder, "spanscreen_peer_fs_read", toolArgs, out ok, out payload))
                    {
                        WriteError(output, payload, null);
                        return 1;
                    }
                    if (!ok)
                    {
                        WriteToolError(output, payload);
                        return 1;
                    }

                    Dictionary<string, object> obj = MiniJson.ParseObject(payload);
                    if (obj == null)
                    {
                        WriteError(output, "解析对端返回失败", null);
                        return 1;
                    }
                    string b64 = MiniJson.GetString(obj, "content", "");
                    byte[] chunk = string.IsNullOrEmpty(b64) ? new byte[0] : Convert.FromBase64String(b64);
                    if (chunk.Length > 0) ms.Write(chunk, 0, chunk.Length);
                    offset += chunk.Length;
                    totalExpected = MiniJson.GetLong(obj, "totalBytes", offset);
                    bool truncated = MiniJson.GetBool(obj, "truncated", false);
                    if (!truncated || chunk.Length == 0 || offset >= totalExpected) break;
                    if (offset > MaxUploadBytes * 2)
                    {
                        WriteError(output, "下载文件超过 20MB 保护上限", null);
                        return 1;
                    }
                }

                byte[] all = ms.ToArray();
                string fullLocal = Path.GetFullPath(localPath);
                string tmp = fullLocal + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
                File.WriteAllBytes(tmp, all);
                try
                {
                    if (File.Exists(fullLocal))
                    {
                        bool replaced = false;
                        for (int attempt = 0; attempt < 4 && !replaced; attempt++)
                        {
                            try
                            {
                                File.Replace(tmp, fullLocal, null);
                                replaced = true;
                            }
                            catch (IOException)
                            {
                                if (attempt < 3) System.Threading.Thread.Sleep(45);
                            }
                            catch (UnauthorizedAccessException)
                            {
                                if (attempt < 3) System.Threading.Thread.Sleep(45);
                            }
                        }
                        if (!replaced)
                            File.Copy(tmp, fullLocal, true);
                    }
                    else
                    {
                        File.Move(tmp, fullLocal);
                    }
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }
                }

                Dictionary<string, object> res = new Dictionary<string, object>();
                res["ok"] = true;
                res["path"] = remotePath;
                res["localPath"] = fullLocal;
                res["bytes"] = all.Length;
                res["sha256"] = ComputeSha256Hex(all);
                WriteJson(output, res);
                return 0;
            }
        }

        // ------------------------------------------------------------------
        // 截屏与 GUI 子命令
        // ------------------------------------------------------------------
        static int CmdScreenshot(string[] args, TextWriter output, Func<string, string> rpcForwarder)
        {
            Dictionary<string, object> p = new Dictionary<string, object>();
            string outPath = null;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--hwnd" && i + 1 < args.Length)
                {
                    long v; if (long.TryParse(args[++i], out v)) p["hwnd"] = v;
                }
                else if (a == "--max-width" && i + 1 < args.Length)
                {
                    int v; if (int.TryParse(args[++i], out v)) p["maxWidth"] = v;
                }
                else if ((a == "--out" || a == "-o") && i + 1 < args.Length) outPath = args[++i];
                else if (a.StartsWith("-", StringComparison.Ordinal))
                {
                    WriteError(output, "未知参数: " + a, "用法: --peer screenshot [--hwnd N] [--max-width 1280] [--out <本地.png>]");
                    return 1;
                }
            }

            Dictionary<string, object> rpcPrm = new Dictionary<string, object>();
            rpcPrm["name"] = "spanscreen_peer_screenshot";
            rpcPrm["arguments"] = p;
            string resp = SendRpc(rpcForwarder, "tools/call", rpcPrm);
            if (resp == null)
            {
                WriteError(output, "未连接到本机 SpanScreen 应用共享服务", null);
                return 1;
            }
            Dictionary<string, object> root = MiniJson.ParseObject(resp);
            Dictionary<string, object> result = MiniJson.GetObject(root, "result");
            if (result == null)
            {
                WriteError(output, "截屏 RPC 异常: " + resp, null);
                return 1;
            }
            bool isErr = MiniJson.GetBool(result, "isError", false);
            List<object> content = result["content"] as List<object>;
            if (isErr || content == null)
            {
                string txt = ExtractFirstText(content);
                WriteToolError(output, string.IsNullOrEmpty(txt) ? resp : txt);
                return 1;
            }

            string imgB64 = null;
            string metaText = null;
            for (int i = 0; i < content.Count; i++)
            {
                Dictionary<string, object> blk = content[i] as Dictionary<string, object>;
                if (blk == null) continue;
                string tp = MiniJson.GetString(blk, "type", "");
                if (tp == "image") imgB64 = MiniJson.GetString(blk, "data", "");
                else if (tp == "text") metaText = MiniJson.GetString(blk, "text", "");
            }

            if (string.IsNullOrEmpty(imgB64))
            {
                WriteError(output, "未收到截屏图像数据: " + (metaText ?? ""), null);
                return 1;
            }

            if (string.IsNullOrEmpty(outPath))
            {
                string shotDir = Path.Combine(Path.GetTempPath(), "SpanScreenShots");
                Directory.CreateDirectory(shotDir);
                outPath = Path.Combine(shotDir, "peer_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".png");
            }
            else
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }

            byte[] png = Convert.FromBase64String(imgB64);
            string fullOut = Path.GetFullPath(outPath);
            File.WriteAllBytes(fullOut, png);

            Dictionary<string, object> outObj = new Dictionary<string, object>();
            outObj["ok"] = true;
            outObj["savedPath"] = fullOut;
            outObj["bytes"] = png.Length;
            Dictionary<string, object> metaObj = MiniJson.ParseObject(metaText);
            if (metaObj != null)
            {
                foreach (KeyValuePair<string, object> kv in metaObj)
                    if (!outObj.ContainsKey(kv.Key)) outObj[kv.Key] = kv.Value;
            }
            WriteJson(output, outObj);
            return 0;
        }

        static int CmdUiTree(string[] args, TextWriter output, Func<string, string> rpcForwarder)
        {
            Dictionary<string, object> p = new Dictionary<string, object>();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--hwnd" && i + 1 < args.Length) { long v; if (long.TryParse(args[++i], out v)) p["hwnd"] = v; }
                else if (a == "--max-depth" && i + 1 < args.Length) { int v; if (int.TryParse(args[++i], out v)) p["maxDepth"] = v; }
                else if (a == "--max-nodes" && i + 1 < args.Length) { int v; if (int.TryParse(args[++i], out v)) p["maxNodes"] = v; }
                else if (!a.StartsWith("-", StringComparison.Ordinal) && !p.ContainsKey("hwnd"))
                {
                    long v; if (long.TryParse(a, out v)) p["hwnd"] = v;
                }
            }
            return CmdSimpleTool("spanscreen_peer_ui_tree", p, output, rpcForwarder);
        }

        static int CmdFocusWindow(string[] args, TextWriter output, Func<string, string> rpcForwarder)
        {
            long hwnd = 0;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--hwnd" && i + 1 < args.Length) long.TryParse(args[++i], out hwnd);
                else if (!args[i].StartsWith("-", StringComparison.Ordinal) && hwnd == 0) long.TryParse(args[i], out hwnd);
            }
            if (hwnd == 0)
            {
                WriteError(output, "缺少有效的窗口句柄 hwnd", "用法: --peer focus-window <hwnd>");
                return 1;
            }
            Dictionary<string, object> p = new Dictionary<string, object>();
            p["hwnd"] = hwnd;
            return CmdSimpleTool("spanscreen_peer_focus_window", p, output, rpcForwarder);
        }

        static int CmdMouse(string[] args, TextWriter output, Func<string, string> rpcForwarder)
        {
            Dictionary<string, object> p = new Dictionary<string, object>();
            List<string> pos = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--action" && i + 1 < args.Length) p["action"] = args[++i];
                else if (a == "--x" && i + 1 < args.Length) { int v; if (int.TryParse(args[++i], out v)) p["x"] = v; }
                else if (a == "--y" && i + 1 < args.Length) { int v; if (int.TryParse(args[++i], out v)) p["y"] = v; }
                else if (a == "--to-x" && i + 1 < args.Length) { int v; if (int.TryParse(args[++i], out v)) p["toX"] = v; }
                else if (a == "--to-y" && i + 1 < args.Length) { int v; if (int.TryParse(args[++i], out v)) p["toY"] = v; }
                else if (a == "--delta" && i + 1 < args.Length) { int v; if (int.TryParse(args[++i], out v)) p["delta"] = v; }
                else if (!a.StartsWith("-", StringComparison.Ordinal)) pos.Add(a);
            }
            if (!p.ContainsKey("action") && pos.Count > 0) p["action"] = pos[0];
            if (!p.ContainsKey("x") && pos.Count > 1) { int v; if (int.TryParse(pos[1], out v)) p["x"] = v; }
            if (!p.ContainsKey("y") && pos.Count > 2) { int v; if (int.TryParse(pos[2], out v)) p["y"] = v; }
            if (string.IsNullOrEmpty(MiniJson.GetString(p, "action")) || !p.ContainsKey("x") || !p.ContainsKey("y"))
            {
                WriteError(output, "缺少鼠标动作或坐标", "用法: --peer mouse <click|double_click|right_click|move|drag|wheel> <x> <y> [--to-x N --to-y N] [--delta N]");
                return 1;
            }
            return CmdSimpleTool("spanscreen_peer_mouse", p, output, rpcForwarder);
        }

        static int CmdKeyboard(string[] args, TextWriter output, Func<string, string> rpcForwarder)
        {
            Dictionary<string, object> p = new Dictionary<string, object>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--text" && i + 1 < args.Length) p["text"] = args[++i];
                else if (args[i] == "--hotkey" && i + 1 < args.Length) p["hotkey"] = args[++i];
            }
            if (!p.ContainsKey("text") && !p.ContainsKey("hotkey"))
            {
                WriteError(output, "请至少提供 --text 或 --hotkey", "用法: --peer keyboard [--text \"你好\"] [--hotkey \"Ctrl+S\"]");
                return 1;
            }
            return CmdSimpleTool("spanscreen_peer_keyboard", p, output, rpcForwarder);
        }

        static int CmdRawCall(string[] args, TextWriter output, Func<string, string> rpcForwarder)
        {
            if (args.Length < 1)
            {
                WriteError(output, "缺少工具名", "用法: --peer call <toolName> '{\"key\":\"val\"}' | --args-file <json> | --stdin");
                return 1;
            }
            string toolName = args[0];
            string rawJson = "{}";
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--args-file" && i + 1 < args.Length)
                    rawJson = File.ReadAllText(args[++i], Encoding.UTF8);
                else if (args[i] == "--stdin")
                {
                    using (StreamReader sr = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8))
                        rawJson = sr.ReadToEnd();
                }
                else if (!args[i].StartsWith("-", StringComparison.Ordinal))
                    rawJson = args[i];
            }
            Dictionary<string, object> parsed = MiniJson.ParseObject(rawJson);
            if (parsed == null)
            {
                WriteError(output, "参数不是合法 JSON 对象", null);
                return 1;
            }
            return CmdSimpleTool(toolName, parsed, output, rpcForwarder);
        }

        // ------------------------------------------------------------------
        // RPC 转发与结果格式化基础件
        // ------------------------------------------------------------------
        static int CmdSimpleTool(string toolName, Dictionary<string, object> arguments, TextWriter output, Func<string, string> rpcForwarder)
        {
            bool ok;
            string payload;
            if (!CallTool(rpcForwarder, toolName, arguments, out ok, out payload))
            {
                WriteError(output, payload, "请确认宿主机 SpanScreen 正在运行且已与对端建立「应用共享」会话。");
                return 1;
            }
            if (!ok)
            {
                WriteToolError(output, payload);
                return 1;
            }

            Dictionary<string, object> parsed = MiniJson.ParseObject(payload);
            if (parsed != null)
            {
                if (!parsed.ContainsKey("ok")) parsed["ok"] = true;
                WriteJson(output, parsed);
            }
            else
            {
                Dictionary<string, object> wrap = new Dictionary<string, object>();
                wrap["ok"] = true;
                wrap["result"] = payload;
                WriteJson(output, wrap);
            }
            return 0;
        }

        static bool CallTool(Func<string, string> rpcForwarder, string toolName, Dictionary<string, object> arguments,
            out bool toolOk, out string resultText)
        {
            toolOk = false;
            resultText = "";
            Dictionary<string, object> prm = new Dictionary<string, object>();
            prm["name"] = toolName;
            prm["arguments"] = arguments ?? new Dictionary<string, object>();

            string resp = SendRpc(rpcForwarder, "tools/call", prm);
            if (resp == null)
            {
                resultText = "未检测到本机 SpanScreen 应用共享服务（127.0.0.1:16099 无响应或本机令牌不可用）。";
                return false;
            }
            Dictionary<string, object> root = MiniJson.ParseObject(resp);
            if (root == null)
            {
                resultText = "回环服务返回了非 JSON 内容: " + resp;
                return false;
            }
            Dictionary<string, object> rpcErr = MiniJson.GetObject(root, "error");
            if (rpcErr != null)
            {
                resultText = MiniJson.GetString(rpcErr, "message", "RPC error");
                return false;
            }
            Dictionary<string, object> result = MiniJson.GetObject(root, "result");
            if (result == null)
            {
                resultText = "回环服务缺少 result 字段";
                return false;
            }
            bool isError = MiniJson.GetBool(result, "isError", false);
            List<object> content = result["content"] as List<object>;
            resultText = ExtractFirstText(content);
            toolOk = !isError;
            return true;
        }

        static string SendRpc(Func<string, string> rpcForwarder, string method, Dictionary<string, object> prm)
        {
            if (rpcForwarder == null) return null;
            Dictionary<string, object> req = new Dictionary<string, object>();
            req["jsonrpc"] = "2.0";
            req["id"] = 1;
            req["method"] = method;
            req["params"] = prm ?? new Dictionary<string, object>();
            return rpcForwarder(MiniJson.Serialize(req));
        }

        static string ExtractFirstText(List<object> content)
        {
            if (content == null) return "";
            for (int i = 0; i < content.Count; i++)
            {
                Dictionary<string, object> blk = content[i] as Dictionary<string, object>;
                if (blk != null && MiniJson.GetString(blk, "type") == "text")
                    return MiniJson.GetString(blk, "text", "");
            }
            return "";
        }

        static void WriteToolError(TextWriter output, string payload)
        {
            Dictionary<string, object> obj = MiniJson.ParseObject(payload);
            if (obj != null && obj.ContainsKey("error"))
            {
                Dictionary<string, object> norm = new Dictionary<string, object>();
                norm["ok"] = false;
                norm["errorCode"] = MiniJson.GetString(obj, "errorCode", "ERR_PEER_FAILED");
                norm["error"] = MiniJson.GetString(obj, "error", "对端执行失败");
                string hint = MiniJson.GetString(obj, "hint", "");
                if (!string.IsNullOrEmpty(hint)) norm["hint"] = hint;
                WriteJson(output, norm);
                return;
            }
            string code = (payload != null && payload.IndexOf("未处于", StringComparison.Ordinal) >= 0)
                ? "ERR_NOT_SHARING"
                : "ERR_PEER_FAILED";
            WriteError(output, code, string.IsNullOrEmpty(payload) ? "对端执行失败" : payload, null);
        }

        static void WriteError(TextWriter output, string message, string hint)
        {
            WriteError(output, "ERR_CLI_ERROR", message, hint);
        }

        static void WriteError(TextWriter output, string errorCode, string message, string hint)
        {
            Dictionary<string, object> o = new Dictionary<string, object>();
            o["ok"] = false;
            o["errorCode"] = string.IsNullOrEmpty(errorCode) ? "ERR_CLI_ERROR" : errorCode;
            o["error"] = message ?? "error";
            if (!string.IsNullOrEmpty(hint)) o["hint"] = hint;
            WriteJson(output, o);
        }

        static void WriteJson(TextWriter output, object obj)
        {
            output.WriteLine(MiniJson.Serialize(obj));
            output.Flush();
        }

        static string[] SliceArgs(string[] src, int start)
        {
            if (src == null || start >= src.Length) return new string[0];
            string[] r = new string[src.Length - start];
            Array.Copy(src, start, r, 0, r.Length);
            return r;
        }

        static string ComputeSha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data ?? new byte[0]);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }
    }
}
