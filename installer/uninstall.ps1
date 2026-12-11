param([string]$Target = $PSScriptRoot)
$ErrorActionPreference = 'Stop'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $p = Start-Process powershell.exe -Verb RunAs -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -Target `"$Target`"" -Wait -PassThru
    exit $p.ExitCode
}

Get-Process -Name 'AiroSharePlay' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

foreach ($rule in @('AiroSharePlay AirPlay TCP', 'AiroSharePlay AirPlay UDP')) {
    Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue
}

foreach ($lnk in @(
    (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\AiroSharePlay.lnk'),
    (Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory')) 'AiroSharePlay.lnk')
)) {
    if (Test-Path $lnk) { Remove-Item -LiteralPath $lnk -Force -ErrorAction SilentlyContinue }
}

Remove-Item -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AiroSharePlay' -Force -ErrorAction SilentlyContinue

# Remove Target cleanly in a detached cmd after this script exits
$cmd = "timeout /t 1 /nobreak >nul & rmdir /s /q `"$Target`""
Start-Process cmd.exe -WindowStyle Hidden -ArgumentList "/c $cmd"
