// SPDX-License-Identifier: GPL-2.0-only
// AiroSharePlayService: runs as LocalSystem, so taking the Wi-Fi card, locking DMA
// memory, creating the AWDL adapter and reading the Wi-Fi profile need no UAC.
using System.Diagnostics;
using System.Runtime.InteropServices;
using NekoDrop.Service;

if (args.Contains("--selftest"))
{
    var failures = CardCatalog.SelfTest()
        .Concat(WifiSelection.SelfTest())
        .Concat(ModeTransitionSelfTest.Run())
        .Concat(WlanIpv4.SelfTest())
        .Concat(WlanWake.SelfTest())
        .Concat(StationDns.SelfTest())
        .Concat(Wlan.SelfTest())
        .Concat(WlanUserData.SelfTest())
        .ToArray();
    foreach (var f in failures) Console.Error.WriteLine("FAIL: " + f);
    Console.WriteLine(failures.Length == 0
        ? $"card catalog and Wi-Fi selection self-tests passed ({CardCatalog.AllProfiles.Count} profiles, {CardCatalog.ActiveProfiles.Count} active); mode transition checks passed"
        : $"service self-test: {failures.Length} failure(s)");
    Environment.ExitCode = failures.Length == 0 ? 0 : 1;
    return;
}

if (args.Contains("--dump-radio-launches"))
{
    foreach (var line in RadioLaunchDump.Lines()) Console.WriteLine(line);
    return;
}

if (args.Contains("--install-service"))
{
    Environment.ExitCode = ServiceInstaller.InstallAndStart();
    return;
}

if (args.Contains("--uninstall-service"))
{
    Environment.ExitCode = ServiceInstaller.StopAndDelete();
    return;
}

{
    var manual = ServiceConfig.Load();
    Card.Manual = (manual.ManualCard, manual.ManualModel);
}

if (args.Contains("--give-back"))
{
    using var s = new Supervisor();
    s.Shutdown("--give-back", giveBack: true);
    if (s.State == Supervisor.RadioState.Error)
    {
        Console.Error.WriteLine("Could not confirm that Windows' Wi-Fi driver started.");
        Environment.ExitCode = 1;
        return;
    }
    if (Card.Find() is { } card) WlanBackup.Restore(Console.WriteLine, TimeSpan.FromSeconds(60), card.InstanceId);
    return;
}

if (args.Contains("--status"))
{
    var tap = StationTap.Find();
    Console.WriteLine(tap is null ? "station TAP: no AiroSharePlay/nekodrop TAP-Windows adapter found"
        : $"station TAP: {tap.Name} {tap.Id} ({tap.OperationalStatus})");
    var card = Card.Find();
    Console.WriteLine(card is null ? "card: none found"
        : $"card: {card.InstanceId}{Environment.NewLine}  driver service {card.Service}, INF {card.InfPath}, taken by proxy: {Card.TakenByProxy(card)}");
    if (card is not null)
    {
        var p = card.Profile;
        var c = p.Capabilities;
        Console.WriteLine($"  profile: {p.VendorName} {p.FamilyName} ({p.VendorId}:{p.DeviceId}), radio {p.Chip} ({RadioBackends.VendorOf(p.Chip)} backend), " +
                          $"concurrent Wi-Fi {c.SupportsConcurrentWifi}, register BAR >= 0x{c.MinBarBytes:x}");
        Console.WriteLine($"  bound driver provider \"{card.Provider}\": " +
                          (Card.BoundToProxy(card) ? "register proxy"
                           : CardCatalog.IsVendorProviderMatch(p, card.Provider) ? $"{p.VendorName}'s driver" : "not recognised as the vendor's driver"));
    }
    var why = "the selected card has no Windows WLAN interface";
    var net = card?.NetworkInterfaceId is { } wlan
        ? Wlan.Current(out why, readKey: false, interfaceId: wlan) : null;
    Console.WriteLine(net is null ? $"wifi: {why}"
        : $"wifi: \"{net.Ssid}\" {net.Bssid} channel {net.Channel}, {net.Security}{(why == "" ? "" : " - " + why)}");
    var cfg = ServiceConfig.Load();
    Console.WriteLine($"mode {cfg.Mode}, start channel {cfg.StartChannel}, country \"{cfg.Country}\", peer channel {cfg.PeerChannel}");
    return;
}

if (!System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem)
{
    Console.Error.WriteLine("AiroSharePlayService runs as a Windows service (LocalSystem). Use --status, --selftest, --install-service, --uninstall-service, or --give-back here.");
    return;
}

Win32ServiceHost.Run("AiroSharePlayService");

