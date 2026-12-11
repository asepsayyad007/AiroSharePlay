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
$portableExe = Join-Path $releaseRoot "AiroSharePlay-Portable-$tag-win-x64.exe"
$setupExe = Join-Path $releaseRoot "AiroSharePlay-Setup-$tag-win-x64.exe"

if (Test-Path $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
foreach ($f in @($zipPath, $portableExe, $setupExe)) {
    if (Test-Path $f) { Remove-Item -LiteralPath $f -Force }
}
New-Item -ItemType Directory -Force $stageDir | Out-Null

$proj = Join-Path $root 'src\AiroSharePlay.App\AiroSharePlay.App.csproj'
$pubArgs = @('publish', $proj, '-c', 'Release', '-o', $stageDir, '--nologo', "-p:Version=$verNum")
if ($SelfContained) {
    $pubArgs += @('-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=false')
} else {
    $pubArgs += @('--self-contained', 'false')
}
Write-Host "Publishing AiroSharePlay $tag..."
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

function Build-StubExe {
    param(
        [string]$OutExe,
        [string]$WorkDir,
        [string]$SourceCode,
        [string[]]$Resources,
        [switch]$RequireAdmin
    )
    $fxDir = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
    $csc = Join-Path $fxDir 'csc.exe'
    if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc" }

    $csPath = Join-Path $WorkDir 'Stub.cs'
    [IO.File]::WriteAllText($csPath, $SourceCode, [Text.Encoding]::UTF8)

    $cscArgs = New-Object System.Collections.Generic.List[string]
    $cscArgs.Add('/nologo')
    $cscArgs.Add('/target:winexe')
    $cscArgs.Add('/platform:x64')
    $cscArgs.Add('/optimize+')
    $cscArgs.Add("/out:$OutExe")
    $cscArgs.Add('/r:System.dll')
    $cscArgs.Add('/r:System.IO.Compression.dll')
    $cscArgs.Add('/r:System.IO.Compression.FileSystem.dll')
    $cscArgs.Add('/r:System.Windows.Forms.dll')

    if ($RequireAdmin) {
        $manifestPath = Join-Path $WorkDir 'app.manifest'
        @'
<?xml version="1.0" encoding="utf-8"?>
<assembly manifestVersion="1.0" xmlns="urn:schemas-microsoft-com:asm.v1">
  <assemblyIdentity version="1.0.0.0" name="AiroSharePlay.Setup"/>
  <trustInfo xmlns="urn:schemas-microsoft-com:asm.v2">
    <security>
      <requestedPrivileges xmlns="urn:schemas-microsoft-com:asm.v3">
        <requestedExecutionLevel level="requireAdministrator" uiAccess="false" />
      </requestedPrivileges>
    </security>
  </trustInfo>
</assembly>
'@ | Set-Content -LiteralPath $manifestPath -Encoding UTF8
        $cscArgs.Add("/win32manifest:$manifestPath")
    }

    foreach ($res in $Resources) {
        $parts = $res -split '\|', 2
        $resPath = $parts[0]
        $resName = if ($parts.Count -gt 1) { $parts[1] } else { Split-Path -Leaf $resPath }
        $cscArgs.Add("/resource:$resPath,$resName")
    }
    $cscArgs.Add($csPath)

    & $csc @cscArgs
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $OutExe)) {
        throw "csc failed for $OutExe (exit $LASTEXITCODE)"
    }
}

# 1) Build Portable single executable
$portWork = Join-Path $releaseRoot '_port_work'
if (Test-Path $portWork) { Remove-Item -LiteralPath $portWork -Recurse -Force }
New-Item -ItemType Directory -Force $portWork | Out-Null
$portCs = @'
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows.Forms;

