<div align="center">

# SpanScreen

**単一 EXE · 双方向ロール · 単一ポート（TCP 16000）TLS 1.2 LAN リモート操作・マルチスクリーン連携・AI アプリ共有プラットフォーム**

[![Version](https://img.shields.io/badge/version-v7.0.0-2563EB.svg)](https://github.com/leonldo1/SpanScreen/releases/tag/v7.0.0)
[![License](https://img.shields.io/badge/license-GPL--2.0--only-16A34A.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0EA5E9.svg)](#ビルド前提条件)
[![Runtime](https://img.shields.io/badge/.NET%20Framework-4.8-7C3AED.svg)](#ビルド前提条件)
[![Self-Tests](https://img.shields.io/badge/self--tests-15%2F15%20passing-10B981.svg)](#テストと品質ゲート)

[简体中文](README.md) | [繁體中文](README.zh-TW.md) | [English](README.en.md) | **日本語**

</div>

---

## 主な機能一覧

SpanScreen は**ホスト（被制御側）とビューアー（制御側）を単一のポータブル実行ファイル `SpanScreen.exe`（約 5.37 MB）に統合**した Windows 向け LAN 協業ツールです。すべての機能は単一ポート（既定 TCP `16000`）の TLS 1.2 + SNI 10 チャンネル多重化トンネル上で動作し、追加ポートの開放は不要です。

| モード / 機能 | 概要 | 主な技術・特徴 |
|---|---|---|
| **リモート操作 & サブ画面読み取り専用** | ワンクリックで支援サービスを開始、または LAN 内のデスクトップを暗号化操作 | 改修版 TightVNC 2.8.88 エンジン + 独自 C# RFB クライアント（Tight 動的画質／ZRLE／Hextile／Raw／CopyRect）；64 ビット環境で最大 **1辺 16384px・総画素数 3,600 万画素**（デュアル 4K+ 対応）；サブ画面領域の視覚選択・標準 VNC 平文接続にも対応 |
| **チャット・クリップボード・双方向ドラッグ＆ドロップ** | PC 間のテキスト／画像チャットとファイル・フォルダ直接転送 | 単一ファイル最大 **4 GiB**；リモート画面へのドラッグ投入・ローカルへの逆ドラッグ取り出し・空フォルダ保持；**45 種類の高リスク拡張子**と 10 MiB 超ファイルの両端確認ダイアログ＋展開ファイルへの NTFS MOTW（`Zone.Identifier`）付与 |
| **拡張ディスプレイ** | 相手の PC を 2 台目の高解像度モニターとして利用 | Virtual-Display-Driver 24.12.24-x64 仮想ドライバ + DXGI キャプチャ + Media Foundation H.264 配信 + RFB 領域リレーフォールバック + 起動時の残留ゴースト仮想画面自動クリーンアップ |
| **マルチスクリーン連携** | 独立デスクトップ維持、エッジ越えソフトウェア KVM & ウィンドウ越境 | 双方のデスクトップと壁紙を維持したまま 4 方向エッジからシームレスにキーボード・マウスを移動（異解像度マルチモニター対応）；背面 VDD ステージ＋双方向 H.264 フローティングプロキシウィンドウ（枠リサイズ・タスクバーアイコン・DPI 自動補正・相手側ローカル IME 入力・元の PC への戻し操作対応） |
| **単一アプリ AI 共有（`--peer` CLI & `--mcp`）** | デスクトップを露出せずに AI／業務アプリ単体だけを同僚へ一時共有 | プロセス単位の共有選択（同一プロセス内ポップアップ含む）＋ 3 秒ローカル操作優先ガード；設定ファイル書き換え不要の内蔵 `SpanScreen.exe --peer` CLI（**20 サブコマンド**、UTF-8 JSON）と `SpanScreen.exe --mcp` 動的 MCP（**14 種 `spanscreen_peer_*` ツール**）；借用側を単一作業ディレクトリに強力サンドボックス化 |
| **リモート会議向け双方向オーディオ** | スピーカー・マイク非搭載ホストの Web 会議をノート PC から聴取・発言 | リモート操作ウィンドウ内で利用可能；48 kHz ステレオ WASAPI Loopback による下り音声＋ノート PC マイク音声をホスト側仮想オーディオケーブル（VB-Cable / VoiceMeeter）へ 48 kHz モノラル注入；ハウリング自己ループ防止・低遅延ジッターリングバッファ・デバイス抜き差し自動復旧 |

本リポジトリは **v7.0.0** のソースコード（成果物：`SpanScreen.exe`）であり、ライセンスは **GPL-2.0-only** です。詳細な変更履歴は [docs/CHANGELOG.md](docs/CHANGELOG.md) を参照してください。

## ディレクトリ構成

```text
src/
├─ app/       # 統合エントリポイント、ワークベンチ UI、設定、トレイ、自己診断・ビルドスクリプト（build.rsp / build.bat）
├─ viewer/    # 制御側：RFB クライアント、リモート画面、チャット・転送、仮想ディスプレイ制御、拡張画面
├─ agent/     # 被制御側：SYSTEM サービス、TLS 1.2 SNI 10 チャンネルトンネル、エンジン展開、セッション支援、監査ログ
├─ collab/    # マルチスクリーン連携：ソフトウェア KVM、仮想ステージ、フローティングプロキシ画面、双方向 H.264 配信
├─ appshare/  # 単一アプリ AI 共有：ウィンドウ管理、借用側 WorkDir サンドボックス実行器、--peer CLI・動的 MCP
└─ audio/     # 双方向リモート会議オーディオ：WASAPI Loopback 取得、仮想マイク注入、リングバッファ・安全ゲート
docs/         # 変更履歴・利用マニュアル
```

`src/app/build.rsp` が正規のビルド定義であり、合計 **144** 個の C# ソースファイル（`app`: 10、`viewer`: 59、`agent`: 47、`collab`: 12、`appshare`: 10、`audio`: 6）と埋め込みエンジン・ネイティブ DLL・仮想ドライバリソースを単一バイナリへコンパイルします。

## ビルド前提条件

- Windows 10/11 x64
- .NET Framework 4.8 ランタイム／参照アセンブリ
- .NET SDK 8（Roslyn `csc.dll` を使用。未導入時は OS 標準の `.NET Framework 4.8 csc.exe` に自動フォールバック）
- 任意：NuGet パッケージ `microsoft.netframework.referenceassemblies.net48` 1.0.3
- 任意：VS 2022 Build Tools + C++ デスクトップワークロード（2 つのネイティブ DLL を再ビルドする場合のみ必要）

既定パスと異なる場合は環境変数で指定できます：

```bat
set NET48_REF=C:\path\to\v4.8
set DOTNET_CSC=C:\path\to\Roslyn\bincore\csc.dll
```

## ビルド手順

```bat
cd src\app
build.bat
```

出力：`src\app\dist\SpanScreen.exe`（`.gitignore` 対象のためリポジトリには含めません）。

ネイティブ DLL のソースコードは `src\viewer\tests\dxgi_probe\` に配置されています：

- `NlvDxgiCapture.cpp` + `build_dll.bat`
- `NlvH264Decoder.cpp` + `build_decdll.bat`

ネイティブ DLL をビルドする際は「x64 Native Tools Command Prompt for VS 2022」から実行するか、環境変数 `VS_VCVARS` に `vcvars64.bat` のパスを設定してください。

## テストと品質ゲート

```powershell
cd src\app
powershell -ExecutionPolicy Bypass -File tests\run_selftests.ps1
python ..\agent\tests\check_shared_policy.py
powershell -ExecutionPolicy Bypass -File tests\workbench_smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\ext_consent_smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\chat_smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\invite_smoke.ps1
```

- `run_selftests.ps1` は **15 項目**のオフライン CLI 自己診断（Tight デコード、クリップボード、VDD パッケージ、エンジン展開、TLS／プロトコル、H.264 デコード、アイコン、UI、ワークベンチ、ビューアー画面、招待パース、有効期限表示、マルチスクリーン連携、AI アプリ共有、双方向オーディオ）を実行します。
- `check_shared_policy.py` はホスト側・ビューアー側で **45 種類の高リスク拡張子リスト** と **10 MiB 確認しきい値** が完全一致していることを静的検証します。

## セキュリティ設計と境界

- **TLS 1.2 と初回接続 TOFU 検証**：全 10 チャンネルをポート `16000` の TLS 1.2 で暗号化。秘密鍵（`tunnel.pfx`）は端末固有のランダムパスフレーズ＋ Windows `DPAPI (LocalMachine)` で保護されます。リモート操作・マルチスクリーン連携・AI 共有のいずれでも初回接続時に TOFU 証明書フィンガープリント検証（招待リンク／テキストによるオフライン照合対応）を実施し、変更拒否時は自動再接続ループを即座に停止します。
- **最小権限と特権ディレクトリ保護**：GUI は常に一般権限で動作し（エクスプローラーからの OLE ドラッグ＆ドロップを維持）、サービス／ドライバ操作のみオンデマンドで UAC 昇格します。`engine` / `logs` / `vdd` ディレクトリは所有者・明示的 DACL を再帰的に正規化して低権限プロセスによる事前占有を防止。拡張画面および RFB フォールバック中継は 32 バイトの使い捨てループバックトークンと 2 秒タイムアウトを強制します。
- **ファイル・クリップボード多層防御**：45 種類の高リスク拡張子と 10 MiB 超ファイルの両端確認（非同期・単一実行でモーダル積み上がり防止）、`..`＋末尾空白トラバーサル対策、Unicode RLO 偽装除去、逆ドラッグ時の単一ファイル使い捨て許可、5,000 ファイル／2 GiB 上限と展開後 MOTW（`Zone.Identifier`）付与を実装しています。
- **AI アプリ共有サンドボックス**：`SandboxPathGuard` が借用側のアクセスを指定された単一 `WorkDir` 内に厳格制限（`..`・前方一致偽装・UNC／デバイスパス・NTFS ADS・シンボリックリンク／ジャンクションを拒否）。`AllowExec` は既定オフかつ有効時でも 46 種のインタプリタ・システムシェルを禁止。確認ダイアログ表示中は排他ロック（`guiConfirmLock`）で AI のマウス・キーボード入力を完全遮断して自己承認を防止し、一時停止／切断時は確認ダイアログと長時間処理を即時中断します。
- **リモートオーディオ安全ゲート**：VNC パスワード認証済みアクティブセッション存在下かつ画面ロック解除時のみ許可、全 VNC 切断時・画面ロック時は即時停止、プロトコル層ホワイトリストにより物理スピーカーへの再生を禁止し、ホスト側画面最前面にワンクリック切断バナーを表示します（無人ホストでの Web 会議利用を想定し、上記ゲートを満たす場合は追加の対話承諾ダイアログは求めません）。
- **運用監査ログ**：サービス側で 19 種類の構造化 JSONL イベントを `%ProgramData%\NewLanVNC\logs\audit.log` へ記録します（暗号ハッシュ連鎖や両端フォレンジック照合を備える監査基盤ではなく、軽量な運用ログです）。

## サードパーティコンポーネントとライセンス

- **TightVNC Server 2.8.88**（GPL-2.0）：名前空間分離および UAC セキュアデスクトップ切替時のハング対策を施した改修版エンジンを使用。対応ソースコードは `src/agent/engine-src/tightvnc-2.8.88-newlanvnc-src.zip`、変更一覧は [src/agent/engine-src/MODIFICATIONS.txt](src/agent/engine-src/MODIFICATIONS.txt) を参照してください。
- **Virtual-Display-Driver 24.12.24-x64**（MIT）：仮想ディスプレイ提供用途のみ。詳細は `src/viewer/vendor/vdd-24.12.24-x64/LICENSE.txt` および `NOTICE.txt` を参照してください。
- DXGI、Media Foundation、DisplayConfig、WASAPI (Core Audio)、UI Automation は Windows 公開 API を利用しています。

詳細は [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)、ライセンス全文はルート直下の [LICENSE](LICENSE)（**GPL-2.0-only**）をご確認ください。

## 互換性に関する補足

既存環境からのシームレスなアップグレード互換性を維持するため、以下の内部識別子は引き続き `NewLanVNC` を使用しています：

- サービス名：`NewLanVncEngine` / `NewLanVncTunnel`
- レジストリ：`HKCU/HKLM\Software\NewLanVNC`
- データディレクトリ：`%ProgramData%\NewLanVNC`、`%LOCALAPPDATA%\NewLanVNC`
- TLS 証明書 CN：`newlanvnc.local`
- C# 名前空間：`NewLanVnc` / `NewLanVncViewer`

## セキュリティ上の注意

- 信頼できる LAN 環境での利用を前提としています。サードパーティ製標準 VNC サーバー向けの平文モードは暗号化されません。
- 同梱の仮想ディスプレイドライバは SignPath 署名（Microsoft WHQL 署名ではない）であり、一部の企業向け EDR でブロックされる場合があります。
- 商用コード署名証明書は付属していません。社内へ広く配布する前に独自のコード署名およびセキュリティ評価を実施してください。
