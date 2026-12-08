# SpanScreen 跨屏

局域网远程协助 + 扩展屏幕，单 exe、双身份：

- **让别人连我**：启动内置 TightVNC 服务，对方输入地址和密码即可接管桌面。
- **我连别人**：自研 C# RFB 客户端，支持 Tight / ZRLE / Hextile / Zlib 解码。
- **扩展屏**：把对端电脑当作第二块显示器（DXGI 采集 + H.264 传输 + 虚拟显示驱动）。

本仓库是 **v6.0.0 的源码整理版**，产物名 `SpanScreen.exe`。项目采用 **GPL-2.0-only**。

## 目录结构

```text
src/
├─ app/       # 合并入口、工作台、设置、托盘、自检（build.rsp / build.bat 在此）
├─ viewer/    # 控制端：RFB 客户端、远程窗、聊天、虚拟显示、扩展屏
└─ agent/     # 被控端：服务、TLS 隧道、引擎释放、会话助手
docs/         # 使用说明、历史变更
```

`src/app/build.rsp` 是权威编译清单：控制端 59 个源文件、被控端 47 个源文件，另含内嵌资源。

## 构建前置条件

- Windows 10/11 x64
- .NET Framework 4.8 运行时 / 引用程序集
- .NET SDK 8（提供 Roslyn `csc.dll`）
- NuGet 包 `microsoft.netframework.referenceassemblies.net48` 1.0.3
- 可选：VS 2022 Build Tools + C++ 桌面工作负载（重建两个原生 DLL 时需要）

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

产物：`src\app\dist\SpanScreen.exe`。

原生 DLL 源码在 `src\viewer\tests\dxgi_probe\`：

- `NlvDxgiCapture.cpp` + `build_dll.bat`
- `NlvH264Decoder.cpp` + `build_decdll.bat`

构建脚本默认调用 VS 2022 的 `vcvars64.bat`；路径不同时请在 “x64 Native Tools Command Prompt” 中执行，或自行调整脚本。

## 测试

```powershell
cd src\app
powershell -ExecutionPolicy Bypass -File tests\run_selftests.ps1
powershell -ExecutionPolicy Bypass -File tests\workbench_smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\ext_consent_smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\chat_smoke.ps1
```

`run_selftests.ps1` 覆盖 12 项命令行自检（Tight 解码、剪贴板、VDD 包、引擎、UI、工作台、远程窗、邀请解析等）。

## 第三方与许可

- **TightVNC Server 2.8.88**：GPL-2.0。被控端引擎基于其源码修改，修改文件为
  `tvnserver-app/NamingDefs.cpp`、`rfb/RfbKeySym.h`。完整对应源码：
  `src/agent/engine-src/tightvnc-2.8.88-newlanvnc-src.zip`；修改说明：
  `src/agent/engine-src/MODIFICATIONS.txt`。
- **Virtual-Display-Driver 24.12.24-x64**：MIT。仅提供虚拟显示器驱动；
  许可与来源见 `src/viewer/vendor/vdd-24.12.24-x64/LICENSE.txt` 和 `NOTICE.txt`。
- DXGI、Media Foundation、DisplayConfig 为 Windows 公开 API。

完整声明见 `THIRD-PARTY-NOTICES.md`。根 `LICENSE` 为 GPL-2.0 全文。

## 兼容性说明

第一版只改对外品牌。以下内部标识仍沿用 `NewLanVNC`，用于兼容已安装的服务与数据：

- 服务名 `NewLanVncEngine` / `NewLanVncTunnel`
- 注册表 `HKCU/HKLM\Software\NewLanVNC`
- 数据目录 `%ProgramData%\NewLanVNC`、`%LOCALAPPDATA%\NewLanVNC`
- TLS 证书 CN `newlanvnc.local`
- C# 命名空间 `NewLanVnc` / `NewLanVncViewer`

这些名字与内嵌的 TightVNC 引擎二进制绑定，不能在 C# 侧单独修改；彻底改名需要重编引擎并做数据迁移。

## 安全提示

- 仅建议在可信局域网使用；明文 VNC 模式（RealVNC Server）不加密。
- 虚拟显示驱动为 SignPath 签名，非 WHQL；部分企业 EDR 可能拦截。
- 本项目不提供代码签名证书；正式分发前请自行签名并做安全评估。
