// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;

namespace NekoDrop.Service;

/// <summary>
/// Self-contained installer/uninstaller logic for AiroSharePlayService:
/// stages service binaries into %ProgramData%\AiroSharePlay\Service when
/// launched from Portable/user paths, trusts & registers winawdl_regproxy.inf,
/// provisions a dedicated tap0901 virtual adapter for Concurrent Wi-Fi, and
/// configures Windows Firewall rules for AirDrop & AirPlay.
/// </summary>
public static class ServiceSetup
{
    public const string ServiceName = "AiroSharePlayService";
    public const string DisplayName = "AiroSharePlay AirDrop Service";
    const string CertSubject = "CN=nekodrop driver (signed on this PC)";
    const string NetworkClass = "{4D36E972-E325-11CE-BFC1-08002BE10318}";

    public static string ProgramDataServiceDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AiroSharePlay", "Service");

    static string CreatedTapMarker =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AiroSharePlay", "created-tap.guid");

    public static int InstallAndStart(string[] args)
    {
        var rawExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "AiroSharePlayService.exe");
        var sourceDir = Path.GetFullPath(Path.GetDirectoryName(rawExe) ?? AppContext.BaseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar);
        var appDir = ExtractOption(args, "--app-dir") ?? sourceDir;

        StopConflictingProcesses();

        var serviceDir = ResolveAndStageServiceDir(sourceDir);
        var serviceExe = Path.Combine(serviceDir, "AiroSharePlayService.exe");

        var driverDir = Path.Combine(serviceDir, "driver");
        InstallDriverPackage(driverDir);

        var tapDir = Path.Combine(serviceDir, "tap");
        EnsureTapAdapter(tapDir);

        ConfigureFirewall(appDir);

        ClearPausedAfterQuit();

        RunSc("stop NekoDropService");
        RunSc("config NekoDropService start= demand");
        RunSc($"stop {ServiceName}");
        WaitForProcessExit("AiroSharePlayService", 6000);
        RunSc($"delete {ServiceName}");
        Thread.Sleep(400);

        int rc = RunSc($"create {ServiceName} binPath= \"\\\"{serviceExe}\\\"\" start= auto DisplayName= \"{DisplayName}\"");
        if (rc != 0) return rc;

