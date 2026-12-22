# Third-Party Notices

SpanScreen 跨屏 包含或链接以下第三方组件。本文件不替代各组件的完整许可文本。

## TightVNC Server 2.8.88（GPL-2.0）

- 来源：https://www.tightvnc.com/download/2.8.88/tightvnc-2.8.88-src-gpl.zip
- 许可：GNU General Public License version 2
- 用途：被控端远程桌面服务引擎（`tvnserver.exe`、`screenhooks*.dll`、`hookldr.exe`、`sas.dll`）
- 修改：本仓库发布的是修改版，修改文件包括：
  - `tvnserver-app/NamingDefs.cpp`（服务名、注册表路径、互斥量/窗口类/管道等命名隔离）
  - `rfb/RfbKeySym.h`（新增 `<string>` 头，兼容新版 MSVC）
  - `screen-hooks/ScreenHooks.cpp`、`desktop/HookInstaller.cpp`、`desktop/HooksUpdateDetector.cpp`、
    `desktop-ipc/ReconnectingChannel.h/.cpp`、`desktop/DesktopServerWatcher.h/.cpp`、
    `desktop/DesktopClientImpl.cpp`（UAC 安全桌面切换防卡死修复）
- 完整对应源码：`src/agent/engine-src/tightvnc-2.8.88-newlanvnc-src.zip`
- 修改说明：`src/agent/engine-src/MODIFICATIONS.txt`
- 许可全文：`src/agent/vendor/engine/LICENSE-GPL-2.0.txt`
- 源码提供声明：`src/agent/vendor/engine/SOURCE-OFFER.txt`

修改版同样按 GPL-2.0 发布。上游源码包内还包含 zlib、libjpeg 等第三方组件，其许可文本随源码包提供。

## Virtual-Display-Driver 24.12.24-x64（MIT）

- 来源：https://github.com/VirtualDrivers/Virtual-Display-Driver
- 许可：MIT License，Copyright (c) 2024 Virtual Display
- 用途：扩展屏与多屏协同后台舞台所需的虚拟显示器驱动（`MttVDD.dll` / `MttVDD.inf` / `mttvdd.cat` / `vdd_settings.xml`）
- 许可与来源：
  - `src/viewer/vendor/vdd-24.12.24-x64/LICENSE.txt`
  - `src/viewer/vendor/vdd-24.12.24-x64/NOTICE.txt`

该驱动为 SignPath 签名，不是微软 WHQL 签名；企业环境的安全软件可能拦截安装。

## Windows API

DXGI 桌面采集、Media Foundation H.264 编解码、DisplayConfig 显示配置、WASAPI (Core Audio) 音频采集/播放、
UI Automation 控件树读取均通过 Windows 公开 API 调用，不附带额外的第三方源代码许可义务。

## 自研组件

`NlvDxgiCapture.cpp`、`NlvH264Decoder.cpp`、C# RFB 客户端、扩展屏控制/传输逻辑、多屏协同（`src/collab/`）、
单进程 AI 应用共享与内置 CLI/MCP 服务（`src/appshare/`）、远程会议双向音频（`src/audio/`）、
工作台/远程窗 UI 均为本项目自研代码，按根目录 `LICENSE`（GPL-2.0-only）发布。
