# AiroSharePlay

A clean, modern Windows 10/11 desktop app unifying **native Apple AirDrop (AWDL)** file sharing and a **standalone AirPlay Screen Mirroring & Audio receiver** inside a single `.NET 8` WPF interface.

## Features

- **Nearby Drop (Native AirDrop)**
  - Animated NekoDrop-style **Radar Scanner** view (concentric guide rings, breathing hub halo, sweeping beam, staggered sonar ripples, and orbiting device nodes) plus **List** view.
  - Drag-and-drop files directly onto any device node, `Ctrl+V` clipboard file staging, inline Accept/Decline offers, progress tracking, and Quick Auto-Accept toggle.
  - Clear Bluetooth beacon status banner when Windows Bluetooth is turned off or when nearby devices are set to Contacts Only.
- **AirPlay Screen Mirroring & Audio**
  - Standalone native Edge `WebView2` viewer window (`AirPlayWindow`) — no external browser tabs and no AppContainer loopback blocks.
  - Automatically opens on connect, fits the mobile screen's aspect ratio (`FitVideoSize`), supports `F11` / `Esc` fullscreen, plays synced AAC-ELD / ALAC audio, and closes automatically when mirroring ends on mobile.
  - Buffered GOP keyframe + P-frame replay (`ViewerServer`) with exclusive Windows socket binding (`SO_EXCLUSIVEADDRUSE`) prevents port conflicts and startup macroblock artifacts.
- **Themes & System Tray**
  - Dark, Light, and Follow-Windows theme modes with Windows 11 DWM rounded dark/light title bars.
  - Single-instance tray icon for background AirPlay & AirDrop listening.

## Requirements

- Windows 10 / 11 (x64) with Microsoft Edge WebView2 Runtime (built into modern Windows 10/11).
- Self-contained: AirPlay, the native AirDrop Python engine (`engines\airdrop\`), Python + crypto dependencies, and `AiroSharePlayService` are built directly into **AiroSharePlay** — **no external NekoDrop installation required**.
- Run the **Setup** installer (`AiroSharePlay-Setup-v<version>-win-x64.exe`) to register `AiroSharePlayService` automatically, or click **Enable AirDrop Service** inside the **Portable** app when using native AWDL AirDrop.

## Build, Test & Run Locally

```powershell
# Build Release into ./dist
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1

# Run unit, AirPlay RTSP/GOP, and offscreen WPF UI self-tests
powershell -ExecutionPolicy Bypass -File .\scripts\test.ps1

# Package portable ZIP + SHA256SUMS into ./release
powershell -ExecutionPolicy Bypass -File .\scripts\package.ps1

# Launch AiroSharePlay
powershell -ExecutionPolicy Bypass -File .\scripts\run.ps1
```

## Releases & CI

- `.github/workflows/ci.yml`: Runs builds, `.NET` unit/RTSP tests, Python `airplay-bridge.py --selftest`, WebSocket GOP replay tests, and `--ui-selftest` on every push and pull request.
- `.github/workflows/release.yml`: Automatically builds, tests, packages `AiroSharePlay-v<version>-win-x64.zip` + `SHA256SUMS.txt`, and publishes a GitHub Release on `v*` tag pushes, manual dispatch, or commits to `main` when `VERSION` introduces a new unreleased version.

## License

GNU General Public License v3.0 — see [LICENSE](LICENSE) and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