        RunSc($"description {ServiceName} \"Manages Wi-Fi radio, AWDL adapter, and AirDrop service pipe for AiroSharePlay.\"");
        RunSc($"failure {ServiceName} reset= 86400 actions= restart/5000/restart/30000/\"\"/0");
        return RunSc($"start {ServiceName}");
    }

    public static int Uninstall(string[] args)
    {
        bool skipNekoShared = ServiceExists("NekoDropService");

        RunSc($"stop {ServiceName}");
        WaitForProcessExit("AiroSharePlayService", 6000);
        RunSc($"delete {ServiceName}");

        RemoveFirewallRules();

        if (!skipNekoShared)
        {
            RemoveWinAwdlDrivers();
            RemoveSigningCerts();
            RemoveCreatedTapAdapter();
        }

        // Clean staged service folder only when we aren't currently executing out of it
        try
        {
            var runningDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
            var staged = Path.GetFullPath(ProgramDataServiceDir).TrimEnd(Path.DirectorySeparatorChar);
            if (!runningDir.Equals(staged, StringComparison.OrdinalIgnoreCase) && Directory.Exists(staged))
                Directory.Delete(staged, true);
        }
        catch { }

        return 0;
    }

    public static string? ExtractOption(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
            {
                var val = args[i + 1]?.Trim();
                if (!string.IsNullOrEmpty(val)) return Path.GetFullPath(val).TrimEnd(Path.DirectorySeparatorChar);
            }
        }
        return null;
    }

    static bool IsInsideProgramFiles(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        })
        {
            if (!string.IsNullOrWhiteSpace(root))
            {
                var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

    static string ResolveAndStageServiceDir(string sourceDir)
    {
        var staged = Path.GetFullPath(ProgramDataServiceDir).TrimEnd(Path.DirectorySeparatorChar);
        if (IsInsideProgramFiles(sourceDir))
        {
            try
            {
                var oldStaged = Path.GetFullPath(ProgramDataServiceDir);
                if (Directory.Exists(oldStaged)) Directory.Delete(oldStaged, true);
            }
            catch { }
            return sourceDir;
        }
        if (sourceDir.Equals(staged, StringComparison.OrdinalIgnoreCase))
            return sourceDir;

        var stagingTmp = staged;
        Directory.CreateDirectory(stagingTmp);

        // Copy service binaries
        foreach (var fileName in new[]
        {
            "AiroSharePlayService.exe",
            "AiroSharePlayService.dll",
            "AiroSharePlayService.deps.json",
            "AiroSharePlayService.runtimeconfig.json",
            "AiroSharePlay.Core.dll",
        })
        {
            var src = Path.Combine(sourceDir, fileName);
            if (File.Exists(src)) File.Copy(src, Path.Combine(stagingTmp, fileName), overwrite: true);
        }

        // Copy runtime subdirectories required by AiroSharePlayService
        foreach (var sub in new[] { "awdl", "driver", "radio", "tap" })
        {
            var srcSub = FindRuntimeSubdir(sourceDir, sub);
            if (srcSub is null) continue;
            var dstSub = Path.Combine(stagingTmp, sub);
            CopyDirectory(srcSub, dstSub);
        }

        SecureServiceDirectory(stagingTmp);
        return stagingTmp;
    }

    static string? FindRuntimeSubdir(string baseDir, string subName)
    {
        var direct = Path.Combine(baseDir, subName);
        if (Directory.Exists(direct)) return direct;

        var cur = Directory.GetParent(baseDir);
        for (int i = 0; i < 6 && cur is not null; i++, cur = cur.Parent)
        {
            var rt = Path.Combine(cur.FullName, "runtime", subName);
            if (Directory.Exists(rt)) return rt;
            var distSub = Path.Combine(cur.FullName, "dist", subName);
            if (Directory.Exists(distSub)) return distSub;
        }
        return null;
    }

    static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            var target = Path.Combine(dest, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    static void SecureServiceDirectory(string dir)
    {
        try
        {
            if (new FileInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException($"Refusing reparse point service folder: {dir}");

            RunExe(Path.Combine(Environment.SystemDirectory, "icacls.exe"), $"\"{dir}\" /setowner \"*S-1-5-32-544\"", 8000);
            RunExe(Path.Combine(Environment.SystemDirectory, "icacls.exe"),
                $"\"{dir}\" /inheritance:r /grant:r \"*S-1-5-18:(OI)(CI)F\" \"*S-1-5-32-544:(OI)(CI)F\" \"*S-1-5-32-545:(OI)(CI)RX\"",
                10000);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("Warning: could not lock down service ACLs: " + e.Message);
        }
    }

    public static bool VerifySignedFileThumbprint(string signedFile, string expectedThumbprint)
    {
        try
        {
            using var embedded = X509Certificate.CreateFromSignedFile(signedFile);
            using var cert2 = new X509Certificate2(embedded);
            return string.Equals(cert2.Thumbprint, expectedThumbprint, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    static void InstallDriverPackage(string driverDir)
    {
        var infPath = Path.Combine(driverDir, "winawdl_regproxy.inf");
        var catPath = Path.Combine(driverDir, "winawdl_regproxy.cat");
        var dllPath = Path.Combine(driverDir, "winawdl_regproxy.dll");
        var cerPath = Path.Combine(driverDir, "nekodrop-signing.cer");

        foreach (var required in new[] { infPath, catPath, dllPath, cerPath })
        {
            if (!File.Exists(required))
                throw new FileNotFoundException($"Required AWDL register-proxy driver file is missing: {required}");
        }

        using var cer = new X509Certificate2(cerPath);
        if (cer.HasPrivateKey)
            throw new InvalidOperationException("Driver signing certificate must contain public key only.");
        if (!VerifySignedFileThumbprint(catPath, cer.Thumbprint) || !VerifySignedFileThumbprint(dllPath, cer.Thumbprint))
            throw new InvalidOperationException("winawdl_regproxy driver signature does not match nekodrop-signing.cer.");

        foreach (var storeName in new[] { StoreName.Root, StoreName.TrustedPublisher })
        {
            using var store = new X509Store(storeName, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            var existing = store.Certificates.Find(X509FindType.FindByThumbprint, cer.Thumbprint, validOnly: false);
            if (existing.Count == 0)
                store.Add(cer);
        }

        var (code, output) = RunExeCapture(ResolvePnputil(), $"/add-driver \"{infPath}\"", 30000);
        if (code != 0 && code != 3010)
            throw new InvalidOperationException($"pnputil /add-driver winawdl_regproxy.inf failed (exit {code}): {output}");
    }

    static void EnsureTapAdapter(string tapDir)
    {
        if (StationTap.Find() is { } existing)
        {
            ConfigureTapInterface(existing);
            return;
        }

        var tapInstall = Path.Combine(tapDir, "tapinstall.exe");
        var tapInf = Path.Combine(tapDir, "OemVista.inf");
        if (!File.Exists(tapInstall) || !File.Exists(tapInf))
        {
            // Fallback to C:\Program Files\TAP-Windows if available on the machine
            var sysTapDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "TAP-Windows");
            var fallbackExe = Path.Combine(sysTapDir, "bin", "tapinstall.exe");
            var fallbackInf = Path.Combine(sysTapDir, "driver", "OemVista.inf");
            if (File.Exists(fallbackExe) && File.Exists(fallbackInf))
            {
                tapInstall = fallbackExe;
                tapInf = fallbackInf;
            }
            else
            {
                Console.Error.WriteLine("Warning: TAP-Windows runtime not found; skipping virtual TAP setup (On-Demand mode still works).");
                return;
            }
        }

        var beforeGuids = GetAllTap0901Guids();
        var existingNames = NetworkInterface.GetAllNetworkInterfaces()
            .Select(n => n.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var (code, output) = RunExeCapture(tapInstall, $"install \"{tapInf}\" tap0901", 30000);
        if (code != 0)
        {
            Console.Error.WriteLine($"Warning: tapinstall failed (exit {code}): {output}");
            return;
        }

        NetworkInterface? created = null;
        for (int attempt = 0; attempt < 16 && created is null; attempt++)
        {
            Thread.Sleep(500);
            var nowGuids = GetAllTap0901Guids();
            var added = nowGuids.Where(g => !beforeGuids.Contains(g)).ToHashSet();
            if (added.Count == 0) continue;

            created = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n => n.OperationalStatus != OperationalStatus.NotPresent &&
                                     Guid.TryParse(n.Id, out var id) && added.Contains(id));
        }

        if (created is null)
        {
            Console.Error.WriteLine("Warning: tapinstall finished, but no new tap0901 interface appeared.");
            return;
        }

        var targetAlias = !existingNames.Contains("nekodrop") ? "nekodrop"
            : !existingNames.Contains("nekodrop-tap") ? "nekodrop-tap"
            : created.Name;

        var netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        if (!string.Equals(created.Name, targetAlias, StringComparison.OrdinalIgnoreCase))
            RunExe(netsh, $"interface set interface name=\"{created.Name}\" newname=\"{targetAlias}\"", 8000);

        if (Guid.TryParse(created.Id, out var createdGuid))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CreatedTapMarker)!);
                File.WriteAllText(CreatedTapMarker, createdGuid.ToString("D"));
            }
            catch { }
        }

        ConfigureTapInterface(created, targetAlias);
    }

    static void ConfigureTapInterface(NetworkInterface nic, string? knownAlias = null)
    {
        var alias = knownAlias ?? nic.Name;
        var netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        RunExe(netsh, $"interface set interface name=\"{alias}\" admin=enabled", 8000);
        RunExe(netsh, $"interface ip set address name=\"{alias}\" source=dhcp", 8000);
        RunExe(netsh, $"interface ip set dnsservers name=\"{alias}\" source=dhcp", 8000);
        RunExe(netsh, $"interface ip set interface interface=\"{alias}\" metric=500", 8000);
    }

    public static HashSet<Guid> GetAllTap0901Guids()
    {
        var set = new HashSet<Guid>();
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{NetworkClass}");
            if (root is null) return set;
            foreach (var subName in root.GetSubKeyNames())
            {
                if (subName.Length != 4 || !subName.All(char.IsDigit)) continue;
                try
                {
                    using var sub = root.OpenSubKey(subName);
                    if (sub is null) continue;
                    if (string.Equals(sub.GetValue("ComponentId") as string, "tap0901", StringComparison.OrdinalIgnoreCase) &&
                        Guid.TryParse(sub.GetValue("NetCfgInstanceId") as string, out var id))
                    {
                        set.Add(id);
                    }
                }
                catch { }
            }
        }
        catch { }
        return set;
    }

    static void ConfigureFirewall(string appDir)
    {
        var netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        RemoveFirewallRules();

        RunExe(netsh, "advfirewall firewall add rule name=\"AiroSharePlay AirDrop TCP\" dir=in action=allow protocol=TCP localport=8771-8779,18771-18779,28771-28779 remoteip=fe80::/64 profile=any");
        RunExe(netsh, "advfirewall firewall add rule name=\"AiroSharePlay AirDrop mDNS\" dir=in action=allow protocol=UDP localport=5353 remoteip=fe80::/64 profile=any");
        RunExe(netsh, "advfirewall firewall add rule name=\"AiroSharePlay AirPlay TCP\" dir=in action=allow protocol=TCP localport=7000-7010 profile=any");
        RunExe(netsh, "advfirewall firewall add rule name=\"AiroSharePlay AirPlay UDP\" dir=in action=allow protocol=UDP localport=7000-7010,5353 profile=any");
        RunExe(netsh, "advfirewall firewall add rule name=\"AiroSharePlay Clipboard TCP\" dir=in action=allow protocol=TCP localport=47890 profile=any");

        var appExe = Path.Combine(appDir, "AiroSharePlay.exe");
        if (File.Exists(appExe))
        {
            RunExe(netsh, $"advfirewall firewall delete rule name=all program=\"{appExe}\"");
            RunExe(netsh, $"advfirewall firewall add rule name=\"AiroSharePlay App\" dir=in action=allow program=\"{appExe}\" enable=yes profile=any");
        }

        var pyExe = FindBundledPython(appDir);
        if (pyExe is not null && File.Exists(pyExe))
        {
            // Clear any user-dismissed Windows Firewall Block rules on this python.exe before adding Allow
            RunExe(netsh, $"advfirewall firewall delete rule name=all program=\"{pyExe}\"");
            RunExe(netsh, $"advfirewall firewall add rule name=\"AiroSharePlay Python\" dir=in action=allow program=\"{pyExe}\" enable=yes profile=any");
        }
    }

    static string? FindBundledPython(string appDir)
    {
        foreach (var candidate in new[]
        {
            Path.Combine(appDir, "python", "python.exe"),
            Path.Combine(appDir, "runtime", "python", "python.exe"),
        })
        {
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        return null;
    }

    static void RemoveFirewallRules()
    {
        var netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        foreach (var ruleName in new[]
        {
            "AiroSharePlay AirDrop TCP",
            "AiroSharePlay AirDrop mDNS",
            "AiroSharePlay AirPlay TCP",
            "AiroSharePlay AirPlay UDP",
            "AiroSharePlay Clipboard TCP",
            "AiroSharePlay App",
            "AiroSharePlay Python",
        })
        {
            RunExe(netsh, $"advfirewall firewall delete rule name=\"{ruleName}\"");
        }
    }

    static void ClearPausedAfterQuit()
    {
        try
        {
            var cfg = ServiceConfig.Load();
            if (cfg.PausedAfterQuit)
            {
                cfg.PausedAfterQuit = false;
                cfg.Save();
            }
        }
        catch { }
    }

    static void RemoveWinAwdlDrivers()
    {
        try
        {
            var infDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
            var pnputil = ResolvePnputil();
            foreach (var inf in Directory.EnumerateFiles(infDir, "oem*.inf"))
            {
                try
                {
                    if ((File.GetAttributes(inf) & FileAttributes.ReparsePoint) != 0) continue;
                    var txt = File.ReadAllText(inf);
                    if (txt.Contains("winawdl_regproxy", StringComparison.OrdinalIgnoreCase) &&
                        txt.Contains("winairdrop project", StringComparison.OrdinalIgnoreCase))
                    {
                        RunExe(pnputil, $"/delete-driver \"{Path.GetFileName(inf)}\" /uninstall /force", 20000);
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    static void RemoveSigningCerts()
    {
        try
        {
            foreach (var storeName in new[] { StoreName.Root, StoreName.TrustedPublisher })
            {
                using var store = new X509Store(storeName, StoreLocation.LocalMachine);
                store.Open(OpenFlags.ReadWrite);
                var matches = store.Certificates
                    .Where(c => string.Equals(c.Subject, CertSubject, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                foreach (var c in matches) store.Remove(c);
            }
        }
        catch { }
    }

    static void RemoveCreatedTapAdapter()
    {
        try
        {
            if (!File.Exists(CreatedTapMarker)) return;
            var raw = File.ReadAllText(CreatedTapMarker).Trim();
            if (!Guid.TryParse(raw, out var createdGuid)) return;

            var conn = $@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Network\{NetworkClass}\{createdGuid:B}\Connection";
            if (Registry.GetValue(conn, "PnpInstanceID", null) is string pnpId && !string.IsNullOrWhiteSpace(pnpId))
                RunExe(ResolvePnputil(), $"/remove-device \"{pnpId}\"", 20000);

            File.Delete(CreatedTapMarker);
        }
        catch { }
    }

    public static bool DriverStoreHasWinAwdl()
    {
        try
        {
            var infDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
            foreach (var inf in Directory.EnumerateFiles(infDir, "oem*.inf"))
            {
                try
                {
                    if ((File.GetAttributes(inf) & FileAttributes.ReparsePoint) != 0) continue;
                    var txt = File.ReadAllText(inf);
                    if (txt.Contains("winawdl_regproxy", StringComparison.OrdinalIgnoreCase) &&
                        txt.Contains("winairdrop project", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch { }
            }
        }
        catch { }
        return false;
    }

    static bool ServiceExists(string name)
    {
        using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
        return k is not null;
    }

    static void StopConflictingProcesses()
    {
        RunSc("stop AiroSharePlayService");
        RunSc("stop NekoDropService");
        WaitForProcessExit("AiroSharePlayService", 4000);
        int selfPid = Environment.ProcessId;
        foreach (var name in new[] { "AiroSharePlayService", "awdld", "nekodrop-radio", "nekodrop-radio-mt", "nekodrop-radio-mtk", "nekodrop-radio-rtl", "nekodrop-radio-rtw89" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                if (p.Id == selfPid) continue;
                try { p.Kill(); p.WaitForExit(3000); } catch { }
            }
        }
    }

    static void WaitForProcessExit(string name, int timeoutMs)
    {
        int selfPid = Environment.ProcessId;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (!Process.GetProcessesByName(name).Any(p => p.Id != selfPid)) return;
            Thread.Sleep(200);
        }
    }

    static string ResolvePnputil()
    {
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!Environment.Is64BitProcess)
        {
            var sysnative = Path.Combine(winDir, "Sysnative", "pnputil.exe");
            if (File.Exists(sysnative)) return sysnative;
        }
        var sys32 = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
        return File.Exists(sys32) ? sys32 : "pnputil.exe";
    }

    static int RunSc(string args) => RunExe(Path.Combine(Environment.SystemDirectory, "sc.exe"), args, 10000);

    static int RunExe(string file, string args, int timeoutMs = 8000)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return 1;
            p.WaitForExit(timeoutMs);
            return p.ExitCode;
        }
        catch { return 1; }
    }

    static (int ExitCode, string Output) RunExeCapture(string file, string args, int timeoutMs = 15000)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p is null) return (1, "process failed to start");
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            p.WaitForExit(timeoutMs);
            var combined = ((outTask.Wait(1000) ? outTask.Result : "") + " " +
                            (errTask.Wait(1000) ? errTask.Result : "")).Trim();
            return (p.ExitCode, combined);
        }
        catch (Exception e) { return (1, e.Message); }
    }
}
