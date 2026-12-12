param(
    [string]$Version = '',
    [string]$OutFile = ''
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
}
$tag = if ($Version.StartsWith('v')) { $Version } else { "v$Version" }
if ([string]::IsNullOrWhiteSpace($OutFile)) {
    $OutFile = Join-Path $root 'release\RELEASE_NOTES.md'
}

$changelog = (Get-Content -LiteralPath (Join-Path $root 'CHANGELOG.md') -Raw -Encoding UTF8).Replace("`r`n", "`n")
$escaped = [regex]::Escape($tag)
$m = [regex]::Match($changelog, "(?ms)^## $escaped\s*\n(.*?)(?=^## v|\z)")
$section = if ($m.Success) { $m.Groups[1].Value.Trim() } else { "Release $tag of **AiroSharePlay**." }

$sumPath = Join-Path $root 'release\SHA256SUMS.txt'
$sums = if (Test-Path $sumPath) { (Get-Content -LiteralPath $sumPath -Raw).Trim() } else { "(Run scripts/package.ps1 to generate checksums)" }

$notes = @'
# AiroSharePlay __TAG__

Unified **native Apple AirDrop (AWDL)**, **low-latency AirPlay Screen Mirroring & Audio**, and **Wi-Fi Clipboard Sync with bundled Apple-signed iOS Shortcuts** for Windows 10/11 (x64) — **completely self-contained with zero external dependencies**.

## What's New in __TAG__
__SECTION__

## Quick Start for New Users
1. **Install or Run Portable:** Launch `AiroSharePlay-Setup-__TAG__-win-x64.exe` (recommended) or `AiroSharePlay-Portable-__TAG__-win-x64.exe`.
2. **AirDrop (`Nearby Drop`):** Set AirDrop on iPhone/iPad/Mac to **Everyone for 10 Minutes**, click **Enable AirDrop Service** once on Windows if prompted (supported Wi-Fi cards), then drag & drop or share files directly.
3. **AirPlay (`AirPlay Mirror`):** Keep both devices on the same LAN, open **Control Center → Screen Mirroring**, and tap your PC name — the standalone viewer & audio start automatically.
4. **Wi-Fi Clipboard & Shortcuts (`Clipboard`):** Scan the QR code with iPhone Camera (or click **Send Shortcuts via AirDrop**) to install the bundled `Send to PC.shortcut` and `Copy from PC.shortcut` — full guide in [`docs/SHORTCUTS_GUIDE.md`](https://github.com/asepsayyad007/AiroSharePlay/blob/__TAG__/docs/SHORTCUTS_GUIDE.md).

## Downloads
| Package | Recommended For | What's Inside |
| :--- | :--- | :--- |
| `AiroSharePlay-Setup-__TAG__-win-x64.exe` | **Most users** *(Full Install)* | Installs to `C:\Program Files\AiroSharePlay`, registers built-in `AiroSharePlayService`, trusts & adds `winawdl_regproxy.inf` driver, provisions `tap0901` Concurrent Wi-Fi adapter, configures Windows Firewall rules (`AirDrop`, `AirPlay`, `mDNS`, `Clipboard TCP 47890`), bundles `shortcuts\` & `docs\`, creates Start Menu / Desktop shortcuts, and registers clean uninstallation. |
| `AiroSharePlay-Portable-__TAG__-win-x64.exe` | **Zero-install portable run** | Single self-extracting executable (`%LOCALAPPDATA%\AiroSharePlay\portable-__TAG__`) containing the full app, bundled Apple-signed `.shortcut` files, and guides. AirPlay & Clipboard work immediately; AirDrop enables with 1 click (**Enable AirDrop Service**). |
| `AiroSharePlay-__TAG__-win-x64.zip` | **Manual extraction** | Full standalone archive of the staged build alongside `shortcuts\`, `docs\`, `README.md`, and `CHANGELOG.md`. |

## Verify Checksums (PowerShell)
```powershell
Get-FileHash .\AiroSharePlay-Setup-__TAG__-win-x64.exe -Algorithm SHA256
# Compare with SHA256SUMS.txt below:
```

```text
__SUMS__
```

---
*Full changelog: [CHANGELOG.md](https://github.com/asepsayyad007/AiroSharePlay/blob/__TAG__/CHANGELOG.md) · Project documentation: [README.md](https://github.com/asepsayyad007/AiroSharePlay/blob/__TAG__/README.md)*
'@.Replace('__TAG__', $tag).Replace('__SECTION__', $section).Replace('__SUMS__', $sums)

$dir = Split-Path -Parent $OutFile
if (-not [string]::IsNullOrWhiteSpace($dir)) {
    New-Item -ItemType Directory -Force $dir | Out-Null
}
Set-Content -LiteralPath $OutFile -Value $notes -Encoding UTF8
Write-Host "Generated $OutFile"
