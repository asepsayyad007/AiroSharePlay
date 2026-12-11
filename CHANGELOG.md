# Changelog

## v1.0.21
### Highlights
- **Zero External NekoDrop Dependency:** Bundled `AiroSharePlayService.exe`, the AirDrop Python engine (`engines\airdrop\`), Bluetooth LE wake beacon (`engines\scripts\airdrop-beacon.ps1`), Python 3.12 runtime, crypto dependencies, and AWDL/Wi-Fi radio drivers directly into AiroSharePlay.
- **Smooth Low-Latency AirPlay Screencasting:** Direct `VideoDecoder.output` rendering onto a zero-copy WebGL2 GPU texture presenter (with `2d` fallback), OpenSSL AES-128 CTR (`libcrypto-3.dll`) + reusable `Aes128CbcDecryptor` audio decryption, non-blocking async WebSocket transmission queue (`_WsClient`), and Chromium WebView2 background-throttling opt-outs.
- **Streamlined AirPlay Viewer & Auto Audio:** Audio starts automatically via `--autoplay-policy=no-user-gesture-required` and eager `AudioContext` resume; overlay controls simplified to **Audio** and **Stop**, with immediate window closure when **Stop** is clicked (WebSocket + `POST /stop`) or when mirroring ends on mobile.
- **Cleaner Radar Scanner & Single-Instance UX:** Replaced the rotating triangle wedge with 4 smooth concentric circular sonar ripples, added multi-size application & tray icon (`airoshareplay.ico`), and wired single-instance reactivation (`Local\airoshareplay-show`) plus an in-app **Enable AirDrop Service** action.
- **Release Packaging & Setup Wizard:** Native C# GUI Installer (`AiroSharePlay-Setup-v1.0.21-win-x64.exe`, auto-registers `AiroSharePlayService`, Windows Firewall rules for AirPlay/mDNS, Start Menu/Desktop shortcuts, and `/uninstall` cleanup) alongside single-file Portable (`AiroSharePlay-Portable-v1.0.21-win-x64.exe`) and Portable ZIP builds.

## v0.1.1
- Added OpenSSL AES-128 CTR acceleration, WebCodecs latency tuning, auto-enabled WebView2 audio, simplified Stop/Audio viewer controls, circular radar ripples, and Portable/Setup EXE packaging.

## v0.1.0
- Initial public release of **AiroSharePlay**.
- Unified `.NET 8` WPF shell with Dark, Light, and System themes plus tray integration.
- Native AirDrop (`engine.py`) with animated Radar Scanner, List view, drag-drop/`Ctrl+V` file staging, and Bluetooth beacon diagnostics.
- Built-in AirPlay Screen Mirroring & Audio receiver with standalone Edge `WebView2` viewer window, aspect-ratio fit, `F11` fullscreen, atomic GOP replay, and automatic window close on mobile stop.
