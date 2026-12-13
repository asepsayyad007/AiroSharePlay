<p align="center">
  <img src="src/AiroSharePlay.App/Assets/airoshareplay.svg" width="96" height="96" alt="AiroSharePlay Logo">
</p>

<h1 align="center">AiroSharePlay</h1>

<p align="center">
  <strong>Native Apple AirDrop (AWDL) &amp; Low-Latency AirPlay Receiver for Windows 10 / 11</strong>
</p>

<p align="center">
  A clean, fast, 100% self-contained <code>.NET 8</code> WPF desktop application combining bidirectional Apple AirDrop file transfers and standalone Screen Mirroring &amp; AirPlay Audio in one native Windows experience — zero external software required.
</p>

<p align="center">
  <a href="https://github.com/asepsayyad007/AiroSharePlay/releases/latest">
    <img src="https://img.shields.io/github/v/release/asepsayyad007/AiroSharePlay?style=for-the-badge&color=6C5CE7" alt="Latest Release">
  </a>
  <a href="https://github.com/asepsayyad007/AiroSharePlay/actions/workflows/ci.yml">
    <img src="https://img.shields.io/github/actions/workflow/status/asepsayyad007/AiroSharePlay/ci.yml?branch=main&style=for-the-badge&label=CI" alt="CI Status">
  </a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D4?style=for-the-badge&logo=windows" alt="Platform Windows 10/11 x64">
  <a href="LICENSE">
    <img src="https://img.shields.io/badge/License-GPL--3.0-22C55E?style=for-the-badge" alt="License GPL-3.0">
  </a>
</p>

<p align="center">
  <a href="https://github.com/asepsayyad007/AiroSharePlay/releases/download/v1.0.25/AiroSharePlay-Setup-v1.0.25-win-x64.exe">
    <img src="https://img.shields.io/badge/Download%20Installer-v1.0.25%20(.exe)-4F8BFF?style=for-the-badge&logo=windows" alt="Download Windows Installer">
  </a>
  <a href="https://github.com/asepsayyad007/AiroSharePlay/releases/download/v1.0.25/AiroSharePlay-Portable-v1.0.25-win-x64.exe">
    <img src="https://img.shields.io/badge/Download%20Portable-v1.0.25%20(.exe)-1E293B?style=for-the-badge&logo=windows" alt="Download Portable EXE">
  </a>
  <a href="https://github.com/asepsayyad007/AiroSharePlay/releases/latest">
    <img src="https://img.shields.io/badge/Release%20Page-Latest%20Build-6C5CE7?style=for-the-badge&logo=github" alt="Latest Release Page">
  </a>
</p>

---

## Download (Latest Build: `v1.0.25`)

