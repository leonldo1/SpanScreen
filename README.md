<div align="center">

# SpanScreen 跨屏

**单文件 EXE · 双身份 · 单端口（TCP 16000）TLS 1.2 局域网跨屏协同与 AI 共享平台**

[![Version](https://img.shields.io/badge/version-v7.0.0-2563EB.svg)](https://github.com/leonldo1/SpanScreen/releases/tag/v7.0.0)
[![License](https://img.shields.io/badge/license-GPL--2.0--only-16A34A.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0EA5E9.svg)](#构建前置条件)
[![Runtime](https://img.shields.io/badge/.NET%20Framework-4.8-7C3AED.svg)](#构建前置条件)
[![Self-Tests](https://img.shields.io/badge/self--tests-15%2F15%20passing-10B981.svg)](#测试与质量门禁)

**简体中文** | [繁體中文](README.zh-TW.md) | [English](README.en.md) | [日本語](README.ja.md)

</div>

---

## 核心功能速览

SpanScreen 将**被控端与控制端合二为一**为单个约 5.37 MB 的绿色可执行文件 `SpanScreen.exe`，所有能力复用同一端口（默认 TCP `16000`）的 TLS 1.2 + SNI 10 路多路复用隧道，零额外开放端口：

| 模式 / 能力 | 一句话说明 | 核心底层技术与特性 |
|---|---|---|
| **远程控制与副屏只读** | 一键开启协助服务或加密接管局域网桌面 | 内置 TightVNC 2.8.88 引擎 + 自研 C# RFB 客户端；Tight/ZRLE/Hextile/Raw/CopyRect；64 位支持单边 ≤ 16384、总像素 ≤ 3600 万（双 4K+）；可视化副屏框选只读；支持明文直连标准 VNC |
| **聊天、剪贴板与双向拖放** | 跨机文字/图片聊天与文件、文件夹直接互拖 | 单文件上限 4 GiB；支持画面正向拖入、远端反向拖拽拉回本机、保留空子目录；45 种高危后缀与 >10 MiB 双端弹窗确认 + 目录解包逐文件写 MOTW |
| **扩展屏** | 把对端电脑当作本机第二块高清显示器 | Virtual-Display-Driver 24.12.24 虚拟驱动 + DXGI 采集 + Media Foundation H.264 硬编/软解推流 + RFB 区域回退中继 + 启动自愈清扫幽灵副屏 |
| **多屏协同** | 独立双桌面、键鼠边缘穿越与跨屏悬浮窗 | 保留双方原生桌面与壁纸；四向边缘穿越（适配异形多屏分辨率）；后台 VDD 舞台 + 双向 H.264 悬浮代理窗，支持边缘缩放、任务栏图标、DPI 自动补偿、对端本地中文 IME 上屏与拖回原机 |
| **单进程 AI 应用共享** | 仅出借单个 AI/办公窗口，免写配置安全回写对端 | 按进程勾选共享（含同进程弹窗，不露桌面）+ 3 秒本地防抢礼让；内置免配置 `SpanScreen.exe --peer`（20 子命令 UTF-8 JSON）与 `--mcp` 动态 MCP（14 工具）；借用方强锁单一工作目录沙箱 |
| **远程会议双向音频** | 无音响/无麦主机也能用笔记本参会听讲与发言 | 仅远程控制窗内可用；WASAPI Loopback 48kHz 立体声下行听会议声 + 本机麦经受控端虚拟音频线（VB-Cable / VoiceMeeter）上行注入；回声自环守卫、抗抖动环缓、热拔插退避自动重建 |

本仓库是 **v7.0.0** 源码，产物名 `SpanScreen.exe`。项目采用 **GPL-2.0-only**，变更明细见 [docs/CHANGELOG.md](docs/CHANGELOG.md)。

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

- **TightVNC Server 2.8.88**：GPL-2.0。被控端引擎基于其源码修改（含命名空间隔离及 UAC 安全桌面切换防卡死修复），完整对应源码见 `src/agent/engine-src/tightvnc-2.8.88-newlanvnc-src.zip`，完整修改列表见 [src/agent/engine-src/MODIFICATIONS.txt](src/agent/engine-src/MODIFICATIONS.txt)。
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
