<div align="center">

# SpanScreen

**Single-EXE · Dual-Role · Single-Port (`TCP 16000`) TLS 1.2 LAN Remote Desktop, Multi-Screen Collaboration & AI App Sharing**

[![Version](https://img.shields.io/badge/version-v7.0.0-2563EB.svg)](https://github.com/leonldo1/SpanScreen/releases/tag/v7.0.0)
[![License](https://img.shields.io/badge/license-GPL--2.0--only-16A34A.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0EA5E9.svg)](#prerequisites)
[![Runtime](https://img.shields.io/badge/.NET%20Framework-4.8-7C3AED.svg)](#prerequisites)
[![Self-Tests](https://img.shields.io/badge/self--tests-15%2F15%20passing-10B981.svg)](#testing--quality-gates)

[简体中文](README.md) | [繁體中文](README.zh-TW.md) | **English** | [日本語](README.ja.md)

</div>

---

## Feature Overview

SpanScreen merges both **host (agent)** and **controller (viewer)** into a single ~5.37 MB portable executable (`SpanScreen.exe`). All traffic is multiplexed over **one port (default TCP `16000`)** via TLS 1.2 + 10 SNI sub-channels—zero extra firewall ports required:

| Mode / Capability | Summary | Key Architecture & Highlights |
|---|---|---|
| **Remote Desktop & Read-Only Sub-Screen** | Start host assistance or take over a LAN desktop securely | Embedded modified TightVNC 2.8.88 engine + custom C# RFB client (Tight with dynamic quality / ZRLE / Hextile / Raw / CopyRect); 64-bit desktop support up to **16384px per side / 36M total pixels** (dual 4K+); visual sub-screen region picker; optional plaintext mode for standard VNC servers |
| **Chat, Clipboard & Bidirectional Drag-and-Drop** | Cross-machine chat, clipboard sync, and file/folder drag-and-drop | Up to **4 GiB** per file; drag-in to remote windows, reverse drag-out back to local desktop, empty directory preservation; dual-end confirmation for **45 high-risk extensions** & >10 MiB files + NTFS Mark-of-the-Web (`Zone.Identifier`) on extracted archives |
| **Extended Display** | Use a peer PC as a secondary high-DPI monitor | Virtual-Display-Driver 24.12.24-x64 + DXGI Desktop Duplication + Media Foundation H.264 encode/decode + RFB region relay fallback + automatic orphaned virtual display cleanup on startup |
| **Multi-Screen Collaboration** | Independent desktops, software KVM edge crossing & floating proxy windows | Keeps each PC's own desktop & wallpaper intact; 4-edge cursor crossing with heterogeneous multi-monitor geometry support; hidden VDD stage + bidirectional H.264 floating proxy windows with resize cursors, taskbar icons, per-dialog DPI boost, local IME composition & drag-back return |
| **Single-App AI Sharing (`--peer` CLI & `--mcp`)** | Lend a single AI/office app window to a colleague without exposing your desktop | Per-process window sharing (with same-process popups) + 3s local-input yield guard; zero-config built-in `SpanScreen.exe --peer` CLI (**20 subcommands**, UTF-8 JSON, **no third-party AI config edits needed**) + `SpanScreen.exe --mcp` dynamic MCP stdio bridge (**14 `spanscreen_peer_*` tools**); strict single-directory sandbox on borrower |
| **Bidirectional Remote Meeting Audio** | Join online meetings on a speakerless/micless host using your laptop's audio | Available inside the remote control window; 48 kHz stereo WASAPI Loopback downlink + 48 kHz mono mic uplink injected via host virtual audio cable (VB-Cable / VoiceMeeter); anti-feedback loop guard, low-latency jitter ring buffer & auto-recovery on hot-plug |

This repository contains the **v7.0.0** source code (`SpanScreen.exe`), licensed under **GPL-2.0-only**. See [docs/CHANGELOG.md](docs/CHANGELOG.md) for full release notes.

## Repository Layout

```text
src/
├─ app/       # Unified entry point, workbench UI, settings, tray, self-tests & build scripts (build.rsp / build.bat)
├─ viewer/    # Controller: RFB client, remote window, chat & drag-drop, virtual display driver, extended display
├─ agent/     # Host: SYSTEM service, TLS 1.2 10-channel SNI tunnel, engine extractor, session helper, audit logs
├─ collab/    # Multi-screen collaboration: software KVM, hidden virtual stage, floating proxy windows & H.264 streaming
├─ appshare/  # Single-app AI sharing: window host, borrower WorkDir sandbox executor, --peer CLI & dynamic MCP server
└─ audio/     # Bidirectional remote meeting audio: WASAPI loopback capture, virtual mic injection & security gates
docs/         # Changelog and user manual
```

`src/app/build.rsp` is the authoritative build manifest compiling **144 C# source files** (`app`: 10, `viewer`: 59, `agent`: 47, `collab`: 12, `appshare`: 10, `audio`: 6) along with embedded engine, native DLL, and virtual display driver resources.

## Prerequisites

- Windows 10/11 x64
- .NET Framework 4.8 Runtime / Reference Assemblies
- .NET SDK 8 (provides Roslyn `csc.dll`; falls back automatically to inbox `.NET Framework 4.8 csc.exe` if absent)
- Optional: NuGet package `microsoft.netframework.referenceassemblies.net48` 1.0.3
- Optional: VS 2022 Build Tools with C++ Desktop workload (only needed to rebuild the two native DLLs)

Override default tool paths via environment variables if needed:

```bat
set NET48_REF=C:\path\to\v4.8
set DOTNET_CSC=C:\path\to\Roslyn\bincore\csc.dll
```

## Build

```bat
cd src\app
build.bat
```

Output binary: `src\app\dist\SpanScreen.exe` (ignored by `.gitignore`).

Native DLL sources live in `src\viewer\tests\dxgi_probe\`:

- `NlvDxgiCapture.cpp` + `build_dll.bat`
- `NlvH264Decoder.cpp` + `build_decdll.bat`

Build them from the *x64 Native Tools Command Prompt for VS 2022*, or set `VS_VCVARS` to point to `vcvars64.bat`.

## Testing & Quality Gates

```powershell
cd src\app
powershell -ExecutionPolicy Bypass -File tests\run_selftests.ps1
python ..\agent\tests\check_shared_policy.py
powershell -ExecutionPolicy Bypass -File tests\workbench_smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\ext_consent_smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\chat_smoke.ps1
powershell -ExecutionPolicy Bypass -File tests\invite_smoke.ps1
```

- `run_selftests.ps1` runs **15 offline CLI self-tests** covering Tight decoding, clipboard, VDD packaging, engine extraction, TLS/protocol checks, H.264 decoding, icons, UI, workbench, viewer window, invite parsing, assist expiry, multi-screen collaboration, AI app sharing, and bidirectional audio.
- `check_shared_policy.py` statically verifies that host and viewer share the exact same **45 high-risk file extensions** and **10 MiB confirmation threshold**.

## Security Architecture & Boundaries

- **TLS 1.2 & Mandatory TOFU Pinning**: All 10 channels multiplex over port `16000` with TLS 1.2. The host private key (`tunnel.pfx`) is protected by a per-machine random passphrase encrypted via Windows `DPAPI (LocalMachine)`. First connections across Remote Desktop, Collaboration, and App Sharing require TOFU fingerprint verification (with offline invite-link/text fingerprint matching), and rejecting a changed certificate immediately halts auto-reconnect loops.
- **Least Privilege & Privileged Directory Hardening**: The desktop UI always runs non-elevated (preserving Explorer OLE drag-and-drop), elevating short-lived helper processes only for service/driver operations. Privileged folders (`engine`, `logs`, `vdd`) recursively sanitize ownership and explicit DACLs against low-privilege pre-creation. Extended-display video and RFB fallback relays require a 32-byte one-time loopback handshake token with a 2-second deadline.
- **File & Clipboard Defense-in-Depth**: Dual-end confirmation for 45 high-risk extensions and >10 MiB transfers (async non-blocking + single-flight anti-stacking), `..` + trailing-space traversal fixes, Unicode RLO spoofing sanitization, single-use filename-bound reverse-pull grants, and 5,000-entry / 2 GiB directory archive limits with per-file NTFS Mark-of-the-Web (`Zone.Identifier`).
- **AI App Sharing Sandbox**: `SandboxPathGuard` locks borrower access to one chosen `WorkDir` (blocking `..`, sibling-prefix bypass, UNC/device prefixes, NTFS ADS, and symlinks/junctions). `AllowExec` defaults to `false` and blocks 46 script interpreters/system shells even when enabled. An atomic `guiConfirmLock` blocks all AI mouse/keyboard injection while any security prompt is open (preventing AI self-approval), and pausing/disconnecting immediately cancels open prompts and long-running tasks.
- **Remote Audio Security Gates**: Requires an active, VNC-password-authenticated remote session and an unlocked desktop; terminates audio immediately when all VNC sessions disconnect or the screen locks; hard-whitelists virtual audio cables on the protocol layer (never plays out through host physical speakers); displays an always-on-top disconnect banner on the host. Designed for unattended meeting hosts—no extra host consent popup is required once all gates are satisfied.
- **Operational Audit Logging**: Emits 19 structured JSONL audit event types under `%ProgramData%\NewLanVNC\logs\audit.log` for lightweight operations troubleshooting (not a cryptographic hash-chained forensic log).

## Third-Party Components & License

- **TightVNC Server 2.8.88** (`GPL-2.0`): Modified host engine (namespace isolation + UAC secure-desktop hang fixes). Complete corresponding source is bundled at `src/agent/engine-src/tightvnc-2.8.88-newlanvnc-src.zip`; see [src/agent/engine-src/MODIFICATIONS.txt](src/agent/engine-src/MODIFICATIONS.txt).
- **Virtual-Display-Driver 24.12.24-x64** (`MIT`): Virtual display driver only; see `src/viewer/vendor/vdd-24.12.24-x64/LICENSE.txt` and `NOTICE.txt`.
- DXGI, Media Foundation, DisplayConfig, WASAPI (Core Audio), and UI Automation are standard public Windows APIs.

Full notices are in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Root [LICENSE](LICENSE) contains the full **GPL-2.0-only** text.

## Compatibility Notes

For backward compatibility with existing installations and service registrations, internal identifiers continue to use `NewLanVNC`:

- Services: `NewLanVncEngine` / `NewLanVncTunnel`
- Registry: `HKCU/HKLM\Software\NewLanVNC`
- Data directories: `%ProgramData%\NewLanVNC`, `%LOCALAPPDATA%\NewLanVNC`
- TLS certificate CN: `newlanvnc.local`
- C# namespaces: `NewLanVnc` / `NewLanVncViewer`

## Security Notices

- Intended for **trusted LAN environments**; plaintext VNC mode (for third-party VNC servers) is unencrypted.
- The bundled Virtual Display Driver is SignPath-signed (not Microsoft WHQL) and may trigger strict enterprise EDR policies.
- No commercial code-signing certificate is included; sign and evaluate binaries before wide enterprise deployment.
