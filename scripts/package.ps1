param(
    [string]$Version = '',
    [switch]$SelfContained
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
}
$tag = if ($Version.StartsWith('v')) { $Version } else { "v$Version" }
$verNum = $tag.TrimStart('v')

$releaseRoot = Join-Path $root 'release'
$stageDir = Join-Path $releaseRoot "AiroSharePlay-$tag-win-x64"
$zipPath = Join-Path $releaseRoot "AiroSharePlay-$tag-win-x64.zip"

if (Test-Path $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
if (Test-Path $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
New-Item -ItemType Directory -Force $stageDir | Out-Null

$proj = Join-Path $root 'src\AiroSharePlay.App\AiroSharePlay.App.csproj'
$pubArgs = @('publish', $proj, '-c', 'Release', '-o', $stageDir, '--nologo', "-p:Version=$verNum")
if ($SelfContained) {
    $pubArgs += @('-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=false')
} else {
    $pubArgs += @('--self-contained', 'false')
}
Write-Host "Packaging AiroSharePlay $tag -> $zipPath"
& dotnet @pubArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$enginesDest = Join-Path $stageDir 'engines\airplay'
New-Item -ItemType Directory -Force $enginesDest | Out-Null
Copy-Item -Path (Join-Path $root 'src\engines\airplay\*') -Destination $enginesDest -Recurse -Force
Remove-Item -Path (Join-Path $enginesDest '__pycache__') -Recurse -Force -ErrorAction SilentlyContinue
Get-ChildItem -LiteralPath $stageDir -Filter '*.pdb' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

foreach ($doc in @('README.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md', 'CHANGELOG.md')) {
    Copy-Item -LiteralPath (Join-Path $root $doc) -Destination (Join-Path $stageDir $doc) -Force
}

Compress-Archive -Path (Join-Path $stageDir '*') -DestinationPath $zipPath -CompressionLevel Optimal
$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$sumFile = Join-Path $releaseRoot 'SHA256SUMS.txt'
"$hash  $(Split-Path -Leaf $zipPath)" | Set-Content -LiteralPath $sumFile -Encoding ASCII

Write-Host "Created package: $zipPath"
Write-Host "SHA256: $hash"