internal static class PortableStub
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var selfTicks = File.GetLastWriteTimeUtc(asm.Location).Ticks;
            var resName = "payload.zip";
            using (var stream = asm.GetManifestResourceStream(resName))
            {
                if (stream == null) throw new InvalidOperationException("Missing embedded payload.zip");
                var dest = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AiroSharePlay",
                    "portable-__TAG__");
                var exePath = Path.Combine(dest, "AiroSharePlay.exe");
                var stampPath = Path.Combine(dest, ".stamp");
                var expectedStamp = stream.Length + ":" + selfTicks;
                var currentStamp = File.Exists(stampPath) ? File.ReadAllText(stampPath).Trim() : "";

                if (!File.Exists(exePath) || currentStamp != expectedStamp)
                {
                    if (Directory.Exists(dest))
                    {
                        try { Directory.Delete(dest, true); } catch { }
                    }
                    Directory.CreateDirectory(dest);
                    using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
                    {
                        foreach (var entry in archive.Entries)
                        {
                            var fullTarget = Path.GetFullPath(Path.Combine(dest, entry.FullName));
                            if (!fullTarget.StartsWith(Path.GetFullPath(dest) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (string.IsNullOrEmpty(entry.Name))
                            {
                                Directory.CreateDirectory(fullTarget);
                            }
                            else
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(fullTarget));
                                entry.ExtractToFile(fullTarget, true);
                            }
                        }
                    }
                    File.WriteAllText(stampPath, expectedStamp);
                }

                var argLine = string.Join(" ", Array.ConvertAll(args, a => a.IndexOf(' ') >= 0 ? "\"" + a + "\"" : a));
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = argLine,
                    WorkingDirectory = dest,
                    UseShellExecute = false
                };
                var proc = Process.Start(psi);
                if (proc != null && args.Length > 0)
                {
                    proc.WaitForExit();
                    return proc.ExitCode;
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            var headless = !Environment.UserInteractive || Array.Exists(args, a => a.Equals("--ui-selftest", StringComparison.OrdinalIgnoreCase) || a.Equals("/silent", StringComparison.OrdinalIgnoreCase));
            if (!headless)
            {
                MessageBox.Show("Failed to start AiroSharePlay Portable:\n" + ex.Message, "AiroSharePlay Portable", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return 1;
        }
    }
}
'@.Replace('__TAG__', $tag)
Build-StubExe -OutExe $portableExe -WorkDir $portWork -SourceCode $portCs -Resources @("$zipPath|payload.zip")
Remove-Item -LiteralPath $portWork -Recurse -Force

# 2) Build Setup Installer single executable
$setupWork = Join-Path $releaseRoot '_setup_work'
if (Test-Path $setupWork) { Remove-Item -LiteralPath $setupWork -Recurse -Force }
New-Item -ItemType Directory -Force $setupWork | Out-Null
$setupCs = @'
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

internal static class SetupStub
{
    [STAThread]
    private static int Main(string[] args)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "AiroSharePlay-Setup-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            var asm = Assembly.GetExecutingAssembly();
            foreach (var name in new[] { "payload.zip", "install.ps1", "uninstall.ps1" })
            {
                using (var s = asm.GetManifestResourceStream(name))
                {
                    if (s == null) throw new InvalidOperationException("Missing embedded resource: " + name);
                    using (var fs = File.Create(Path.Combine(tempDir, name)))
                    {
                        s.CopyTo(fs);
                    }
                }
            }

            var silent = Array.Exists(args, a => a.Equals("/silent", StringComparison.OrdinalIgnoreCase) || a.Equals("-Silent", StringComparison.OrdinalIgnoreCase));
            var psArgs = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + Path.Combine(tempDir, "install.ps1") + "\" -Version __VER__";
            if (silent) psArgs += " -Silent";

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = psArgs,
                WorkingDirectory = tempDir,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (var p = Process.Start(psi))
            {
                if (p == null) throw new InvalidOperationException("Failed to start powershell.exe");
                p.WaitForExit();
                if (p.ExitCode != 0 && !silent && Environment.UserInteractive)
                {
                    MessageBox.Show("AiroSharePlay installer exited with code " + p.ExitCode + ".", "AiroSharePlay Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                return p.ExitCode;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            if (Environment.UserInteractive && !Array.Exists(args, a => a.Equals("/silent", StringComparison.OrdinalIgnoreCase) || a.Equals("-Silent", StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show("AiroSharePlay Setup failed:\n" + ex.Message, "AiroSharePlay Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return 1;
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }
}
'@.Replace('__VER__', $verNum)
Build-StubExe -OutExe $setupExe -WorkDir $setupWork -SourceCode $setupCs -Resources @(
    "$zipPath|payload.zip",
    "$(Join-Path $root 'installer\install.ps1')|install.ps1",
    "$(Join-Path $root 'installer\uninstall.ps1')|uninstall.ps1"
) -RequireAdmin
Remove-Item -LiteralPath $setupWork -Recurse -Force

# Write combined SHA256SUMS.txt for all release artifacts
$sums = foreach ($art in @($portableExe, $setupExe, $zipPath)) {
    $h = (Get-FileHash -LiteralPath $art -Algorithm SHA256).Hash.ToLowerInvariant()
    "$h  $(Split-Path -Leaf $art)"
}
$sumFile = Join-Path $releaseRoot 'SHA256SUMS.txt'
$sums | Set-Content -LiteralPath $sumFile -Encoding ASCII

Write-Host "Release artifacts created in ${releaseRoot}:"
Get-ChildItem -LiteralPath $releaseRoot -File | Select-Object Name,Length | Format-Table -AutoSize
