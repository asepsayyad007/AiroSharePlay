param(
    [string]$Target = "$env:ProgramFiles\AiroSharePlay",
    [string]$Version = '1.0.23',
    [switch]$Silent
)
$ErrorActionPreference = 'Stop'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $argStr = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$PSCommandPath`" -Target `"$Target`" -Version `"$Version`""
    if ($Silent) { $argStr += ' -Silent' }
    $p = Start-Process powershell.exe -Verb RunAs -ArgumentList $argStr -Wait -PassThru
    exit $p.ExitCode
}

$zip = Join-Path $PSScriptRoot 'payload.zip'
if (-not (Test-Path $zip)) { throw "Installer payload not found: $zip" }

Get-Process -Name 'AiroSharePlay','nekodrop' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500

New-Item -ItemType Directory -Force $Target | Out-Null
Expand-Archive -LiteralPath $zip -DestinationPath $Target -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'uninstall.ps1') -Destination (Join-Path $Target 'uninstall.ps1') -Force

# Allow AirPlay RTSP + mirror TCP/UDP ports across all Windows Firewall profiles
foreach ($rule in @(
    @{ Name = 'AiroSharePlay AirPlay TCP'; Proto = 'TCP'; Ports = @('7000-7010') },
    @{ Name = 'AiroSharePlay AirPlay UDP'; Proto = 'UDP'; Ports = @('7000-7010', '5353') }
)) {
    Get-NetFirewallRule -DisplayName $rule.Name -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue
    New-NetFirewallRule -DisplayName $rule.Name -Direction Inbound -Action Allow -Protocol $rule.Proto -LocalPort $rule.Ports -Profile Any -Enabled True | Out-Null
}

# Start Menu and Desktop shortcuts
$exe = Join-Path $Target 'AiroSharePlay.exe'
$wsh = New-Object -ComObject WScript.Shell
$startMenuDir = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs'
foreach ($lnkPath in @(
    (Join-Path $startMenuDir 'AiroSharePlay.lnk'),
    (Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory')) 'AiroSharePlay.lnk')
)) {
    $sc = $wsh.CreateShortcut($lnkPath)
    $sc.TargetPath = $exe
    $sc.WorkingDirectory = $Target
    $sc.Description = 'AiroSharePlay - AirDrop and AirPlay for Windows'
    $sc.Save()
}

# Register in Windows Installed Apps
$regKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AiroSharePlay'
New-Item -Path $regKey -Force | Out-Null
Set-ItemProperty -Path $regKey -Name 'DisplayName' -Value 'AiroSharePlay'
Set-ItemProperty -Path $regKey -Name 'DisplayVersion' -Value $Version
Set-ItemProperty -Path $regKey -Name 'Publisher' -Value 'asepsayyad007'
Set-ItemProperty -Path $regKey -Name 'InstallLocation' -Value $Target
Set-ItemProperty -Path $regKey -Name 'DisplayIcon' -Value $exe
Set-ItemProperty -Path $regKey -Name 'UninstallString' -Value "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$Target\uninstall.ps1`""
Set-ItemProperty -Path $regKey -Name 'NoModify' -Value 1 -Type DWord
Set-ItemProperty -Path $regKey -Name 'NoRepair' -Value 1 -Type DWord

Start-Process -FilePath $exe -WorkingDirectory $Target
if (-not $Silent) {
    Add-Type -AssemblyName PresentationFramework
    [System.Windows.MessageBox]::Show("AiroSharePlay $Version has been installed to $Target and launched.", "AiroSharePlay Setup", 'OK', 'Information') | Out-Null
}
