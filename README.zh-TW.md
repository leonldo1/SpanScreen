<div align="center">

# SpanScreen 跨屏

**單執行檔 EXE · 雙身分 · 單一連接埠（TCP 16000）TLS 1.2 區域網路跨螢幕協同與 AI 共享平台**

[![Version](https://img.shields.io/badge/version-v7.0.0-2563EB.svg)](https://github.com/leonldo1/SpanScreen/releases/tag/v7.0.0)
[![License](https://img.shields.io/badge/license-GPL--2.0--only-16A34A.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0EA5E9.svg)](#建置前置條件)
[![Runtime](https://img.shields.io/badge/.NET%20Framework-4.8-7C3AED.svg)](#建置前置條件)
[![Self-Tests](https://img.shields.io/badge/self--tests-15%2F15%20passing-10B981.svg)](#測試與品質門禁)

[简体中文](README.md) | **繁體中文** | [English](README.en.md) | [日本語](README.ja.md)

</div>

---

## 核心功能速覽

SpanScreen 將**被控端與控制端合二為一**，封裝為單一約 5.37 MB 的免安裝執行檔 `SpanScreen.exe`。全部功能共用同一連接埠（預設 TCP `16000`）的 TLS 1.2 + SNI 10 路多工通道，無需額外開放連接埠：

| 模式 / 能力 | 一句話說明 | 核心底層技術與特性 |
|---|---|---|
| **遠端控制與副螢幕唯讀** | 一鍵開啟協助服務或加密接管區網桌面 | 內建 TightVNC 2.8.88 引擎 + 自研 C# RFB 客戶端；支援 Tight/ZRLE/Hextile/Raw/CopyRect；64 位元支援單邊 ≤ 16384、總像素 ≤ 3600 萬（相容雙 4K+）；視覺化框選副螢幕唯讀；相容明文直連標準 VNC |
| **聊天、剪貼簿與雙向拖放** | 跨機文字／圖片聊天與檔案、資料夾直接互拖 | 單檔上限 4 GiB；支援正向拖入遠端畫面、從遠端反向拖回本機、保留空子資料夾；45 種高風險副檔名與 >10 MiB 雙端彈窗確認 + 壓縮目錄解包逐檔寫入 MOTW |
| **延伸螢幕** | 將對方電腦當作本機第二台高畫質顯示器 | Virtual-Display-Driver 24.12.24 虛擬驅動 + DXGI 擷取 + Media Foundation H.264 硬體編碼／軟體解碼串流 + RFB 區域備援中繼 + 啟動自動清除殘留幽靈副螢幕 |
| **多螢幕協同** | 獨立雙桌面、鍵鼠邊緣穿越與跨機懸浮視窗 | 保留雙方原生桌面與桌布；四向邊緣穿越（適配異形多螢幕解析度）；後台 VDD 舞台 + 雙向 H.264 懸浮代理視窗，支援邊緣縮放、工作列圖示、DPI 自動補償、對方本機中文輸入法上字與拖回原機 |
| **單一程序 AI 應用共享** | 僅出借單一 AI／辦公視窗，免寫設定安全回寫對方目錄 | 依程序勾選共享（含同程序彈窗，不暴露桌面）+ 3 秒本機防搶禮讓；內建零設定 `SpanScreen.exe --peer`（20 子命令 UTF-8 JSON）與 `--mcp` 動態 MCP（14 工具）；借用端強鎖單一工作目錄沙箱 |
| **遠端會議雙向音訊** | 無喇叭／無麥克風主機也能透過筆電開會聽講與發言 | 僅限遠端控制視窗內啟用；WASAPI Loopback 48kHz 立體聲下行回傳會議音訊 + 本機麥克風經受控端虛擬音訊線（VB-Cable / VoiceMeeter）上行注入；回音自環防呆、抗抖動環形緩衝、裝置熱插拔退避自動重建 |

本儲存庫為 **v7.0.0** 原始碼，建置產物為 `SpanScreen.exe`。專案採用 **GPL-2.0-only**，詳細更新紀錄請見 [docs/CHANGELOG.md](docs/CHANGELOG.md)。

## 目錄結構

```text
src/
├─ app/       # 合併入口、工作台、設定、系統匣、自檢與建置腳本（build.rsp / build.bat）
├─ viewer/    # 控制端：RFB 客戶端、遠端視窗、聊天與拖放、虛擬顯示驅動、延伸螢幕
├─ agent/     # 被控端：SYSTEM 服務、TLS 1.2 SNI 10 路通道、引擎釋放、工作階段助手、稽核日誌
├─ collab/    # 多螢幕協同：邊緣穿越軟體 KVM、後台虛擬舞台、跨機懸浮代理視窗與雙向 H.264 串流
├─ appshare/  # 單一程序 AI 應用共享：視窗託管、B 端工作目錄強沙箱執行器、--peer CLI 與動態 MCP
└─ audio/     # 遠端會議雙向音訊：WASAPI Loopback 擷取、虛擬麥克風注入、環形緩衝與安全門禁
docs/         # 更新紀錄與使用說明
```

`src/app/build.rsp` 為權威編譯清單，共納入 **144** 個 C# 原始碼檔案：合併入口 10 個、控制端 59 個、被控端 47 個、多螢幕協同 12 個、AI 應用共享 10 個、遠端音訊 6 個，並內嵌引擎、原生 DLL 與虛擬顯示驅動資源。

## 建置前置條件

- Windows 10/11 x64
- .NET Framework 4.8 執行階段／參考組件
- .NET SDK 8（提供 Roslyn `csc.dll`；若未安裝會自動退回本機 `.NET Framework 4.8 csc.exe`）
- 選用：NuGet 套件 `microsoft.netframework.referenceassemblies.net48` 1.0.3
- 選用：VS 2022 Build Tools + C++ 桌面工作負載（僅在需重新編譯兩個原生 DLL 時需要）

若預設路徑與本機不同，可透過環境變數覆寫：

```bat
set NET48_REF=C:\path\to\v4.8
set DOTNET_CSC=C:\path\to\Roslyn\bincore\csc.dll
```

## 建置方式

```bat
cd src\app
build.bat
```

建置產物：`src\app\dist\SpanScreen.exe`（已列入 `.gitignore`，不會納入原始碼版本控制）。

原生 DLL 原始碼位於 `src\viewer\tests\dxgi_probe\`：

- `NlvDxgiCapture.cpp` + `build_dll.bat`
- `NlvH264Decoder.cpp` + `build_decdll.bat`

編譯原生 DLL 時請於「x64 Native Tools Command Prompt for VS 2022」中執行，或設定環境變數 `VS_VCVARS` 指向 `vcvars64.bat`。

## 測試與品質門禁

```powershell
cd src\app
powershell -ExecutionPolicy Bypass -File tests\run_selftests.ps1
python ..\agent\tests\check_shared_policy.py
powershell -ExecutionPolicy Bypass -File tests\workbench_smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\ext_consent_smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\chat_smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\invite_smoke.ps1
```

- `run_selftests.ps1` 涵蓋 **15 項**命令列離線自檢（Tight 解碼、剪貼簿、VDD 封裝、引擎、TLS／協定自檢、H.264 解碼、圖示、UI、工作台、遠端視窗、邀請碼解析、效期文案、多螢幕協同、AI 應用共享、遠端雙向音訊）。
- `check_shared_policy.py` 靜態驗證控制端與被控端 **45 項高風險副檔名清單** 與 **10 MiB 確認門檻** 100% 同步一致。

## 安全機制與能力邊界

- **傳輸加密與首次信任（TOFU）**：全通道共用 16000 埠 TLS 1.2；`tunnel.pfx` 私鑰使用每機隨機密碼並以本機 DPAPI 加密保護；主連線、多螢幕協同與應用共享首次連線均強制 TOFU 憑證指紋核對（支援邀請連結／文字離線指紋比對），拒絕指紋變更後立即中止自動重連迴圈。
- **最小權限與特權目錄強化**：工作台與控制視窗常駐一般權限，僅敏感服務動作按需 UAC 提權；特權目錄（`engine` / `logs` / `vdd`）遞迴清洗擁有者與顯式 DACL 防範本機低權限預佔；延伸螢幕視訊與非視訊 RFB 備援通道均強制 32 位元組一次性本機迴環權杖。
- **檔案與剪貼簿縱深防護**：45 種高風險副檔名與 >10 MiB 一般檔案雙端一致彈窗確認（非同步不阻塞 + 確認單飛防堆疊），防禦 `..+空格` 路徑穿越與 Unicode RLO 視覺偽裝；反向拉取單檔授權一次性綁定；目錄壓縮包解壓限制 5000 條目 / 2 GiB 並逐檔寫入 NTFS Mark-of-the-Web（`Zone.Identifier`）。
- **AI 應用共享沙箱**：借用方（B 端）`SandboxPathGuard` 嚴格鎖定單一工作目錄，阻擋 `..`、UNC／裝置路徑、ADS 與符號連結逃逸；預設關閉 `AllowExec` 並禁呼 46 個直譯器與系統工具；彈出安全確認視窗期間透過原子互斥門禁止 AI 注入鍵鼠（防 AI 自行點擊「允許」），暫停或斷線立即撤銷確認框並中斷長任務。
- **遠端音訊門禁**：僅於存在已通過 VNC 密碼認證之活躍遠控連線且未鎖定畫面時放行，VNC 全斷同步停音，協定層硬白名單禁止向受控端實體喇叭外放，受控端頂置顯示一鍵斷開浮條；針對無人值守參會情境，滿足前述門禁時不額外彈出受控端人工確認窗。
- **維運稽核**：服務端輸出 19 類結構化 JSONL 稽核事件（`%ProgramData%\NewLanVNC\logs\audit.log`），屬輕量維運日誌（不含加密防竄改雜湊鏈或雙端司法對帳）。

## 第三方元件與授權

- **TightVNC Server 2.8.88**：GPL-2.0。被控端引擎係基於其原始碼修改（包含命名空間隔離與 UAC 安全桌面切換防卡死修復），完整對應原始碼見 `src/agent/engine-src/tightvnc-2.8.88-newlanvnc-src.zip`，修改明細見 [src/agent/engine-src/MODIFICATIONS.txt](src/agent/engine-src/MODIFICATIONS.txt)。
- **Virtual-Display-Driver 24.12.24-x64**：MIT。僅提供虛擬顯示器驅動；授權與來源見 `src/viewer/vendor/vdd-24.12.24-x64/LICENSE.txt` 與 `NOTICE.txt`。
- DXGI、Media Foundation、DisplayConfig、WASAPI (Core Audio)、UI Automation 均為 Windows 公開 API。

完整聲明見 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。根目錄 [LICENSE](LICENSE) 為 **GPL-2.0-only** 全文。

## 相容性說明

為相容既有已安裝機器之服務與設定資料，下列內部識別名稱仍沿用 `NewLanVNC`：

- 服務名稱：`NewLanVncEngine` / `NewLanVncTunnel`
- 登錄檔路徑：`HKCU/HKLM\Software\NewLanVNC`
- 資料目錄：`%ProgramData%\NewLanVNC`、`%LOCALAPPDATA%\NewLanVNC`
- TLS 憑證 CN：`newlanvnc.local`
- C# 命名空間：`NewLanVnc` / `NewLanVncViewer`

上述識別名稱與內嵌 TightVNC 引擎二進位檔綁定，不在 C# 端單獨更動。

## 安全提醒

- 僅建議於可信區域網路環境中使用；明文 VNC 模式（連線第三方標準 VNC Server）未經加密。
- 虛擬顯示驅動採用 SignPath 簽章而非微軟 WHQL，部分企業 EDR 安全軟體可能攔截。
- 本專案未附帶商業程式碼簽章憑證，正式企業內部發佈前請自行簽章並完成安全評估。
