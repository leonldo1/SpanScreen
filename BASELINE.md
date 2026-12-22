# SpanScreen 7.0.0 验证基线

日期：2026-12-22

## 产物

| 文件 | 版本 | 大小 | SHA-256 |
|---|---|---|---|
| `src/app/dist/SpanScreen.exe` | 7.0.0 | 5,626,368 B | `3d43fca4915a692fa8a8adde1f81d940710b9e324c09c587c355af3055867dbb` |

`dist` 为构建产物，已加入 `.gitignore`，不进入源码提交。

## 已验证（v7.0.0）

- `src/app/build.bat`（`/langversion:5`，入编 144 个 C# 源文件）→ `BUILD_OK`
- `src/app/tests/run_selftests.ps1` → `SELFTESTS_OK (15)`（覆盖多屏协同、AI 应用共享与远程双向音频）
- `src/agent/tests/check_shared_policy.py` → `POLICY_OK（45 项，10MB）`
- 三轮全量红队/安全/稳定性审计收口（P0/P1 清零；TOFU 首连核验、45 种高危文件双端确认与 MOTW、AI B 端强沙箱与原子防自批准、音频 5 重门禁、64 位 16384 / 3600 万像素高分支持、幽灵虚拟屏自动清扫）
- 全仓库无 `System.Diagnostics.Process.Start` / `ProcessStartInfo` 调用，敏感信息扫描 0 命中

---

# SpanScreen 6.0.0 历史验证基线

日期：2026-12-08

## 产物

| 文件 | 版本 | 大小 | SHA-256 |
|---|---|---|---|
| `src/app/dist/SpanScreen.exe` | 6.0.0 | 5,188,608 B | `8d866872b0cb193efea1d9742e6c95eef76c3c0eacf8076f8bb3c07c9fc754aa` |
| `docs/使用说明/SpanScreen_使用说明_v6.0.0.docx` | 6.0.0 | — | `e64d538903720a336564ad86a3c61f977c8400f2e8d7cf686d46d9513667d711` |

`dist` 为构建产物，已加入 `.gitignore`，不进入源码提交。

## 已验证

- `src/app/build.bat` → `BUILD_OK`
- `tests/run_selftests.ps1` → `SELFTESTS_OK (12)`
- `tests/workbench_smoke.ps1` → `WORKBENCH_SMOKE_OK`
- `tests/ext_consent_smoke.ps1` → `EXT_CONSENT_SMOKE_OK`
- `tests/chat_smoke.ps1` → `CHAT_SMOKE_OK`
- `tests/invite_smoke.ps1` → `INVITE_SMOKE_OK`
- 反射加载 exe 调 `ServerController.Start/Stop`：引擎真实启动、TLS 端口可连、停止后回到 Idle → `AGENT_ENGINE_START_STOP_OK`
- `src/agent/tests/check_shared_policy.py` → `POLICY_OK`
- 仓库复制到临时目录后重新 `build.bat` + 12 项自检通过（确认不依赖原工作区）
- 浅色 `--docshot` 与 `NLV_DOC_DARK=1 --docshot` 均成功；深色输出包含工作台、900/640 宽、设置、远程工具栏/更多/模式
- `git init` 后 `git status --ignored --short` 显示 `.mimosa/` 与 `src/app/dist/` 被忽略，`git ls-files` 无 RealVNC / dist / `.mimosa`
- 邀请解析 `--invitecheck` 同时通过 `spanscreen://` 与旧 `newlanvnc://`
- legacy `v5_smoke.py` / `win32ui.py` 已恢复到 `src/agent/tests/legacy/`，仅作历史参考，不参与合并版验收

## 进程启动安全重构

- 新增 `src/agent/SafeProcess.cs`：`CreateProcessW` 直接启动，不经过 shell；只接受已存在的绝对路径，拒绝引号/换行/NUL 参数。
- 新增 `src/agent/ShellLauncher.cs`：`ShellExecuteEx` 打开 http(s)/本地目录/文件；自提权走 `runas`，不再使用 `ProcessStartInfo.UseShellExecute`。
- 引擎、`netsh`、服务控制命令全部改为固定参数的 `SafeProcess.RunHidden`；`ServiceBinaryPath` 只读注册表 `ImagePath`，删除 `sc qc` 文本解析。
- 聊天“打开网页/文件夹”、设置页打开目录、托盘打开接收目录等远端可触发入口统一走 `ShellLauncher`，并保留 URL scheme、目录存在性、UNC 结构校验。
- 删除 TLS 证书的 PowerShell 后备，仅保留纯 .NET `CertificateRequest` 生成路径。
- 全仓库已无 `Process.Start` / `ProcessStartInfo` 调用。

## 管理员升级回归（改名后、安全重构前的 exe）

该轮回归用于验证 exe 改名与旧服务升级；安全重构后另行完成了普通权限下的真实引擎启动/停止验证。

已在管理员 PowerShell 中执行：

1. `C:\Program Files\NewLanVNC\新LAN-VNC.exe --assist-start 16000 1` → `exit=0`，`result=ok`
2. `SpanScreen.exe --assist-start 16000 1` → `exit=0`，`result=ok`
3. 服务路径：`"C:\Program Files\NewLanVNC\SpanScreen.exe" --service`
4. `Test-Path C:\Program Files\NewLanVNC\新LAN-VNC.exe` → `False`
5. `Test-Path C:\Program Files\NewLanVNC\SpanScreen.exe` → `True`
6. `--selftest 127.0.0.1 16000 <pw> 4` → `exit=0`
   - `PASS desktop 3840x1080`
   - `PASS framebuffer pixels nonZeroSamples=...`
   - `PASS encoding Tight`
   - `PASS soak 4s frames=35/36`
7. `SpanScreen.exe --assist-stop` → `exit=0`
   - `NewLanVncTunnel` / `NewLanVncEngine` 均为 `Stopped`
   - `NewLanVncTunnel` 的 `PathName` 仍为 `C:\Program Files\NewLanVNC\SpanScreen.exe --service`

升级后的服务保持“已停止”状态；旧 `新LAN-VNC.exe` 已删除。

