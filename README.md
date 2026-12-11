<p align="center">
  <img src="src/AiroSharePlay.App/Assets/airoshareplay.svg" width="96" height="96" alt="AiroSharePlay logo">
</p>

<h1 align="center">AiroSharePlay</h1>

A clean, modern Windows 10/11 desktop app unifying **native Apple AirDrop (AWDL)** file sharing and a **standalone AirPlay Screen Mirroring & Audio receiver** inside a single `.NET 8` WPF application — **no external NekoDrop installation required**.

## Features

- **Nearby Drop (Built-in Native AirDrop)**
  - Bundled `AiroSharePlayService`, AirDrop Python engine (`engines\airdrop\`), Bluetooth LE wake beacon (`engines\scripts\airdrop-beacon.ps1`), and AWDL/Wi-Fi runtime — no separate NekoDrop setup needed.
  - Animated **Radar Scanner** view (concentric guide rings, breathing center halo, staggered circular sonar ripples, and orbiting device nodes) plus **List** view.
  - Drag-and-drop files onto any device node, `Ctrl+V` clipboard file staging, inline Accept/Decline offers, live progress tracking, and Quick Auto-Accept toggle.
  - Clear status banners for **Enable AirDrop Service** (1-click UAC install when running Portable), Bluetooth off warnings, and Contacts Only hints.
- **AirPlay Screen Mirroring & Audio**
  - Standalone native Edge `WebView2` viewer window (`AirPlayWindow`) — no external browser tabs and no AppContainer loopback blocks.
  - Auto-enabled AAC-ELD / ALAC audio (`--autoplay-policy=no-user-gesture-required`) with minimal **Audio** and **Stop** overlay controls (`F11` / `Esc` / double-click for fullscreen).
  - Low-latency H.264 pipeline: direct `VideoDecoder.output` WebGL2 GPU texture rendering (2D fallback), OpenSSL `libcrypto-3.dll` AES-128 CTR/CBC decryption, async WebSocket burst writer with atomic GOP replay, automatic aspect-ratio fit (`FitVideoSize`), and instant window close on **Stop** or mobile disconnect.
- **Themes, Single-Instance & Tray**
  - Dark, Light, and Follow-Windows theme modes with Windows 11 DWM rounded dark/light title bars.
  - Single-instance tray icon that brings the main window cleanly to front on re-launch.

## Download & Install (Windows 10 / 11 x64)

Download from the [GitHub Releases](https://github.com/asepsayyad007/AiroSharePlay/releases) page:

- **Installer (`AiroSharePlay-Setup-v<version>-win-x64.exe`) — Recommended:**
  Installs to `C:\Program Files\AiroSharePlay`, registers & starts built-in `AiroSharePlayService`, trusts & installs the `winawdl_regproxy.inf` driver package, provisions a dedicated `tap0901` adapter for Concurrent Wi-Fi, configures Windows Firewall rules (AirDrop & AirPlay + bundled Python), adds Start Menu & Desktop shortcuts, and registers clean uninstallation under Windows Installed Apps.
- **Portable (`AiroSharePlay-Portable-v<version>-win-x64.exe`):**
  Single self-extracting executable—double-click to run immediately without installing. AirPlay works out of the box; click **Enable AirDrop Service** (or **Repair AirDrop Service**) once to install the built-in system service into `%ProgramData%\AiroSharePlay\Service`, register the AWDL driver & TAP adapter, and configure Windows Firewall rules.
- **Portable Archive (`AiroSharePlay-v<version>-win-x64.zip`):**
  Unzipped application directory with `SHA256SUMS.txt` verification hashes.

## Requirements

- Windows 10 / 11 (x64) with Microsoft Edge WebView2 Runtime (built into modern Windows 10/11).
- Self-contained: AirPlay, AirDrop engine (`engines\airdrop\`), BLE wake beacon, `AiroSharePlayService.exe`, and runtime assets are bundled directly into AiroSharePlay — **no external NekoDrop installation required**.

## Build, Test & Package Locally

```powershell
# Build Release (App + Service + Engines) into ./dist
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1

# Run unit, AirPlay RTSP/GOP/POST /stop, AiroSharePlayService, and UI self-tests
powershell -ExecutionPolicy Bypass -File .\scripts\test.ps1

# Package Portable EXE, Setup Installer EXE, Portable ZIP & SHA256SUMS into ./release
powershell -ExecutionPolicy Bypass -File .\scripts\package.ps1

# Launch AiroSharePlay
powershell -ExecutionPolicy Bypass -File .\scripts\run.ps1
```

## Releases & CI

- `.github/workflows/ci.yml`: Runs Solution build, `.NET` unit/RTSP tests, `airplay-bridge.py --selftest`, `AiroSharePlayService --selftest`, WebSocket GOP + `POST /stop` tests, and `--ui-selftest` on every push and pull request.
- `.github/workflows/release.yml`: Triggered on `v*` tag pushes (or `workflow_dispatch`) — builds, tests, packages `AiroSharePlay-Portable-v<version>-win-x64.exe`, `AiroSharePlay-Setup-v<version>-win-x64.exe`, `AiroSharePlay-v<version>-win-x64.zip`, and `SHA256SUMS.txt`, and publishes a formatted GitHub Release page using the matching section of [CHANGELOG.md](CHANGELOG.md).

## License

GNU General Public License v3.0 — see [LICENSE](LICENSE) and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
