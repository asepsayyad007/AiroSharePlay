# Changelog

## v1.0.24
### Wi-Fi Clipboard, iOS Shortcuts & Wi-Fi Compatibility Detection
- **Wi-Fi Clipboard Sync + 2 iOS Shortcuts (`Send to PC` & `Copy from PC`):** Added a local zero-admin TCP HTTP clipboard endpoint (`ClipboardServer`, default port `47890`, `TCP 47890` firewall rule provisioned automatically) and LAN mDNS responder (`MdnsResponder`, `<host>.local` + `_airoshareplay._tcp.local`) supporting text, links, RTF, images, and files across Wi-Fi without cloud relays.
- **Mobile Clipboard Automation & Last-5 History:** Added Windows `WM_CLIPBOARDUPDATE` monitoring (`ClipWatch` + concealed password-manager exclusion), configurable Settings toggles (**Auto-copy incoming items**, **Auto-open incoming links in browser**, **Auto-capture PC Ctrl+C copies**), persistent **Last 5** clipboard history cards (`Copy`, `Open`, `Clear`), interactive QR code (`QrCodeGenerator`) + mobile Safari companion page, and optional **Send to PC / Copy from PC iCloud Shortcut** URL integration.
- **Upfront Hardware Compatibility Scanner (`WifiCompatibility`):** Evaluates internal PCIe/CNVi and USB Wi-Fi adapters directly from Windows device IDs (`SetupDi` + network class matching) against all 33 supported Intel, Realtek, and MediaTek AWDL profiles alongside known incompatible chipsets (Qualcomm/Atheros, Broadcom, unsupported Realtek `8852AE`/`8851BE`/`8822CE`/`8821CE`, unported Intel `QnJ`/`SnJ`/`Ma`/Wi-Fi 7 CNVi/`BE211`/legacy `9260`/`9560`, unsupported MediaTek `MT76xx`, and USB Wi-Fi adapters).
- **Clear AirDrop Incompatibility Warnings (No Misleading Prompts):** When no compatible Wi-Fi card is present, the Nearby Drop view and Settings panel immediately display the detected card name, hardware ID, exact reason AirDrop cannot run on it, skip the `Enable AirDrop Service` UAC prompt, and confirm that **AirPlay Screen Mirroring & Audio remain fully usable** over Wi-Fi or Ethernet (with a one-click jump to **AirPlay Mirror**).
- **Capability Notes for Supported Limited Cards:** Cards that run On-Demand only (`RTL8852CE`, `RTL8852BE`, `RTL8922AE`, `MT7921`, `MT7927`, `BE200`) or 5 GHz Concurrent (`MT7902`, `MT7922`, `MT7925`) now surface mode notes in Settings alongside a **Re-check** button.
- **Smart Setup Installer Behavior:** `AiroSharePlay-Setup` automatically probes `--check-wifi-json` after extracting files and skips installing the AirDrop service/driver stack on incompatible laptops while keeping AirPlay firewall rules and desktop shortcuts configured.

## v1.0.23
### Full Self-Contained Bundle & Release Packaging
- **Complete Repository Runtime Bundle:** Included the full self-contained `runtime\` payload (`python\`, `pydeps\`, `awdl\`, `driver\`, `radio\`, and `tap\`) directly in the source repository so tag-triggered CI builds (`v*`) produce batteries-included Portable, Setup, and ZIP installers automatically.
- **Self-Contained AirDrop Service & Driver Provisioning:** Includes automated driver certificate trust verification, `winawdl_regproxy.inf` Driver Store installation, `tap0901` adapter provisioning, ACL-protected `C:\ProgramData\AiroSharePlay\Service` staging, complete AirDrop/AirPlay/Python Windows Firewall configuration, incoming transfer tray notifications, mobile-decline retry warning prompts, and Radar setup hints.

## v1.0.22
### Fixes & Self-Contained AirDrop Provisioning
- **True Standalone Driver & Cert Setup:** Fixed `0x00000109` (`CERT_E_UNTRUSTEDROOT`) failure on clean Windows machines. `AiroSharePlayService.exe --install-service` verifies `winawdl_regproxy.cat` & `winawdl_regproxy.dll` signatures, trusts the bundled public driver signing certificate into `LocalMachine\Root` & `TrustedPublisher`, and adds `winawdl_regproxy.inf` to the Windows Driver Store (`pnputil /add-driver`) with clean rollback on uninstall.
- **Bundled TAP-Windows NDIS6 (`tap0901`) Runtime:** Included Microsoft WHCP-signed `tap0901` + `tapinstall.exe` (~600 KB) inside `runtime\tap\` so Concurrent Wi-Fi beside AirDrop automatically provisions a dedicated DHCP virtual adapter without third-party VPN installers.
- **Portable Service Staging & File Lock Fix:** Portable `--install-service` now stages `AiroSharePlayService` + `awdl`/`driver`/`radio`/`tap` into ACL-hardened `%ProgramData%\AiroSharePlay\Service`, preventing `LocalSystem` file locks inside `%LOCALAPPDATA%\AiroSharePlay\portable-*` across Portable updates.
- **Complete AirDrop + AirPlay Firewall Provisioning:** Configures Windows Firewall Allow rules for AirDrop (`TCP 8771-8779, 18771-18779, 28771-28779`, `UDP 5353` over `fe80::/64`), AirPlay (`TCP 7000-7010`, `UDP 7000-7010, 5353`), and bundled `python.exe` (clearing conflicting Block rules).
- **Transfer UX, Notifications & Radar Guidance:** Fixed `id`/`done`/`total` send/receive progress mapping against `engine.py`, added a mobile-decline warning dialog with **Yes/No Retry** confirmation, added native Windows tray notifications + chime when an Apple device sends incoming files, and added the **"Everyone for 10 Minutes"** setup note to the Radar scanner view.
- **Actionable Radio Error & Repair Banner + Proxy Bypass:** Surfaced radio/driver errors cleanly in the main UI with 1-click **Repair AirDrop Service** and **Retry** controls, and added `--proxy-bypass-list=<-loopback>;localhost;127.0.0.1` to `AirPlayWindow` plus **About** showcase (`AiroSync` & `AiroSpeedMonitor`).

## v1.0.21
### Highlights
- **Fully Self-Contained AirDrop Service & Runtime:** Bundled `AiroSharePlayService.exe`, the AirDrop Python engine (`engines\airdrop\`), Bluetooth LE wake beacon (`engines\scripts\airdrop-beacon.ps1`), Python 3.12 runtime, crypto dependencies, and AWDL/Wi-Fi radio drivers directly into AiroSharePlay.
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