internal static class ServiceInstaller
{
    public const string ServiceName = "AiroSharePlayService";
    public const string DisplayName = "AiroSharePlay AirDrop Service";

    public static int InstallAndStart()
    {
        var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "AiroSharePlayService.exe");
        RunSc("stop NekoDropService");
        RunSc("config NekoDropService start= demand");
        RunSc($"stop {ServiceName}");
        RunSc($"delete {ServiceName}");
        Thread.Sleep(400);
        int rc = RunSc($"create {ServiceName} binPath= \"\\\"{exe}\\\"\" start= auto DisplayName= \"{DisplayName}\"");
        if (rc != 0) return rc;
        RunSc($"description {ServiceName} \"Manages Wi-Fi radio, AWDL adapter, and AirDrop service pipe for AiroSharePlay.\"");
        return RunSc($"start {ServiceName}");
    }

    public static int StopAndDelete()
    {
        RunSc($"stop {ServiceName}");
        Thread.Sleep(500);
        return RunSc($"delete {ServiceName}");
    }

    static int RunSc(string args)
    {
        using var p = Process.Start(new ProcessStartInfo("sc.exe", args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        p?.WaitForExit(10000);
        return p?.ExitCode ?? 1;
    }
}

internal static class Win32ServiceHost
{
    const int SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    const int SERVICE_STOPPED = 0x00000001;
    const int SERVICE_START_PENDING = 0x00000002;
    const int SERVICE_STOP_PENDING = 0x00000003;
    const int SERVICE_RUNNING = 0x00000004;
    const int SERVICE_ACCEPT_STOP = 0x00000001;
    const int SERVICE_ACCEPT_SHUTDOWN = 0x00000004;
    const int SERVICE_CONTROL_STOP = 0x00000001;
    const int SERVICE_CONTROL_SHUTDOWN = 0x00000005;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SERVICE_TABLE_ENTRY
    {
        public string? lpServiceName;
        public ServiceMainProc? lpServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SERVICE_STATUS
    {
        public int dwServiceType;
        public int dwCurrentState;
        public int dwControlsAccepted;
        public int dwWin32ExitCode;
        public int dwServiceSpecificExitCode;
        public int dwCheckPoint;
        public int dwWaitHint;
    }

    delegate void ServiceMainProc(int argc, IntPtr argv);
    delegate int HandlerExProc(int control, int eventType, IntPtr eventData, IntPtr context);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool StartServiceCtrlDispatcherW([In] SERVICE_TABLE_ENTRY[] lpServiceTable);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr RegisterServiceCtrlHandlerExW(string lpServiceName, HandlerExProc lpHandlerProc, IntPtr lpContext);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool SetServiceStatus(IntPtr hServiceStatus, ref SERVICE_STATUS lpServiceStatus);

    static IntPtr _statusHandle;
    static readonly CancellationTokenSource _stopCts = new();
    static ServiceMainProc? _keepAliveMain;
    static HandlerExProc? _keepAliveHandler;

    public static void Run(string serviceName)
    {
        _keepAliveMain = (_, _) => ServiceMain(serviceName);
        var table = new[]
        {
            new SERVICE_TABLE_ENTRY { lpServiceName = serviceName, lpServiceProc = _keepAliveMain },
            new SERVICE_TABLE_ENTRY { lpServiceName = null, lpServiceProc = null },
        };
        StartServiceCtrlDispatcherW(table);
    }

    static void ServiceMain(string serviceName)
    {
        _keepAliveHandler = (ctrl, _, _, _) =>
        {
            if (ctrl is SERVICE_CONTROL_STOP or SERVICE_CONTROL_SHUTDOWN)
            {
                ReportStatus(SERVICE_STOP_PENDING, 0, 15000);
                _stopCts.Cancel();
            }
            return 0;
        };
        _statusHandle = RegisterServiceCtrlHandlerExW(serviceName, _keepAliveHandler, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero) return;

        ReportStatus(SERVICE_START_PENDING, 0, 10000);
        try
        {
            using var sup = new Supervisor();
            sup.Boot();
            var pipeTask = new ControlPipe(sup).Run(_stopCts.Token);
            ReportStatus(SERVICE_RUNNING, SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN, 0);
            pipeTask.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { }
        finally
        {
            ReportStatus(SERVICE_STOPPED, 0, 0);
        }
    }

    static void ReportStatus(int state, int accepted, int waitHint)
    {
        var s = new SERVICE_STATUS
        {
            dwServiceType = SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = state,
            dwControlsAccepted = accepted,
            dwWaitHint = waitHint,
        };
        SetServiceStatus(_statusHandle, ref s);
    }
}
