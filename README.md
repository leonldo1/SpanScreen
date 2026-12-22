# SpanScreen 跨屏

局域网远程协助 + 扩展屏幕 + 多屏协同 + 单进程 AI 应用共享 + 远程会议双向音频，单 exe、双身份、单端口（默认 TCP 16000）TLS 1.2 多路复用：

- **让别人连我**：界面常驻普通权限，按需提权启停内置 TightVNC 系统服务，对方输入地址与密码即可接管桌面（默认 7 天有效期，支持延长一次 24 小时）。
- **我连别人**：自研 C# RFB 客户端，支持 Tight（含动态画质与无损补清）/ ZRLE / Hextile / Raw / CopyRect 解码，64 位支持单边 ≤ 16384、总像素 ≤ 3600 万（兼容双 4K + 笔记本屏及三屏组合）；支持副屏可视化框选只读、聊天、跨机剪贴板、双向文件/文件夹拖放及反向拖拽拉取。
- **扩展屏**：把对端电脑当作第二块显示器（Virtual-Display-Driver 虚拟显示驱动 + DXGI 采集 + Media Foundation H.264 硬编/软解推流 + RFB 区域回退中继 + 启动自愈清扫幽灵副屏）。
- **多屏协同**：两台 Win10/11 主机保持各自独立桌面与壁纸，通过边缘穿越（适配异形多屏分辨率）无缝漫游键鼠，并可将应用窗口跨机拖到对端显示器渲染为原生悬浮代理窗（支持边缘缩放、任务栏图标、高分 DPI 自动补偿、对端本地中文 IME 上屏、窗口拖回及双向剪贴板）。
- **单进程 AI 应用共享（免配置内置 `--peer` CLI + 动态 `--mcp`）**：按进程勾选把本机 AI/办公窗口临时出借给对端同事使用，不暴露本机桌面、无需反代或共享账号，附带 3 秒本地操作防抢礼让；工具与参数说明内置于 `SpanScreen.exe --peer`（20 子命令，输出规范 UTF-8 JSON，**免写第三方 AI 配置文件**），同时提供 `SpanScreen.exe --mcp` 动态 MCP Stdio 桥接（14 个 `spanscreen_peer_*` 工具，随会话与权限动态暴露/撤回）。
- **远程会议双向音频**：在远程控制窗内开启，支持通过 WASAPI Loopback 听取无音响主机的腾讯会议/飞书会议声音，并将控制端笔记本麦克风语音经受控端虚拟音频线（如 VB-Cable / VoiceMeeter）注入线上会议，内置防同端点回声自环守卫、抗抖动环缓与设备热拔插自动重建。

本仓库是 **v7.0.0** 源码，产物名 `SpanScreen.exe`。项目采用 **GPL-2.0-only**。

## 目录结构

```text
src/
├─ app/       # 合并入口、工作台、设置、托盘、自检与构建脚本（build.rsp / build.bat）
├─ viewer/    # 控制端：RFB 客户端、远程窗、聊天与拖放、虚拟显示驱动、扩展屏
├─ agent/     # 被控端：SYSTEM 服务、TLS 1.2 SNI 10 路隧道、引擎释放、会话助手、审计日志
├─ collab/    # 多屏协同：边缘穿越软件 KVM、后台虚拟舞台、跨机悬浮代理窗与双向 H.264 推流
├─ appshare/  # 单进程 AI 应用共享：窗口托管、B 端工作目录强沙箱执行器、--peer CLI 与动态 MCP
└─ audio/     # 远程会议双向音频：WASAPI Loopback 抓取、虚拟麦注入、环缓与安全门禁
docs/         # 变更记录与使用说明
```

`src/app/build.rsp` 是权威编译清单，共入编 **144** 个 C# 源文件：合并入口 10 个、控制端 59 个、被控端 47 个、多屏协同 12 个、AI 应用共享 10 个、远程音频 6 个，另含内嵌引擎、原生 DLL 与虚拟驱动资源。

## 构建前置条件

- Windows 10/11 x64
- .NET Framework 4.8 运行时 / 引用程序集
- .NET SDK 8（提供 Roslyn `csc.dll`；若未安装将自动回退至本机 `.NET Framework 4.8 csc.exe`）
- 可选：NuGet 包 `microsoft.netframework.referenceassemblies.net48` 1.0.3
- 可选：VS 2022 Build Tools + C++ 桌面工作负载（仅需重建两个原生 DLL 时需要）

默认路径与本机不同时，可设置环境变量：

```bat
set NET48_REF=C:\path\to\v4.8
set DOTNET_CSC=C:\path\to\Roslyn\bincore\csc.dll
```

## 构建

```bat
cd src\app
build.bat
```

产物：`src\app\dist\SpanScreen.exe`（已纳入 `.gitignore`，不提交进源码仓库）。