> [!TIP]
> **Quick Download:** Get the **[Windows Setup Installer (`AiroSharePlay-Setup-v1.0.25-win-x64.exe`)](https://github.com/asepsayyad007/AiroSharePlay/releases/download/v1.0.25/AiroSharePlay-Setup-v1.0.25-win-x64.exe)** *(recommended for most users)* or browse all assets and release notes on the **[Latest Release Page](https://github.com/asepsayyad007/AiroSharePlay/releases/latest)**.

| Package | Direct Download (`v1.0.25`) | Best For | What's Included |
| :--- | :--- | :--- | :--- |
| **Setup Installer** *(Recommended)* | [**Download Installer (`.exe`)**](https://github.com/asepsayyad007/AiroSharePlay/releases/download/v1.0.25/AiroSharePlay-Setup-v1.0.25-win-x64.exe) | Most users | Installs to `C:\Program Files\AiroSharePlay`, registers & starts `AiroSharePlayService`, trusts & adds `winawdl_regproxy.inf`, creates `tap0901`, configures Windows Firewall (`AirDrop`, `AirPlay`, `mDNS`, `Clipboard` & `Python`), bundles `shortcuts/` & `docs/`, adds Start Menu/Desktop shortcuts & clean uninstaller. |
| **Portable Single EXE** | [**Download Portable (`.exe`)**](https://github.com/asepsayyad007/AiroSharePlay/releases/download/v1.0.25/AiroSharePlay-Portable-v1.0.25-win-x64.exe) | Zero-install portability | Self-extracting single `.exe` (`%LOCALAPPDATA%\AiroSharePlay\portable-v1.0.25`). AirPlay & Wi-Fi Clipboard work immediately; click **Enable AirDrop Service** once (UAC) to stage `C:\ProgramData\AiroSharePlay\Service` and provision driver trust, TAP adapter & firewall rules. |
| **Standalone ZIP** | [**Download Archive (`.zip`)**](https://github.com/asepsayyad007/AiroSharePlay/releases/download/v1.0.25/AiroSharePlay-v1.0.25-win-x64.zip) | Manual extraction | Full standalone folder alongside `shortcuts/`, `docs/`, `README.md`, and `SHA256SUMS.txt`. |

<details>
<summary>Verify Download Checksum (PowerShell)</summary>

```powershell
Get-FileHash .\AiroSharePlay-Setup-v1.0.25-win-x64.exe -Algorithm SHA256
# Compare against SHA256SUMS.txt on https://github.com/asepsayyad007/AiroSharePlay/releases/latest
```

</details>

---

## Key Capabilities

### Nearby Drop (Native Apple AirDrop over AWDL)
- **Completely Self-Contained Radio Stack:** Bundles `AiroSharePlayService`, the Python AirDrop engine (`src/engines/airdrop/`), Bluetooth Low Energy wake beacon (`src/engines/scripts/airdrop-beacon.ps1`), user-mode radio drivers, `awdld` + Wintun, and a WHCP-signed `tap0901` virtual bridge driver out of the box.
- **Interactive Radar Scanner & List Views:** Smooth sonar radar with breathing center hub, staggered circular ripples, orbiting Apple device nodes, and a compact List mode — both featuring setup hints when scanning for devices on **Everyone for 10 Minutes**.
- **Seamless Send & Receive Flow:**
  - Drag and drop files directly onto any nearby Apple device or stage files with `Ctrl+V` from clipboard.
  - Native Windows tray toast notification & sound alert when an iPhone, iPad, or Mac sends files, plus inline **Accept / Decline** cards and **Quick Auto-Accept** toggle.
  - Clear warning prompt with **Yes / No Retry** when a mobile recipient declines, times out, or drops a transfer.
  - Built-in self-healing banners (**Enable AirDrop Service**, **Repair AirDrop Service**, **Retry**, Bluetooth off prompt, and Contacts Only indicator).

### Standalone AirPlay Screen Mirroring & Audio
- **Dedicated Native Viewer (`AirPlayWindow`):** Streams inside an isolated Edge `WebView2` window — no browser tabs to juggle, automatic loopback proxy bypass, automatic aspect-ratio resizing (`FitVideoSize`), fullscreen toggle (`F11`, `Esc`, or double-click), and instant window closure when clicking **Stop** or stopping Screen Mirroring on mobile.
- **Hardware-Accelerated, Low-Latency Video:** Direct `VideoDecoder.output` rendering onto a zero-copy WebGL2 GPU texture presenter (Canvas 2D fallback), OpenSSL `libcrypto-3.dll` AES-128 CTR frame decryption, non-blocking async WebSocket frame queue, and atomic GOP replay on reconnect.
- **Auto-Enabled Audio:** Automatically unlocks AAC-ELD mirroring sound and lossless ALAC playback (`--autoplay-policy=no-user-gesture-required` + eager `AudioContext` resume) with clean, unobtrusive **Audio** and red **Stop** overlay buttons.

### Wi-Fi Clipboard & 2 Bundled iOS Shortcuts (`mDNS`)
- **Pre-Built, Apple-Signed Shortcuts Included:** Ships ready-to-import `shortcuts/Send to PC.shortcut` and `shortcuts/Copy from PC.shortcut` — install in 1 minute from the built-in QR code / Mobile Web page (`/shortcuts/*.shortcut`), via 1-click **Send Shortcuts via AirDrop**, or from the bundled `shortcuts/` folder.
- **All Content Types Over Local Wi-Fi:** Syncs URLs (auto-unwrapping webpage HTML / Messages links cleanly), plain text, Apple Messages `flat-rtfd` / Cocoa rich text bubbles, screenshots/images (PNG/JPEG/HEIC), and files between iPhone/iPad and Windows over an mDNS hostname (`<pc>-airo.local:47890`).
- **Guided Setup & Controls:** Beginner-friendly 3-step onboarding card in the **Clipboard** tab + Mobile Companion Portal, optional PIN/token protection, **Auto-Copy**, **Auto-Open Links**, **Auto-Capture PC Copies** toggle, and **Last 5** clipboard history — see the [Shortcuts Setup Guide](docs/SHORTCUTS_GUIDE.md).

### Native Windows Experience
- **Themes & Shell:** Dark, Light, and Follow-Windows theme switching with Windows 11 DWM title-bar styling.
- **Single-Instance & System Tray:** Re-launching brings the active window to front immediately; clean tray **Quit** returns the Wi-Fi card back to Windows' vendor driver.
- **About Page:** Built-in developer profile, release links, and stack overview.

---

## Requirements & Hardware Support

- **OS:** Windows 10 (build 19041+) or Windows 11 (`x64`)
- **Runtime:** `.NET 8 Desktop Runtime` *(already bundled inside self-contained GitHub Release installers)* and **Microsoft Edge WebView2 Runtime** *(preinstalled on modern Windows 10/11)*
- **AirPlay:** Works on any Windows PC connected via Ethernet or Wi-Fi on the same LAN as the Apple device
- **AirDrop (`AWDL`):** Supports **33 active PCIe Wi-Fi card profiles** (plus automatic upfront compatibility detection so unsupported laptops skip AirDrop service setup and clearly keep AirPlay active):
  - **Concurrent Mode *(Wi-Fi + AirDrop simultaneously)*:** Intel AX200 / AX201 / AX210 / AX211 / AX411 / Killer AX1650i–AX1690 / AX203 (`7740`) / 9560 (`Qu`/`QuZ`) / BE201 *(experimental)*, plus MediaTek MT7902 / MT7922 *(5 GHz Wi-Fi)* / MT7925 *(5 GHz Wi-Fi)*
  - **On-Demand Mode *(Windows keeps Wi-Fi normally; switches during transfer)*:** Realtek RTL8852CE / RTL8852BE *(experimental)* / RTL8922AE *(experimental)*, Intel BE200 *(experimental)*, MediaTek MT7921 / MT7927 *(experimental)*
  - **Not Supported for AirDrop *(AirPlay still works normally)*:** Qualcomm / Qualcomm Atheros (`WCN6855`, `WCN7850`, `QCA6390`, etc.), Broadcom (`BCM43xx`), Intel BE211 (`WH` radio) & Wi-Fi 7 CNVi (`8086:E440`/`E340`/`D340` or `7740` Wi-Fi 7), Intel `QnJ`/`SnJ`/`Ma` (`2720`/`2726`/`2729`), legacy Intel `9260`/`9560` (`2526`/`9DF0`/`A370`), other Realtek/MediaTek chips (`RTL8852AE`, `RTL8851BE`, `RTL8822CE`, `RTL8821CE`, `MT7663`, etc.), and USB Wi-Fi adapters

### Firewall Ports Provisioned Automatically
- **AirDrop (Link-Local `fe80::/64`):** `TCP 8771–8779, 18771–18779, 28771–28779` · `UDP 5353`
- **AirPlay & mDNS (`Any` local interface):** `TCP 7000–7010` · `UDP 7000–7010, 5353` · Bundled `python.exe` inbound allow rule
- **Wi-Fi Clipboard (`Any` local interface):** `TCP 47890` · `AiroSharePlay.exe` inbound allow rule

---

## Architecture & Repository Layout

```text
AiroSharePlay/
├── src/
│   ├── AiroSharePlay.App/        # WPF UI (MainWindow, AirPlayWindow WebView2 host, RadarCanvas, Themes)
│   ├── AiroSharePlay.Core/       # Process bridges (AirDropEngine, AirPlayEngine, ServiceBridge, Settings, Transfer helpers)
│   ├── AiroSharePlay.Service/    # LocalSystem Windows service (awdl0/radio Supervisor, Card/TAP/Firewall ServiceSetup)
│   └── engines/
│       ├── airdrop/              # Python AWDL AirDrop receiver, sender, mDNS, TLS identity & BLE integration
│       ├── airplay/              # Python RTSP/PlayFair receiver, mDNS responder & WebSocket/WebCodecs viewer
│       └── scripts/              # Windows WinRT BLE wake beacon script (airdrop-beacon.ps1)
├── runtime/                      # Self-contained binaries (python, pydeps, awdl, driver, radio, firmware, tap)
├── shortcuts/                    # Apple-signed .shortcut bundles (Send to PC & Copy from PC)
├── docs/                         # Beginner setup guides & release pages (SHORTCUTS_GUIDE.md, releases/)
├── tests/
│   └── AiroSharePlay.Tests/      # Unit, driver thumbprint, AirPlay RTSP/TEARDOWN, and transfer helper tests
├── scripts/
│   ├── build.ps1                 # Build solution and stage runtime + engines into ./dist
│   ├── test.ps1                  # Run full automated .NET, Python AirPlay/AirDrop, Service & UI self-tests
│   ├── package.ps1               # Compile Portable EXE, Setup Wizard EXE, ZIP, SHA256SUMS & RELEASE_NOTES
│   └── run.ps1                   # Launch staged ./dist build
└── .github/workflows/
    ├── ci.yml                    # Build & test pipeline on push / pull request to main
    └── release.yml               # Tag-triggered (v*) automated GitHub Release workflow
```

---

## Build, Test & Package Locally

```powershell
# 1. Build Release binaries & stage engines/runtime into .\dist
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1

# 2. Run all unit, RTSP handshake, GOP replay, POST /stop, service & UI self-tests
powershell -ExecutionPolicy Bypass -File .\scripts\test.ps1

# 3. Package Portable EXE, Setup Installer EXE, ZIP & SHA256SUMS into .\release
powershell -ExecutionPolicy Bypass -File .\scripts\package.ps1

# 4. Run locally
powershell -ExecutionPolicy Bypass -File .\scripts\run.ps1
```

> [!NOTE]
> `ci.yml` validates builds and tests on pushes and pull requests to `main`. Full GitHub Releases are published automatically by `release.yml` only when pushing a version tag (`v*`, e.g. `git push origin v1.0.25`) or running **Actions → Auto Release → Run workflow**.
> See full release notes and feature changelogs in [CHANGELOG.md](CHANGELOG.md) and [v1.0.25 Release Page](docs/releases/v1.0.25.md).

---

## Quick Troubleshooting

- **iPhone or Mac doesn't appear on Radar:** Switch AirDrop visibility on your Apple device to **Everyone for 10 Minutes**, ensure Bluetooth is enabled on your PC, or click **Scan Nearby**.
- **AirDrop banner shows "Repair AirDrop Service":** Click **Repair AirDrop Service** (UAC) once to re-verify the driver certificate, add `winawdl_regproxy.inf` to the Windows Driver Store, provision `tap0901`, and refresh firewall rules.
- **AirPlay PC not listed in iPhone Screen Mirroring:** Confirm your PC and iPhone are on the same local router/subnet (Ethernet + Wi-Fi on the same LAN is supported) and allow UDP `5353` + TCP `7000–7010` on Private/Public firewall profiles.
- **iPhone Shortcuts can't reach `.local`:** Allow *Local Network* access when iOS prompts, keep both devices off Guest Wi-Fi, or check **Clipboard → Manual Build / Advanced** for the LAN IP fallback — see [docs/SHORTCUTS_GUIDE.md](docs/SHORTCUTS_GUIDE.md).

---

## Developer

Created and maintained by **Asep Sayyad ([@asepsayyad007](https://github.com/asepsayyad007))** — [asepsayyad007.in](https://asepsayyad007.in/)

Other Windows tools by the author:
- **[AiroSync](https://apps.microsoft.com/detail/9MXVQTC36LTS)** — High-speed local Wi-Fi file transfers, universal clipboard sync, remote trackpad & PC control *(Microsoft Store)*
- **[AiroSpeedMonitor](https://apps.microsoft.com/detail/9P9LR6P69D8N)** — Real-time network bandwidth telemetry & floating Windows HUD *(Microsoft Store)*

---

## License

Released under the **GNU General Public License v3.0** — see [LICENSE](LICENSE) and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
