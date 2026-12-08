# 合并工程（6.0.0）自动化测试

## 一、exe 内置自检（不需要管理员）

用 `tests\run_selftests.ps1` 一次跑完；或手工：

| 命令 | 覆盖 |
|---|---|
| `dist\SpanScreen.exe --tightselftest` | Tight 解码 8 项（离线向量） |
| `dist\SpanScreen.exe --cliptest` | CF_HTML 编解码 3 项 |
| `dist\SpanScreen.exe --vddselftest` | 内置 VDD 驱动包哈希/签名（不装驱动） |
| `dist\SpanScreen.exe --hostengine-test` | 释放内置引擎 → 启动 → 读桌面 → 停止 |
| `dist\SpanScreen.exe --selftest` | 被控端算法/路径自检（16 PASS，ACL 项需管理员） |
| `dist\SpanScreen.exe --h264selftest` | 释放解码 DLL + 解一个内置 IDR |
| `dist\SpanScreen.exe --iconcheck` | 图标集 69 个路径全部可解析 |
| `dist\SpanScreen.exe --uicheck` | 组件工厂在浅/深两色下建树 + 强制布局 |
| `dist\SpanScreen.exe --wbcheck` | 工作台离屏构造 + 两色布局 + 最小尺寸 |
| `dist\SpanScreen.exe --viewercheck` | 真连回环引擎开窗、三种主题、命中测试（鼠标必须落到画面）、三个菜单可打开 |
| `dist\SpanScreen.exe --invitecheck` | 连接信息解析：中文四行格式 + `spanscreen://`（兼容旧 `newlanvnc://`） |
| `dist\SpanScreen.exe --assistcheck` | 有效期文案：不限期 / 正常倒计时 / 已到期（方案 B 的 assist.info） |

`--migrate` 是维护命令（手工触发旧数据迁移），也建议在升级测试里跑一次。

## 二、UI 冒烟（普通权限 PowerShell）

| 脚本 | 覆盖 | 说明 |
|---|---|---|
| `workbench_smoke.ps1` | 工作台窗口/自动化 Id/端口/按钮文案/关窗存活/单实例/单进程 | 14 项，`WORKBENCH_SMOKE_OK` |
| `chat_smoke.ps1` | 反射构造 `NewLanVnc.ChatHub/ChatSession/ChatWindow`（复用 `src\agent\tests\chat_probe.ps1`）+ UIA 检查输入框/发送/选文件/状态栏 | `CHAT_SMOKE_OK` |
| `ext_consent_smoke.ps1` | 扩展屏药丸：默认未允许 → 确认框（是/否 + 以后不再提醒）→ 是 → AllowExtend=1 → 再点撤销 | 7 项，`EXT_CONSENT_SMOKE_OK` |
| `invite_smoke.ps1` | 剪贴板里的 `spanscreen://` 被工作台识别并填入 `ConnectAddress`，确认框可取消 | 需要**交互式桌面**；非交互会话（如 CI）会输出 `SKIP: clipboard unavailable` 并退出 0 |

`tests\workbench_smoke.ps1` 细节：
- 启动 `dist\SpanScreen.exe --no-elevate`（普通模式，不装服务）。
- UIA 等待窗口标题 `SpanScreen 跨屏`，读 AutomationId：`WorkbenchWindow` / `PrimaryAddress` /
  `PrimaryPassword` / `PrimaryPort` / `StartButton` / `ConnectAddress` / `ConnectPassword`。
- 断言：地址非空、端口 5 位数字、主按钮文字是「启动协助」或「停止协助」。
- 关窗 → 进程仍存活（缩到托盘）；再次启动 → 窗口重新出现且只有一个 exe 进程。

## 三、需要真机的项（脚本不覆盖）

- 老机器覆盖升级：服务 binPath 迁移、旧进程 `新LAN-VNC.exe` / `新LAN-VNC被控端.exe` 清理。
- 开启协助（会装服务 / 改防火墙 / 改 SAS 策略）：`--assist-start` 由界面按钮触发，
  脚本不自动执行。
- 扩展屏与被控同时使用；远程 Ctrl+Alt+Del；I-beam 光标 / H.264 低延迟 / 分块 PNG。

## 四、构建入口只有一个

`新控制端\` 与 `新被控端-CSharp\` 在合并后**不再单独可构建**（它们共享同一批源文件与 UI 组件，
且 Shims.cs 已删除）。唯一构建入口是本工程的 `build.bat`；两个旧 `dist` 里已发布的 exe 仅作回退。

## 五、旧工程脚本的对应关系

`新被控端-CSharp\tests\` 与 `新控制端\tests\` 里的脚本是 5.7.2 及更早的形态：
- `v5_smoke.py` 的端口已从 15900 修正为 16000（与代码一致）。
- `check_shared_policy.py` 路径仍有效（两端的 ChatHub/ChatProtocol 仍在原位置），实跑 `POLICY_OK`。
- 逐个对应关系（合并版替代品都在本目录）：

| 旧脚本 | 合并版替代 | 说明 |
|---|---|---|
| `src/agent/tests/ui_smoke.ps1` | `workbench_smoke.ps1` | 单实例 + 单进程 + 自动化 Id，改为工作台的 Id |
| `src/agent/tests/chat_ui_smoke.ps1` | `chat_smoke.ps1` | 仍复用 `chat_probe.ps1` 反射构造三个类型，只换 exe 路径 |
| `src/viewer/tests/invite_smoke.ps1` | `invite_smoke.ps1` | 窗口标题改为 `SpanScreen 跨屏`；确认框改为工作台内填 `ConnectAddress` + 取消 |
| `新控制端\tests\v5_smoke.py` | — | 端口已修正；服务模式用例仍可手工跑（需管理员） |

旧独立脚本未纳入本仓库；合并版验收以本目录脚本为准。
