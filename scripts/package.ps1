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
$svcProj = Join-Path $root 'src\AiroSharePlay.Service\AiroSharePlay.Service.csproj'
$pubArgs = @('publish', $proj, '-c', 'Release', '-o', $stageDir, '--nologo', "-p:Version=$verNum")
$svcArgs = @('publish', $svcProj, '-c', 'Release', '-o', $stageDir, '--nologo', "-p:Version=$verNum")
if ($SelfContained) {
    $pubArgs += @('-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=false')
    $svcArgs += @('-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=false')
} else {
    $pubArgs += @('--self-contained', 'false')
    $svcArgs += @('--self-contained', 'false')
}
Write-Host "Publishing AiroSharePlay $tag..."
& dotnet @pubArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
if (Test-Path $svcProj) {
    & dotnet @svcArgs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

foreach ($eng in @('airplay', 'airdrop', 'scripts')) {
    $srcEng = Join-Path $root "src\engines\$eng"
    if (Test-Path $srcEng) {
        $dstEng = Join-Path $stageDir "engines\$eng"
        New-Item -ItemType Directory -Force $dstEng | Out-Null
        Copy-Item -Path (Join-Path $srcEng '*') -Destination $dstEng -Recurse -Force
        Remove-Item -Path (Join-Path $dstEng '__pycache__') -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$rtDir = Join-Path $root 'runtime'
foreach ($sub in @('python', 'pydeps', 'awdl', 'driver', 'radio', 'tap')) {
    $srcSub = Join-Path $rtDir $sub
    if (Test-Path $srcSub) {
        $dstSub = Join-Path $stageDir $sub
        New-Item -ItemType Directory -Force $dstSub | Out-Null
        Copy-Item -Path (Join-Path $srcSub '*') -Destination $dstSub -Recurse -Force
        Remove-Item -Path (Join-Path $dstSub '__pycache__') -Recurse -Force -ErrorAction SilentlyContinue
    }
}
Get-ChildItem -LiteralPath $stageDir -Filter '*.pdb' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

foreach ($doc in @('README.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md', 'CHANGELOG.md')) {
    Copy-Item -LiteralPath (Join-Path $root $doc) -Destination (Join-Path $stageDir $doc) -Force
}

$scSrc = Join-Path $root 'shortcuts'
if (Test-Path $scSrc) {
    $scDst = Join-Path $stageDir 'shortcuts'
    New-Item -ItemType Directory -Force $scDst | Out-Null
    Copy-Item -Path (Join-Path $scSrc '*.shortcut') -Destination $scDst -Force -ErrorAction SilentlyContinue
}

$docsSrc = Join-Path $root 'docs'
if (Test-Path $docsSrc) {
    $docsDst = Join-Path $stageDir 'docs'
    New-Item -ItemType Directory -Force $docsDst | Out-Null
    Copy-Item -Path (Join-Path $docsSrc '*.md') -Destination $docsDst -Force -ErrorAction SilentlyContinue
}

Compress-Archive -Path (Join-Path $stageDir '*') -DestinationPath $zipPath -CompressionLevel Optimal

function Build-StubExe {
    param(
        [string]$OutExe,
        [string]$WorkDir,
        [string]$SourceCode,
        [string[]]$Resources,
        [string]$IconPath = '',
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
    $cscArgs.Add('/r:System.Drawing.dll')
    $cscArgs.Add('/r:System.IO.Compression.dll')
    $cscArgs.Add('/r:System.IO.Compression.FileSystem.dll')
    $cscArgs.Add('/r:System.Windows.Forms.dll')
    if (-not [string]::IsNullOrWhiteSpace($IconPath) -and (Test-Path $IconPath)) {
        $cscArgs.Add("/win32icon:$IconPath")
    }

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

$appIcon = Join-Path $root 'src\AiroSharePlay.App\Assets\airoshareplay.ico'
$appPng = Join-Path $root 'src\AiroSharePlay.App\Assets\airoshareplay.png'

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
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("AiroSharePlay Portable")]
[assembly: AssemblyDescription("AirDrop and AirPlay receiver for Windows (Portable)")]
[assembly: AssemblyCompany("AiroSharePlay")]
[assembly: AssemblyProduct("AiroSharePlay")]
[assembly: AssemblyVersion("__VER__.0")]
[assembly: AssemblyFileVersion("__VER__.0")]

internal static class PortableLauncher
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var selfTicks = File.GetLastWriteTimeUtc(asm.Location).Ticks;
            using (var stream = asm.GetManifestResourceStream("payload.zip"))
            {
                if (stream == null) throw new InvalidOperationException("Application package payload is missing.");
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
                    try { if (File.Exists(stampPath)) File.Delete(stampPath); } catch { }
                    var destPrefix = Path.GetFullPath(dest) + Path.DirectorySeparatorChar;
                    foreach (var pName in new[] { "AiroSharePlay", "AiroSharePlayService", "python", "awdld" })
                    {
                        foreach (var running in Process.GetProcessesByName(pName))
                        {
                            try
                            {
                                var pPath = running.MainModule != null ? running.MainModule.FileName : "";
                                if (pName == "AiroSharePlay" || (!string.IsNullOrEmpty(pPath) && pPath.StartsWith(destPrefix, StringComparison.OrdinalIgnoreCase)))
                                {
                                    running.Kill();
                                    running.WaitForExit(3000);
                                }
                            }
                            catch { }
                        }
                    }
                    Thread.Sleep(250);
                    if (Directory.Exists(dest))
                    {
                        try { Directory.Delete(dest, true); } catch { }
                    }
                    Directory.CreateDirectory(dest);
                    using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
                    {
                        var destRoot = Path.GetFullPath(dest) + Path.DirectorySeparatorChar;
                        foreach (var entry in archive.Entries)
                        {
                            var fullTarget = Path.GetFullPath(Path.Combine(dest, entry.FullName));
                            if (!fullTarget.StartsWith(destRoot, StringComparison.OrdinalIgnoreCase))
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
                var hasArgs = args.Length > 0;
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = argLine,
                    WorkingDirectory = dest,
                    UseShellExecute = !hasArgs
                };
                var proc = Process.Start(psi);
                if (proc != null && hasArgs)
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
'@.Replace('__TAG__', $tag).Replace('__VER__', $verNum)
Build-StubExe -OutExe $portableExe -WorkDir $portWork -SourceCode $portCs -Resources @("$zipPath|payload.zip") -IconPath $appIcon
Remove-Item -LiteralPath $portWork -Recurse -Force

# 2) Build Setup Installer single executable (Pure .NET WinForms Installer — no PowerShell dropper)
$setupWork = Join-Path $releaseRoot '_setup_work'
if (Test-Path $setupWork) { Remove-Item -LiteralPath $setupWork -Recurse -Force }
New-Item -ItemType Directory -Force $setupWork | Out-Null
$setupCs = @'
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("AiroSharePlay Setup")]
[assembly: AssemblyDescription("Installer for AiroSharePlay (AirDrop & AirPlay for Windows)")]
[assembly: AssemblyCompany("AiroSharePlay")]
[assembly: AssemblyProduct("AiroSharePlay")]
[assembly: AssemblyVersion("__VER__.0")]
[assembly: AssemblyFileVersion("__VER__.0")]

internal static class SetupApp
{
    internal const string AppName = "AiroSharePlay";
    internal const string AppVersion = "__VER__";
    internal const string RegPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AiroSharePlay";

    [STAThread]
    private static int Main(string[] args)
    {
        var silent = Array.Exists(args, a => a.Equals("/silent", StringComparison.OrdinalIgnoreCase) || a.Equals("-Silent", StringComparison.OrdinalIgnoreCase) || a.Equals("/S", StringComparison.OrdinalIgnoreCase));
        var uninstall = Array.Exists(args, a => a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase) || a.Equals("-Uninstall", StringComparison.OrdinalIgnoreCase));
        var help = Array.Exists(args, a => a.Equals("/help", StringComparison.OrdinalIgnoreCase) || a.Equals("--help", StringComparison.OrdinalIgnoreCase));

        if (help)
        {
            Console.WriteLine(AppName + " Setup " + AppVersion + " (/silent | /uninstall)");
            return 0;
        }

        if (silent)
        {
            try
            {
                var defDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), AppName);
                if (uninstall) DoUninstall(defDir, null);
                else DoInstall(defDir, true, true, true, null);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.ToString());
                return 1;
            }
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using (var form = new SetupForm(uninstall))
        {
            Application.Run(form);
            return form.ExitCode;
        }
    }

    internal static void StopRunningInstances()
    {
        RunExe("sc.exe", "stop AiroSharePlayService");
        RunExe("sc.exe", "stop NekoDropService");
        foreach (var procName in new[] { "AiroSharePlay", "AiroSharePlayService", "nekodrop", "NekoDropService", "awdld" })
        {
            foreach (var p in Process.GetProcessesByName(procName))
            {
                try { p.Kill(); p.WaitForExit(3000); } catch { }
            }
        }
        Thread.Sleep(450);
    }

    internal static void DoInstall(string targetDir, bool desktopShortcut, bool addFirewall, bool launchAfter, Action<int, string> progress)
    {
        if (progress != null) progress(8, "Stopping running services & processes...");
        StopRunningInstances();

        if (progress != null) progress(20, "Extracting application & runtime files...");
        Directory.CreateDirectory(targetDir);
        var asm = Assembly.GetExecutingAssembly();
        using (var stream = asm.GetManifestResourceStream("payload.zip"))
        {
            if (stream == null) throw new InvalidOperationException("Embedded installer package is missing.");
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                var destRoot = Path.GetFullPath(targetDir) + Path.DirectorySeparatorChar;
                int total = Math.Max(1, archive.Entries.Count);
                int idx = 0;
                foreach (var entry in archive.Entries)
                {
                    idx++;
                    var fullTarget = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
                    if (!fullTarget.StartsWith(destRoot, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(fullTarget);
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(fullTarget));
                        entry.ExtractToFile(fullTarget, true);
                    }
                    if (progress != null && idx % 6 == 0)
                        progress(20 + (idx * 45) / total, "Extracting " + entry.Name + "...");
                }
            }
        }

        var exePath = Path.Combine(targetDir, "AiroSharePlay.exe");
        var svcExe = Path.Combine(targetDir, "AiroSharePlayService.exe");
        var uninstExe = Path.Combine(targetDir, "Uninstall.exe");
        try
        {
            if (!string.Equals(Path.GetFullPath(asm.Location), Path.GetFullPath(uninstExe), StringComparison.OrdinalIgnoreCase))
                File.Copy(asm.Location, uninstExe, true);
        }
        catch { }

        bool airDropSupported = CheckAirDropHardwareSupported(exePath);
        if (airDropSupported && File.Exists(svcExe))
        {
            if (progress != null) progress(70, "Installing built-in AirDrop service, driver & TAP adapter...");
            int svcRc = RunExe(svcExe, "--install-service --app-dir \"" + targetDir + "\"", 60000);
            if (svcRc != 0) throw new InvalidOperationException("Failed to install AiroSharePlayService / AWDL driver (exit code " + svcRc + ").");
        }
        else if (!airDropSupported)
        {
            if (progress != null) progress(70, "Wi-Fi card unsupported for AirDrop — configuring AirPlay only...");
        }

        if (addFirewall)
        {
            if (progress != null) progress(82, "Configuring Windows Firewall for AirPlay, Clipboard & mDNS...");
            RunNetsh("advfirewall firewall delete rule name=\"AiroSharePlay AirPlay TCP\"");
            RunNetsh("advfirewall firewall add rule name=\"AiroSharePlay AirPlay TCP\" dir=in action=allow protocol=TCP localport=7000-7010 profile=any");
            RunNetsh("advfirewall firewall delete rule name=\"AiroSharePlay AirPlay UDP\"");
            RunNetsh("advfirewall firewall add rule name=\"AiroSharePlay AirPlay UDP\" dir=in action=allow protocol=UDP localport=7000-7010,5353 profile=any");
            RunNetsh("advfirewall firewall delete rule name=\"AiroSharePlay Clipboard TCP\"");
            RunNetsh("advfirewall firewall add rule name=\"AiroSharePlay Clipboard TCP\" dir=in action=allow protocol=TCP localport=47890 profile=any");
            RunNetsh("advfirewall firewall delete rule name=all program=\"" + exePath + "\"");
            RunNetsh("advfirewall firewall add rule name=\"AiroSharePlay App\" dir=in action=allow program=\"" + exePath + "\" enable=yes profile=any");
        }

        if (progress != null) progress(90, "Creating shortcuts and uninstall registration...");
        var startMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "AiroSharePlay.lnk");
        CreateShortcut(startMenu, exePath, targetDir);
        if (desktopShortcut)
        {
            var desk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "AiroSharePlay.lnk");
            CreateShortcut(desk, exePath, targetDir);
        }

        using (var key = Registry.LocalMachine.CreateSubKey(RegPath))
        {
            if (key != null)
            {
                key.SetValue("DisplayName", AppName);
                key.SetValue("DisplayVersion", AppVersion);
                key.SetValue("Publisher", "AiroSharePlay");
                key.SetValue("InstallLocation", targetDir);
                key.SetValue("DisplayIcon", exePath);
                key.SetValue("UninstallString", "\"" + uninstExe + "\" /uninstall");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }

        if (progress != null) progress(100, airDropSupported
            ? "Installation complete."
            : "Installed (AirPlay ready — Wi-Fi card is not compatible with AirDrop).");
        if (launchAfter && File.Exists(exePath))
        {
            Process.Start(new ProcessStartInfo { FileName = exePath, WorkingDirectory = targetDir, UseShellExecute = true });
        }
    }

    internal static void DoUninstall(string targetDir, Action<int, string> progress)
    {
        if (progress != null) progress(15, "Restoring Wi-Fi driver & stopping AiroSharePlay...");
        var svcExe = Path.Combine(targetDir, "AiroSharePlayService.exe");
        if (File.Exists(svcExe))
        {
            RunExe(svcExe, "--give-back", 25000);
            RunExe(svcExe, "--uninstall-service", 15000);
        }
        StopRunningInstances();

        if (progress != null) progress(50, "Removing firewall rules & shortcuts...");
        RunNetsh("advfirewall firewall delete rule name=\"AiroSharePlay AirPlay TCP\"");
        RunNetsh("advfirewall firewall delete rule name=\"AiroSharePlay AirPlay UDP\"");
        RunNetsh("advfirewall firewall delete rule name=\"AiroSharePlay Clipboard TCP\"");
        RunNetsh("advfirewall firewall delete rule name=\"AiroSharePlay App\"");

        foreach (var lnk in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "AiroSharePlay.lnk"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "AiroSharePlay.lnk")
        })
        {
            try { if (File.Exists(lnk)) File.Delete(lnk); } catch { }
        }

        try { Registry.LocalMachine.DeleteSubKeyTree(RegPath, false); } catch { }

        if (progress != null) progress(78, "Removing installed files...");
        if (Directory.Exists(targetDir))
        {
            foreach (var entry in Directory.GetFileSystemEntries(targetDir))
            {
                try
                {
                    if (Directory.Exists(entry)) Directory.Delete(entry, true);
                    else if (!string.Equals(Path.GetFullPath(entry), Path.GetFullPath(Assembly.GetExecutingAssembly().Location), StringComparison.OrdinalIgnoreCase))
                        File.Delete(entry);
                }
                catch { }
            }
            try { Directory.Delete(targetDir, true); } catch { }
        }
        if (progress != null) progress(100, "AiroSharePlay has been uninstalled.");
    }

    private static bool CheckAirDropHardwareSupported(string appExePath)
    {
        try
        {
            if (!File.Exists(appExePath)) return true;
            using (var p = Process.Start(new ProcessStartInfo
            {
                FileName = appExePath,
                Arguments = "--check-wifi-json",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }))
            {
                if (p == null) return true;
                var json = p.StandardOutput.ReadToEnd();
                p.WaitForExit(10000);
                if (!string.IsNullOrEmpty(json) && json.IndexOf("\"canUseAirDrop\":false", StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;
            }
        }
        catch { }
        return true;
    }

    private static int RunExe(string file, string args, int timeoutMs = 8000)
    {
        try
        {
            using (var p = Process.Start(new ProcessStartInfo { FileName = file, Arguments = args, UseShellExecute = false, CreateNoWindow = true }))
            {
                if (p == null) return 1;
                p.WaitForExit(timeoutMs);
                return p.ExitCode;
            }
        }
        catch { return 1; }
    }

    private static void RunNetsh(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "netsh.exe"),
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (var p = Process.Start(psi))
            {
                if (p != null) p.WaitForExit(5000);
            }
        }
        catch { }
    }

    private static void CreateShortcut(string lnkPath, string targetExe, string workingDir)
    {
        object shell = null;
        object shortcut = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            shell = Activator.CreateInstance(shellType);
            shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
            var scType = shortcut.GetType();
            scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetExe });
            scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDir });
            scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { "AiroSharePlay - AirDrop and AirPlay for Windows" });
            scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }
        catch { }
        finally
        {
            if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut);
            if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
        }
    }
}

