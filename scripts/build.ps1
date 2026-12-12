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

$svcOut = Join-Path $root "src\AiroSharePlay.Service\bin\$Configuration\net8.0-windows"
if (Test-Path (Join-Path $svcOut 'AiroSharePlayService.exe')) {
    Copy-Item -Path (Join-Path $svcOut 'AiroSharePlayService.*') -Destination $out -Force
}

foreach ($eng in @('airplay', 'airdrop', 'scripts')) {
    $srcEng = Join-Path $root "src\engines\$eng"
    if (Test-Path $srcEng) {
        $dstEng = Join-Path $out "engines\$eng"
        New-Item -ItemType Directory -Force $dstEng | Out-Null
        Copy-Item -Path (Join-Path $srcEng '*') -Destination $dstEng -Recurse -Force
        Remove-Item -Path (Join-Path $dstEng '__pycache__') -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$rtDir = Join-Path $root 'runtime'
foreach ($sub in @('python', 'pydeps', 'awdl', 'driver', 'radio', 'tap')) {
    $srcSub = Join-Path $rtDir $sub
    if (Test-Path $srcSub) {
        $dstSub = Join-Path $out $sub
        New-Item -ItemType Directory -Force $dstSub | Out-Null
        Copy-Item -Path (Join-Path $srcSub '*') -Destination $dstSub -Recurse -Force
        Remove-Item -Path (Join-Path $dstSub '__pycache__') -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$scSrc = Join-Path $root 'shortcuts'
if (Test-Path $scSrc) {
    $scDst = Join-Path $out 'shortcuts'
    New-Item -ItemType Directory -Force $scDst | Out-Null
    Copy-Item -Path (Join-Path $scSrc '*.shortcut') -Destination $scDst -Force -ErrorAction SilentlyContinue
}

Write-Host "Build staged in $out"
