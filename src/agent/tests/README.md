# Agent tests

- `check_shared_policy.py`：比对 `src/agent/ChatHub.cs` 与 `src/viewer/Chat/ChatProtocol.cs`
  的 `NeedsConfirm` 扩展名/大小策略；运行：`python check_shared_policy.py`。
- `oracle/`：RFB / VNC 认证 / 注册表读取的独立校验工具。
- `chat_probe.ps1`：供 `src/app/tests/chat_smoke.ps1` 反射构造 ChatHub/ChatSession/ChatWindow。

旧的 `v5_smoke.py` / `win32ui.py` 针对合并前的独立被控端 WinForms 窗口，入口已不再是
`src/agent` 的构建产物，因此放在 `legacy/` 仅作历史参考，不参与合并版验收。
合并版的验收请使用 `src/app/tests/`（自检 12 项 + workbench / ext / chat 冒烟）。
