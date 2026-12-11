# Changelog

## v0.1.1
- Replaced AirPlay viewer 2D canvas blitting with zero-copy WebGL2 GPU texture upload + `requestAnimationFrame` VSync presentation, tuned WebCodecs latency/shedding, and OpenSSL AES-128 CTR acceleration (`libcrypto-3.dll`).
- Auto-enabled WebView2 AirPlay audio (`--autoplay-policy=no-user-gesture-required` + automatic `AudioContext` resume) without requiring a click-to-enable prompt.
- Simplified AirPlay viewer overlay controls to **Audio** and **Stop**, with immediate window closure on Stop click via both WebSocket and `POST /stop`.
- Replaced the rotating triangle radar wedge with smooth circular concentric sonar ripples.
- Added native Windows **Portable** (`AiroSharePlay-Portable-v0.1.1-win-x64.exe`) and GUI **Setup** (`AiroSharePlay-Setup-v0.1.1-win-x64.exe`) executables with single-instance window activation.

## v0.1.0
- Initial public release of **AiroSharePlay**.
- Unified `.NET 8` WPF shell with Dark, Light, and System themes plus tray integration.
- Native AirDrop (`NekoDropService` + `airdrop/engine.py`) with animated Radar Scanner, List view, drag-drop/`Ctrl+V` file staging, and Bluetooth beacon diagnostics.
- Built-in AirPlay Screen Mirroring & Audio receiver with standalone Edge `WebView2` viewer window, aspect-ratio fit, `F11` fullscreen, atomic GOP replay, and automatic window close on mobile stop.