internal sealed class SetupForm : Form
{
    public int ExitCode { get; private set; }
    private readonly TextBox _dirBox;
    private readonly CheckBox _deskChk;
    private readonly CheckBox _fwChk;
    private readonly CheckBox _launchChk;
    private readonly ProgressBar _bar;
    private readonly Label _statusLbl;
    private readonly Button _actionBtn;
    private readonly Button _uninstBtn;
    private readonly Button _closeBtn;
    private bool _finished;

    public SetupForm(bool startUninstall)
    {
        Text = "AiroSharePlay Setup v" + SetupApp.AppVersion;
        ClientSize = new Size(500, 320);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(24, 24, 30);
        ForeColor = Color.FromArgb(242, 243, 247);
        Font = new Font("Segoe UI", 9.5f);
        try { Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location); } catch { }

        var logoBox = new PictureBox
        {
            Location = new Point(24, 20),
            Size = new Size(44, 44),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.Transparent
        };
        try
        {
            using (var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("airoshareplay.png"))
            {
                if (res != null) logoBox.Image = Image.FromStream(res);
            }
            if (logoBox.Image == null && Icon != null) logoBox.Image = Icon.ToBitmap();
        }
        catch { }

        var title = new Label
        {
            Text = startUninstall ? "Uninstall AiroSharePlay" : "Install AiroSharePlay v" + SetupApp.AppVersion,
            Font = new Font("Segoe UI", 14f, FontStyle.Bold),
            Location = new Point(78, 19),
            AutoSize = true
        };
        var sub = new Label
        {
            Text = "Native AirDrop & low-latency AirPlay receiver for Windows",
            ForeColor = Color.FromArgb(165, 170, 185),
            Location = new Point(78, 49),
            AutoSize = true
        };

