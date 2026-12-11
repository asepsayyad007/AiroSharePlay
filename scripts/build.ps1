param([ValidateSet('Debug','Release')][string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'dist'

Write-Host "Building AiroSharePlay ($Configuration)..."
dotnet build (Join-Path $root 'AiroSharePlay.sln') -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$appOut = Join-Path $root "src\AiroSharePlay.App\bin\$Configuration\net8.0-windows"
New-Item -ItemType Directory -Force $out | Out-Null
Copy-Item -Path (Join-Path $appOut '*') -Destination $out -Recurse -Force

$enginesDest = Join-Path $out 'engines\airplay'
New-Item -ItemType Directory -Force $enginesDest | Out-Null
Copy-Item -Path (Join-Path $root 'src\engines\airplay\*') -Destination $enginesDest -Recurse -Force
Remove-Item -Path (Join-Path $enginesDest '__pycache__') -Recurse -Force -ErrorAction SilentlyContinue

Write-Host "Build staged in $out"
