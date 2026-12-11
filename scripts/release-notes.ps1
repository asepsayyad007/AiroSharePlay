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

$changelog = (Get-Content -LiteralPath (Join-Path $root 'CHANGELOG.md') -Raw).Replace("`r`n", "`n")
$escaped = [regex]::Escape($tag)
$m = [regex]::Match($changelog, "(?ms)^## $escaped\s*\n(.*?)(?=^## v|\z)")
$section = if ($m.Success) { $m.Groups[1].Value.Trim() } else { "Release $tag of **AiroSharePlay**." }

$sumPath = Join-Path $root 'release\SHA256SUMS.txt'
$sums = if (Test-Path $sumPath) { (Get-Content -LiteralPath $sumPath -Raw).Trim() } else { "(Run scripts/package.ps1 to generate checksums)" }

$notes = @'
# AiroSharePlay __TAG__

Unified **native Apple AirDrop (AWDL)** and **low-latency AirPlay Screen Mirroring & Audio** desktop app for Windows 10/11 (x64) — **self-contained, no external NekoDrop installation required**.

## What's New in __TAG__
__SECTION__

## Downloads
| Package | Recommended For | Notes |
|---|---|---|
| `AiroSharePlay-Setup-__TAG__-win-x64.exe` | Most users (Full Install) | Installs to `C:\Program Files\AiroSharePlay`, registers built-in `AiroSharePlayService`, trusts & adds `winawdl_regproxy.inf` driver, provisions `tap0901` Concurrent Wi-Fi adapter, configures Windows Firewall rules (AirDrop & AirPlay), creates Start Menu & Desktop shortcuts, and registers clean uninstallation. |
| `AiroSharePlay-Portable-__TAG__-win-x64.exe` | Zero-install portable run | Single self-extracting executable; AirPlay works immediately and AirDrop (service, driver cert, TAP adapter & firewall rules) can be enabled with 1 click (**Enable AirDrop Service**). |
| `AiroSharePlay-__TAG__-win-x64.zip` | Manual extraction | Standard ZIP archive of the staged release folder. |

## SHA-256 Checksums
```text
__SUMS__
```
'@.Replace('__TAG__', $tag).Replace('__SECTION__', $section).Replace('__SUMS__', $sums)

$dir = Split-Path -Parent $OutFile
if (-not [string]::IsNullOrWhiteSpace($dir)) {
    New-Item -ItemType Directory -Force $dir | Out-Null
}
Set-Content -LiteralPath $OutFile -Value $notes -Encoding UTF8
Write-Host "Generated $OutFile"