        var dirLbl = new Label { Text = "Install folder:", Location = new Point(24, 92), AutoSize = true };
        var defDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), SetupApp.AppName);
        _dirBox = new TextBox
        {
            Text = defDir,
            Location = new Point(24, 114),
            Width = 370,
            BackColor = Color.FromArgb(38, 38, 48),
            ForeColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle
        };
        var browseBtn = new Button
        {
            Text = "Browse...",
            Location = new Point(402, 112),
            Size = new Size(74, 26),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(46, 46, 58),
            ForeColor = Color.White
        };
        browseBtn.Click += delegate
        {
            using (var dlg = new FolderBrowserDialog { SelectedPath = _dirBox.Text })
            {
                if (dlg.ShowDialog(this) == DialogResult.OK) _dirBox.Text = dlg.SelectedPath;
            }
        };

        _deskChk = new CheckBox { Text = "Create Desktop shortcut", Checked = true, Location = new Point(24, 152), AutoSize = true };
        _fwChk = new CheckBox { Text = "Allow AirPlay & mDNS through Windows Firewall (recommended)", Checked = true, Location = new Point(24, 178), AutoSize = true };
        _launchChk = new CheckBox { Text = "Launch AiroSharePlay after installation", Checked = true, Location = new Point(24, 204), AutoSize = true };

        _bar = new ProgressBar { Location = new Point(24, 236), Size = new Size(452, 16), Visible = false };
        _statusLbl = new Label { Text = "", ForeColor = Color.FromArgb(170, 195, 255), Location = new Point(24, 256), Size = new Size(452, 20) };

        _actionBtn = new Button
        {
            Text = startUninstall ? "Uninstall" : "Install",
            Location = new Point(296, 278),
            Size = new Size(92, 30),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(108, 92, 255),
            ForeColor = Color.White
        };
        _uninstBtn = new Button
        {
            Text = "Uninstall",
            Location = new Point(24, 278),
            Size = new Size(90, 30),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(55, 42, 48),
            ForeColor = Color.FromArgb(255, 160, 160),
            Visible = !startUninstall && Directory.Exists(defDir)
        };
        _closeBtn = new Button
        {
            Text = "Cancel",
            Location = new Point(396, 278),
            Size = new Size(80, 30),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(46, 46, 58),
            ForeColor = Color.White
        };

        _actionBtn.Click += async delegate
        {
            if (_finished) { Close(); return; }
            await RunWorkAsync(startUninstall);
        };
        _uninstBtn.Click += async delegate { await RunWorkAsync(true); };
        _closeBtn.Click += delegate { Close(); };

        Controls.AddRange(new Control[] { logoBox, title, sub, dirLbl, _dirBox, browseBtn, _deskChk, _fwChk, _launchChk, _bar, _statusLbl, _uninstBtn, _actionBtn, _closeBtn });
    }

    private async Task RunWorkAsync(bool uninstall)
    {
        _actionBtn.Enabled = false;
        _uninstBtn.Enabled = false;
        _closeBtn.Enabled = false;
        _dirBox.Enabled = false;
        _bar.Visible = true;
        _bar.Value = 5;

        var targetDir = _dirBox.Text.Trim();
        var desk = _deskChk.Checked;
        var fw = _fwChk.Checked;
        var launch = _launchChk.Checked;

        try
        {
            await Task.Run(delegate
            {
                Action<int, string> report = delegate(int pct, string msg)
                {
                    BeginInvoke(new Action(delegate
                    {
                        _bar.Value = Math.Max(0, Math.Min(100, pct));
                        _statusLbl.Text = msg;
                    }));
                };
                if (uninstall) SetupApp.DoUninstall(targetDir, report);
                else SetupApp.DoInstall(targetDir, desk, fw, launch, report);
            });
            _finished = true;
            _actionBtn.Text = "Finish";
            _actionBtn.Enabled = true;
            _closeBtn.Visible = false;
        }
        catch (Exception ex)
        {
            ExitCode = 1;
            _statusLbl.Text = "Failed: " + ex.Message;
            _statusLbl.ForeColor = Color.FromArgb(255, 110, 110);
            _actionBtn.Enabled = true;
            _closeBtn.Enabled = true;
            MessageBox.Show(this, ex.Message, "AiroSharePlay Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
'@.Replace('__VER__', $verNum)
Build-StubExe -OutExe $setupExe -WorkDir $setupWork -SourceCode $setupCs -Resources @("$zipPath|payload.zip", "$appPng|airoshareplay.png") -IconPath $appIcon -RequireAdmin
Remove-Item -LiteralPath $setupWork -Recurse -Force

# Write combined SHA256SUMS.txt for all release artifacts
$sums = foreach ($art in @($portableExe, $setupExe, $zipPath)) {
    $h = (Get-FileHash -LiteralPath $art -Algorithm SHA256).Hash.ToLowerInvariant()
    "$h  $(Split-Path -Leaf $art)"
}
$sumFile = Join-Path $releaseRoot 'SHA256SUMS.txt'
$sums | Set-Content -LiteralPath $sumFile -Encoding ASCII
& (Join-Path $PSScriptRoot 'release-notes.ps1') -Version $tag -OutFile (Join-Path $releaseRoot 'RELEASE_NOTES.md')

Write-Host "Release artifacts created in ${releaseRoot}:"
Get-ChildItem -LiteralPath $releaseRoot -File | Select-Object Name,Length | Format-Table -AutoSize