原生 DLL 源码位于 `src\viewer\tests\dxgi_probe\`：

- `NlvDxgiCapture.cpp` + `build_dll.bat`
- `NlvH264Decoder.cpp` + `build_decdll.bat`

构建原生 DLL 时可在 “x64 Native Tools Command Prompt for VS 2022” 中执行，或通过环境变量 `VS_VCVARS` 指定 `vcvars64.bat` 路径。

## 测试与质量门禁

```powershell
cd src\app
powershell -ExecutionPolicy Bypass -File tests\run_selftests.ps1
python ..\agent\tests\check_shared_policy.py
powershell -ExecutionPolicy Bypass -File tests\workbench_smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\ext_consent_smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\chat_smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\invite_smoke.ps1
```

- `run_selftests.ps1` 覆盖 **15 项**命令行离线自检（Tight 解码、剪贴板、VDD 包、引擎、TLS/协议自检、H.264 解码、图标、UI、工作台、远程窗、邀请解析、有效期文案、多屏协同、AI 应用共享、远程双向音频）。
- `check_shared_policy.py` 静态校验控制端与被控端 **45 项高危文件扩展名清单** 与 **10 MiB 确认阈值** 100% 同步一致。

## 安全机制与能力边界

- **传输加密与首次信任（TOFU）**：全通道复用 16000 端口 TLS 1.2；`tunnel.pfx` 私钥使用每机随机口令并经本机 DPAPI 加密保护；主连接、多屏协同与应用共享首次连接均执行 TOFU 证书指纹核验（支持邀请链接/文本离线指纹比对），拒绝指纹变更立即停止重连循环。
- **权限最小化与目录加固**：工作台与控制窗常驻普通权限，仅敏感服务操作按需 UAC 提权；特权目录（`engine` / `logs` / `vdd`）递归清洗属主与显式 DACL 防本地低权预占；扩展屏视频与非视频 RFB 回退通道均强制 32 字节一次性本地回环令牌。
- **文件与剪贴板纵深防护**：45 种高危扩展名及 >10 MiB 普通文件双端一致弹窗确认（异步非阻塞 + 确认单飞防堆叠），防“..+空格”路径穿越与 Unicode RLO 视觉伪装，反向拉取单文件许可一次性绑定，目录压缩包解包限 5000 条目 / 2 GiB 并逐文件写入 NTFS Mark-of-the-Web（`Zone.Identifier`）。
- **AI 应用共享沙箱**：借用方（B 端）`SandboxPathGuard` 严格锁死单一工作目录，禁止 `..`、UNC/设备路径、ADS 与符号链接逃逸；默认关闭 `AllowExec` 并禁调 46 个解释器与系统工具；弹出安全确认框期间通过原子互斥门禁止 AI 注入键鼠（防 AI 自点“允许”），暂停或断开立即撤销确认框并中断长任务。
- **远程音频门禁**：仅在存在已通过 VNC 密码认证的活跃远控会话且未锁屏时放行，VNC 全断同步停音，协议层硬白名单禁止向受控端物理扬声器外放，受控端顶置可见一键断开浮条；面向无人值守参会场景，满足上述门禁时不额外弹受控端人工确认窗。
- **运维审计**：服务侧输出 19 类结构化 JSONL 审计事件（`%ProgramData%\NewLanVNC\logs\audit.log`），属于轻量运维日志（不含加密防篡改哈希链或双端司法对账）。

## 第三方与许可

- **TightVNC Server 2.8.88**：GPL-2.0。被控端引擎基于其源码修改（含命名空间隔离及 UAC 安全桌面切换防卡死修复），完整对应源码见 `src/agent/engine-src/tightvnc-2.8.88-newlanvnc-src.zip`，完整修改列表见 `src/agent/engine-src/MODIFICATIONS.txt`。
- **Virtual-Display-Driver 24.12.24-x64**：MIT。仅提供虚拟显示器驱动；许可与来源见 `src/viewer/vendor/vdd-24.12.24-x64/LICENSE.txt` 和 `NOTICE.txt`。
- DXGI、Media Foundation、DisplayConfig、WASAPI (Core Audio)、UI Automation 均为 Windows 公开 API。

完整第三方声明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。根目录 [LICENSE](LICENSE) 为 **GPL-2.0-only** 全文。

## 兼容性说明

为兼容既有安装机器的服务与设备配置，以下内部标识仍沿用 `NewLanVNC`：

- 服务名 `NewLanVncEngine` / `NewLanVncTunnel`
- 注册表 `HKCU/HKLM\Software\NewLanVNC`
- 数据目录 `%ProgramData%\NewLanVNC`、`%LOCALAPPDATA%\NewLanVNC`
- TLS 证书 CN `newlanvnc.local`
- C# 命名空间 `NewLanVnc` / `NewLanVncViewer`

这些标识与内嵌 TightVNC 引擎二进制绑定，不在 C# 侧单独修改。

## 安全提示

- 仅建议在可信局域网使用；明文 VNC 模式（连接第三方标准 VNC Server）不加密。
- 虚拟显示驱动为 SignPath 签名，非微软 WHQL；部分企业 EDR 可能拦截。
- 本项目不提供商业代码签名证书；正式内网分发前请自行签名并完成安全评估。
