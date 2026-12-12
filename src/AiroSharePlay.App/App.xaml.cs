using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using AiroSharePlay.Core;
using Forms = System.Windows.Forms;

namespace AiroSharePlay.App;

public partial class App : Application
{
    Mutex? _singleInstance;
    EventWaitHandle? _showSignal;
    Forms.NotifyIcon? _tray;
    ResourceDictionary? _themeDict;
    ResourceDictionary? _stylesDict;
    MainWindow? _mainWindow;
    AirPlayWindow? _airPlayWindow;
    DispatcherTimer? _watchdogTimer;
    DispatcherTimer? _sweepTimer;
    ClipWatch? _clipWatch;
    uint _suppressClipSeq;
    DateTime _suppressClipUntilUtc = DateTime.MinValue;
    string _lastBalloonTab = "nearby";

    int _awdlIndex = -1;
    string _lastRadio = "";
    bool _restartingAirDrop;
    sealed record SendJob(string TxId, string PeerId, string PeerName, string[] Files);
    readonly Dictionary<string, SendJob> _sendJobs = new(StringComparer.Ordinal);

    public AppSettings Settings { get; private set; } = new();
    public ServiceBridge Service { get; } = new();
    public AirDropEngine AirDrop { get; } = new();
    public AirPlayEngine AirPlay { get; } = new();
    public ClipboardHistoryStore ClipboardHistory { get; private set; } = new();
    public ClipboardServer ClipboardServer { get; } = new();
    public MdnsResponder ClipboardMdns { get; } = new();

    public ObservableCollection<PeerDevice> Peers { get; } = [];
    public ObservableCollection<TransferOffer> Offers { get; } = [];
    public ObservableCollection<ClipboardItem> ClipboardItems { get; } = [];

    public WifiCompatibilityReport WifiCompatibility { get; private set; } =
        new(WifiSupportLevel.NoneDetected, false, "", "", []);
    public bool IsAirDropHardwareSupported => WifiCompatibility.CanUseAirDrop;
    public bool ServiceConnected { get; private set; }
    public bool RadioOn { get; private set; }
    public string RadioState { get; private set; } = "";
    public string RadioDetail { get; private set; } = "";
    public int Channel { get; private set; }
    public bool BeaconUnavailable { get; private set; }
    public int ContactsOnlyCount { get; private set; }
    public bool ServiceNeedsRepair => CheckServiceNeedsRepair();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
            AppLogger.Write("fatal", ev.ExceptionObject?.ToString() ?? "Unknown AppDomain exception");
        DispatcherUnhandledException += (_, ev) =>
        {
            AppLogger.Write("fatal-ui", ev.Exception.ToString());
            ev.Handled = false;
        };

        if (e.Args.Contains("--check-wifi-json", StringComparer.Ordinal))
        {
            var compat = Core.WifiCompatibility.ScanSystem();
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
            {
                canUseAirDrop = compat.CanUseAirDrop,
                level = compat.OverallLevel.ToString(),
                headline = compat.Headline,
                detail = compat.Detail,
                cards = compat.Cards.Select(c => new
                {
                    c.ShortId,
                    c.HardwareId,
                    c.AdapterName,
                    c.ChipName,
                    c.Vendor,
                    level = c.Level.ToString(),
                    c.SupportedModes,
                    c.StatusText,
                    c.DetailNote,
                }),
            }));
            Console.Out.Flush();
            Environment.ExitCode = 0;
            Shutdown(0);
            return;
        }

        if (e.Args.Contains("--ui-selftest", StringComparer.Ordinal))
        {
            Environment.ExitCode = RunUiSelfTest();
            Shutdown(Environment.ExitCode);
            return;
        }

        _singleInstance = new Mutex(true, @"Local\airoshareplay-ui", out bool isFirst);
        AppLogger.Write("ui", $"OnStartup pid={Environment.ProcessId} isFirst={isFirst}");
        if (!isFirst)
        {
            try
            {
                using var sig = EventWaitHandle.OpenExisting(@"Local\airoshareplay-show");
                sig.Set();
                AppLogger.Write("ui", "Signaled existing instance to show window");
            }
            catch (Exception ex)
            {
                AppLogger.Write("ui", $"Signal existing instance failed: {ex.Message}");
            }
            Shutdown();
            return;
        }

        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\airoshareplay-show");
        var showThread = new Thread(() =>
        {
            while (_showSignal is { } ev)
            {
                try
                {
                    if (!ev.WaitOne()) continue;
                    Dispatcher.BeginInvoke(ShowMainWindow);
                }
                catch { break; }
            }
        }) { IsBackground = true, Name = "AiroSharePlay.ShowSignal" };
        showThread.Start();

        Settings = SettingsStore.Load();
        ApplyTheme();
        WifiCompatibility = Core.WifiCompatibility.ScanSystem();
        AppLogger.Write("compat", $"canUseAirDrop={WifiCompatibility.CanUseAirDrop} level={WifiCompatibility.OverallLevel} headline={WifiCompatibility.Headline}");

        WireService();
        WireAirDrop();
        WireAirPlay();
        WireClipboard();
        InitTray();

        Service.Start();
        ApplySettings(syncRadioMode: false);

        _watchdogTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _watchdogTimer.Tick += async (_, _) => await RunWatchdogAsync();
        _watchdogTimer.Start();

        _sweepTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _sweepTimer.Tick += (_, _) => PeerRosterLogic.SweepStale(Peers, TimeSpan.FromSeconds(15));
        _sweepTimer.Start();

        ShowMainWindow();
    }

    public void ApplyTheme()
    {
        bool dark = NativeBackdrop.IsDarkPreferred(Settings.ThemeMode);
        var freshTheme = new ResourceDictionary
        {
            Source = new Uri(dark ? "Themes/Dark.xaml" : "Themes/Light.xaml", UriKind.Relative)
        };
        if (_themeDict is not null) Resources.MergedDictionaries.Remove(_themeDict);
        Resources.MergedDictionaries.Insert(0, freshTheme);
        _themeDict = freshTheme;

        if (_stylesDict is null)
        {
            _stylesDict = new ResourceDictionary { Source = new Uri("Themes/Styles.xaml", UriKind.Relative) };
            Resources.MergedDictionaries.Add(_stylesDict);
        }
        if (_mainWindow is not null) NativeBackdrop.ApplyWindowChrome(_mainWindow, dark);
    }

    void WireService()
    {
        Service.Connected += ok => Dispatcher.BeginInvoke(() =>
        {
            ServiceConnected = ok;
            if (!ok)
            {
                RadioOn = false;
                RadioState = "";
                RadioDetail = "";
            }
            _mainWindow?.RefreshStatus();
        });
        Service.State += o => Dispatcher.BeginInvoke(() =>
        {
            var radio = (string?)o["radio"] ?? "";
            var detail = (string?)o["detail"] ?? "";
            if (radio == "error" && (RadioState != "error" || RadioDetail != detail) && !string.IsNullOrWhiteSpace(detail))
                AppLogger.Write("service", $"Radio error: {detail}");
            if (radio == "on" && _lastRadio != "on" && _lastRadio != "" && Settings.AirDropEnabled && IsAirDropHardwareSupported)
                _ = RestartAirDropAsync();
            _lastRadio = radio;
            RadioState = radio;
            RadioDetail = detail;
            RadioOn = radio == "on";
            Channel = (int?)o["channel"] ?? 0;
            if (RadioOn && Settings.AirDropEnabled && IsAirDropHardwareSupported && !AirDrop.Running)
                _ = RestartAirDropAsync();
            _mainWindow?.RefreshStatus();
        });
    }

    public async Task<bool> InstallOrRepairServiceAsync()
    {
        var svcExe = RuntimeLocator.FindServiceExe();
        if (svcExe is null) return false;
        var appDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
        var exitCode = await Task.Run(() =>
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                svcExe, $"--install-service --app-dir \"{appDir}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            });
            p?.WaitForExit(60000);
            return p?.ExitCode ?? 1;
        });
        Service.RequestStatus();
        if (exitCode == 0 && Settings.AirDropEnabled)
            Service.Wake(retry: true);
        return exitCode == 0;
    }

    static bool CheckServiceNeedsRepair()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\AiroSharePlayService");
            if (key?.GetValue("ImagePath") is not string raw || string.IsNullOrWhiteSpace(raw))
                return false;
            var path = raw.Trim().Trim('"');
            if (!File.Exists(path) || path.Contains("portable-", StringComparison.OrdinalIgnoreCase))
                return true;

            using var rootStore = new System.Security.Cryptography.X509Certificates.X509Store(
                System.Security.Cryptography.X509Certificates.StoreName.Root,
                System.Security.Cryptography.X509Certificates.StoreLocation.LocalMachine);
            rootStore.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadOnly);
            bool hasCert = rootStore.Certificates.Any(c =>
                string.Equals(c.Thumbprint, "F8FD86F6543F39FE1036D667C9EE3AD3491F2403", StringComparison.OrdinalIgnoreCase));
            if (!hasCert) return true;
        }
        catch { }
        return false;
    }

    void WireAirDrop()
    {
        AirDrop.Log += line => AppLogger.Write("airdrop", line);
        AirDrop.Event += (proc, o) => Dispatcher.BeginInvoke(() =>
        {
            if (!AirDrop.IsCurrent(proc)) return;
            HandleAirDropEvent(o);
        });
    }

    void HandleAirDropEvent(JsonObject o)
    {
        var ev = (string?)o["event"] ?? "";
        var id = (string?)o["id"] ?? "";
        switch (ev)
        {
            case "ready":
                Peers.Clear();
                BeaconUnavailable = false;
                ContactsOnlyCount = 0;
                if (_mainWindow is { IsVisible: true }) AirDrop.Look(true);
                _mainWindow?.RefreshStatus();
                break;
            case "looking":
            {
                bool on = o["on"]?.GetValue<bool>() ?? false;
                bool? beacon = o["beacon"]?.GetValue<bool>();
                BeaconUnavailable = on && beacon == false;
                _mainWindow?.RefreshStatus();
                break;
            }
            case "unwilling":
                ContactsOnlyCount = Math.Max(0, (int?)o["count"] ?? 0);
                _mainWindow?.RefreshStatus();
                break;
            case "peer":
                PeerRosterLogic.Upsert(Peers, id, (string?)o["name"] ?? "Apple Device", (string?)o["model"] ?? "");
                break;
            case "peer_gone":
                Peers.FirstOrDefault(p => p.Id == id)?.MarkStale();
                break;
            case "asked":
            {
                Service.Touch();
                var sender = (string?)o["sender"] ?? "Apple Device";
                var files = o["files"] as JsonArray;
                int count = files?.Count ?? ((int?)o["links"] ?? 1);
                var summary = count == 1 && files?[0]?["name"]?.GetValue<string>() is { } fn ? fn : $"{count} item(s)";
                var offer = new TransferOffer
                {
                    Id = id,
                    Sender = sender,
                    Summary = summary,
                    IsPendingDecision = !Settings.AirDropAutoAccept,
                    Status = Settings.AirDropAutoAccept ? "Receiving..." : "Wants to send files",
                };
                Offers.Insert(0, offer);
                NotifyIncomingFile(sender, summary, (long?)o["total"], Settings.AirDropAutoAccept);
                ShowMainWindow();
                _mainWindow?.SelectNearbyTab();
                break;
            }
            case "incoming":
                if (Offers.FirstOrDefault(x => x.Id == id) is { } inc)
                {
                    inc.IsPendingDecision = false;
                    if (AirDropTransferHelper.ComputeProgressPercent((long?)o["done"], (long?)o["total"], (double?)o["percent"]) is { } pct)
                        inc.Progress = pct;
                    inc.Status = inc.Progress > 0 ? $"Receiving... {inc.Progress:0}%" : "Receiving...";
                }
                break;
            case "stored":
                Service.TransferDone();
                if (Offers.FirstOrDefault(x => x.Id == id) is { } done)
                {
                    done.IsPendingDecision = false;
                    done.IsActive = false;
                    done.IsCompleted = true;
                    done.Progress = 100;
                    done.SavedFolder = (string?)o["folder"] ?? Settings.SaveFolder;
                    done.Status = "Saved";
                    _mainWindow?.UpdateOffersHeader();
                }
                break;
            case "lost":
                if (Offers.FirstOrDefault(x => x.Id == id) is { } lost)
                    Offers.Remove(lost);
                break;
            case "send":
            {
                var state = (string?)o["state"] ?? "";
                var reason = (string?)o["reason"] ?? "";
                var detail = (string?)o["detail"] ?? "";
                _sendJobs.TryGetValue(id, out var job);
                var peerId = !string.IsNullOrWhiteSpace((string?)o["peer"]) ? (string)o["peer"]! : (job?.PeerId ?? "");
                var peer = Peers.FirstOrDefault(p => p.Id == peerId);
                var peerName = peer?.Name ?? job?.PeerName ?? "Mobile user";
                var files = job?.Files ?? [];
                var summary = AirDropTransferHelper.SummarizeItems(files);
                var countLabel = files.Length > 1 ? $"{files.Length} files" : summary;

                if (state is "asking" or "sending" or "finishing")
                {
                    var pct = AirDropTransferHelper.ComputeProgressPercent((long?)o["done"], (long?)o["total"], (double?)o["percent"]);
                    if (peer is not null)
                    {
                        peer.Busy = true;
                        peer.Progress = pct ?? 0;
                        peer.Status = state switch
                        {
                            "asking" => "Waiting on device...",
                            "finishing" => "Finishing...",
                            _ => $"Sending {peer.Progress:0}%",
                        };
                    }
                    var bannerTitle = state switch
                    {
                        "asking" => $"Waiting for {peerName} to accept...",
                        "finishing" => $"Finishing transfer to {peerName}...",
                        _ => $"Sending {countLabel} to {peerName} ({(pct ?? 0):0}%)...",
                    };
                    _mainWindow?.ShowSendStatus("Accent", bannerTitle, summary);
                    break;
                }

                _sendJobs.Remove(id);
                if (state is "done" or "sent")
                {
                    if (peer is not null)
                    {
                        peer.Busy = false;
                        peer.Progress = 0;
                        peer.SetStickyStatus(files.Length > 1 ? $"Sent {files.Length} files!" : "Sent!", TimeSpan.FromSeconds(7));
                    }
                    Service.TransferDone();
                    _mainWindow?.ShowSendStatus("Success",
                        $"Sent {countLabel} to {peerName}",
                        $"{summary} delivered via AirDrop ({DateTime.Now:HH:mm:ss}).");
                    NotifySentCompleted(peerName, files);
                    break;
                }

                if (peer is not null)
                {
                    peer.Busy = false;
                    peer.Progress = 0;
                    peer.SetStickyStatus(state switch
                    {
                        "declined" or "refused" => "Declined",
                        "cancelled" => "Cancelled",
                        _ => $"Transfer {state}",
                    }, TimeSpan.FromSeconds(5));
                }
                Service.TransferDone();

                var (canRetry, title, prompt) = AirDropTransferHelper.DescribeSendFailure(state, reason, peerName, detail);
                var failTone = state == "failed" ? "Danger" : "Warning";
                var failDetail = string.IsNullOrWhiteSpace(detail) ? summary : detail;
                _mainWindow?.ShowSendStatus(failTone,
                    state is "declined" or "refused" ? $"{peerName} declined the transfer" : $"Transfer to {peerName} {state}",
                    failDetail);
                if (canRetry)
                {
                    var retryJob = job;
                    Dispatcher.BeginInvoke(() => PromptRetryDeclinedSend(retryJob, title, prompt));
                }
                break;
            }
        }
    }

    void WireAirPlay()
    {
        AirPlay.Log += line => AppLogger.Write("airplay", line);
        AirPlay.ReceiverError += msg => AppLogger.Write("airplay-err", msg);
        AirPlay.Ready += url => Dispatcher.BeginInvoke(() => _airPlayWindow?.LoadUrl(url));
        AirPlay.SessionOpened += (url, name, mirroring) => Dispatcher.BeginInvoke(() =>
        {
            ShowAirPlayWindow(url, name, mirroring);
            _mainWindow?.RefreshStatus();
        });
        AirPlay.SessionUpdated += (url, name, mirroring) => Dispatcher.BeginInvoke(() =>
        {
            _airPlayWindow?.LoadUrl(url);
            _airPlayWindow?.SetSession(name, mirroring);
            _mainWindow?.RefreshStatus();
        });
        AirPlay.VideoResized += (w, h) => Dispatcher.BeginInvoke(() => _airPlayWindow?.FitVideoSize(w, h));
        AirPlay.FullscreenRequested += mode => Dispatcher.BeginInvoke(() => _airPlayWindow?.HandleFullscreen(mode));
        AirPlay.SessionEnded += () => Dispatcher.BeginInvoke(() =>
        {
            _airPlayWindow?.CloseOnSessionEnd();
            _mainWindow?.RefreshStatus();
        });
    }

    public WifiCompatibilityReport RefreshWifiCompatibility()
    {
        bool wasSupported = IsAirDropHardwareSupported;
        WifiCompatibility = Core.WifiCompatibility.ScanSystem();
        AppLogger.Write("compat", $"Recheck canUseAirDrop={WifiCompatibility.CanUseAirDrop} level={WifiCompatibility.OverallLevel} headline={WifiCompatibility.Headline}");
        ApplySettings(syncRadioMode: !wasSupported && IsAirDropHardwareSupported);
        if (!wasSupported && IsAirDropHardwareSupported) Service.RequestStatus();
        _mainWindow?.RefreshSettingsUi();
        _mainWindow?.RefreshStatus();
        return WifiCompatibility;
    }

    public void ApplySettings(bool syncRadioMode = false)
    {
        AirPlay.Apply(Settings);
        ApplyClipboardSettings();
        if (!IsAirDropHardwareSupported)
        {
            _ = AirDrop.StopAsync();
            return;
        }
        if (syncRadioMode) _ = Service.SetModeAsync(Settings.AirDropMode);
        if (!Settings.AirDropEnabled) _ = AirDrop.StopAsync();
        else if (AirDrop.Running) AirDrop.Apply(Settings);
        else _ = RestartAirDropAsync();
    }

    void ApplyClipboardSettings()
    {
        if (Settings.ClipboardEnabled)
        {
            if (ClipboardServer.Start(Settings))
                ClipboardMdns.Start(Settings.ClipboardMdnsHost, Settings.DeviceName, ClipboardServer.Port);
            else
                ClipboardMdns.Stop();
        }
        else
        {
            ClipboardMdns.Stop();
            ClipboardServer.Stop();
        }
        _mainWindow?.RefreshClipboardUi();
    }

    void WireClipboard()
    {
        RefreshClipboardCollection();
        ClipboardServer.Log += msg => AppLogger.Write("clipboard", msg);
        ClipboardServer.OnIncomingClipboardAsync = HandleIncomingClipboardAsync;
        ClipboardServer.OnProvideOutgoingAsync = ProvideOutgoingClipboardAsync;
        ClipboardServer.OnGetHistory = () => ClipboardHistory.Snapshot();
        ClipboardServer.OnGetHistoryItemPayload = GetHistoryItemPayload;
        _clipWatch = new ClipWatch(OnPcClipboardChanged);
    }

    void OnPcClipboardChanged(uint seq)
    {
        if (!Settings.ClipboardEnabled || !Settings.ClipboardAutoCapturePc) return;
        if (seq == _suppressClipSeq || DateTime.UtcNow < _suppressClipUntilUtc) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => CapturePcClipboardNow(silent: true));
    }

    void SuppressClipboardEcho()
    {
        _suppressClipSeq = ClipWatch.SequenceNumber();
        _suppressClipUntilUtc = DateTime.UtcNow.AddMilliseconds(1500);
    }

    public void CapturePcClipboardNow(bool silent = false)
    {
        var captured = PcClipboard.TryRead();
        if (captured is null) return;
        if (captured.Kind is "Image" or "File")
        {
            ClipboardHistory.AddBinary("PC", captured.Kind, captured.FileName ?? "clipboard.bin", captured.ContentType, captured.Data);
        }
        else
        {
            ClipboardHistory.AddText("PC", captured.Text, captured.Rtf);
        }
        RefreshClipboardCollection();
        if (!silent) AppLogger.Write("clipboard", $"Captured PC clipboard ({captured.Kind})");
    }

    public ClipboardItem? StageTextForMobile(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var item = ClipboardHistory.AddText("PC", text);
        if (Settings.ClipboardAutoCopy)
        {
            SuppressClipboardEcho();
            PcClipboard.TryWriteText(item.TextContent);
            _suppressClipSeq = ClipWatch.SequenceNumber();
        }
        RefreshClipboardCollection();
        return item;
    }

    public void CopyHistoryItemToPc(ClipboardItem item)
    {
        SuppressClipboardEcho();
        if (item.Kind is "Image" or "File")
        {
            var data = !string.IsNullOrWhiteSpace(item.SavedFilePath) && File.Exists(item.SavedFilePath)
                ? File.ReadAllBytes(item.SavedFilePath)
                : [];
            PcClipboard.TryWriteImageOrFile(data, item.SavedFilePath ?? "", item.Kind == "Image");
        }
        else
        {
            PcClipboard.TryWriteText(item.TextContent, item.RtfContent);
        }
        _suppressClipSeq = ClipWatch.SequenceNumber();
    }

    public static void OpenHistoryItem(ClipboardItem item)
    {
        try
        {
            if (item.IsLink)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(item.TextContent) { UseShellExecute = true });
            else if (!string.IsNullOrWhiteSpace(item.SavedFilePath) && File.Exists(item.SavedFilePath))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(item.SavedFilePath) { UseShellExecute = true });
        }
        catch { }
    }

    public void ClearClipboardHistory()
    {
        ClipboardHistory.Clear();
        RefreshClipboardCollection();
    }

    public void RegenerateClipboardToken()
    {
        Settings.ClipboardToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        SettingsStore.Save(Settings);
        ClipboardServer.UpdateMetadata(Settings);
        _mainWindow?.RefreshClipboardUi();
    }

    void RefreshClipboardCollection()
    {
        var items = ClipboardHistory.Snapshot();
        ClipboardItems.Clear();
        foreach (var it in items) ClipboardItems.Add(it);
        _mainWindow?.RefreshClipboardUi();
    }

    Task<ClipboardIncomingResult> HandleIncomingClipboardAsync(ClipboardIncomingPayload payload)
    {
        return Dispatcher.InvokeAsync(() =>
        {
            if (payload.Kind is "Image" or "File")
            {
                var saveSubdir = payload.Kind == "File" ? Path.Combine(Settings.SaveFolder, "Clipboard") : null;
                var item = ClipboardHistory.AddBinary("iPhone", payload.Kind, payload.FileName ?? "clipboard.bin", payload.ContentType, payload.Data, saveSubdir);
                if (Settings.ClipboardAutoCopy)
                {
                    SuppressClipboardEcho();
                    PcClipboard.TryWriteImageOrFile(payload.Data, item.SavedFilePath ?? "", payload.Kind == "Image");
                    _suppressClipSeq = ClipWatch.SequenceNumber();
                }
                RefreshClipboardCollection();
                NotifyClipboardToast($"iPhone sent {payload.Kind}", item.Title);
                return new ClipboardIncomingResult(true, payload.Kind == "Image"
                    ? $"Image copied to {Settings.DeviceName}"
                    : $"Saved {item.Title} on {Settings.DeviceName}");
            }

            var textItem = ClipboardHistory.AddText("iPhone", payload.Text, payload.Kind == "RichText" ? payload.Text : null);
            bool copied = false;
            if (Settings.ClipboardAutoCopy)
            {
                SuppressClipboardEcho();
                copied = PcClipboard.TryWriteText(textItem.TextContent, textItem.RtfContent);
                _suppressClipSeq = ClipWatch.SequenceNumber();
            }

            bool opened = false;
            if (Settings.ClipboardAutoOpenLinks && textItem.IsLink)
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(textItem.TextContent) { UseShellExecute = true });
                    opened = true;
                }
                catch { }
            }

            RefreshClipboardCollection();
            NotifyClipboardToast(opened ? "Opened link from iPhone" : "Clipboard from iPhone", textItem.Title);

            var reply = (opened, copied) switch
            {
                (true, true) => $"Copied & opened link on {Settings.DeviceName}",
                (true, false) => $"Opened link on {Settings.DeviceName}",
                (false, true) => $"Copied to {Settings.DeviceName}",
                _ => $"Saved to {Settings.DeviceName} clipboard history",
            };
            return new ClipboardIncomingResult(true, reply);
        }).Task;
    }

    Task<ClipboardOutgoingPayload?> ProvideOutgoingClipboardAsync()
    {
        return Dispatcher.InvokeAsync<ClipboardOutgoingPayload?>(() =>
        {
            if (Settings.ClipboardAutoCapturePc || ClipboardHistory.Latest() is null)
            {
                var live = PcClipboard.TryRead();
                if (live is not null)
                    return new ClipboardOutgoingPayload(live.Data, live.ContentType, live.FileName);
            }
            if (ClipboardHistory.Latest() is { } item)
                return GetHistoryItemPayload(item.Id);
            return null;
        }).Task;
    }

    ClipboardOutgoingPayload? GetHistoryItemPayload(string id)
    {
        var item = ClipboardHistory.Snapshot().FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (item is null) return null;
        if (item.Kind is "Image" or "File")
        {
            if (string.IsNullOrWhiteSpace(item.SavedFilePath) || !File.Exists(item.SavedFilePath)) return null;
            return new ClipboardOutgoingPayload(File.ReadAllBytes(item.SavedFilePath), item.ContentType, item.FileName);
        }
        return new ClipboardOutgoingPayload(System.Text.Encoding.UTF8.GetBytes(item.TextContent ?? ""), "text/plain; charset=utf-8");
    }

    void NotifyClipboardToast(string title, string body)
    {
        try
        {
            _lastBalloonTab = "clipboard";
            _tray?.ShowBalloonTip(5000, title, string.IsNullOrWhiteSpace(body) ? "Received clipboard item" : body, Forms.ToolTipIcon.Info);
            System.Media.SystemSounds.Asterisk.Play();
        }
        catch { }
    }

    async Task RestartAirDropAsync()
    {
        if (_restartingAirDrop || !Settings.AirDropEnabled || !IsAirDropHardwareSupported) return;
        _restartingAirDrop = true;
        try
        {
            await AirDrop.StopAsync();
            if (!Settings.AirDropEnabled) return;
            _awdlIndex = await Task.Run(AirDropEngine.GetAwdlInterfaceIndex);
            await AirDrop.StartAsync(Settings);
            if (_mainWindow is { IsVisible: true }) AirDrop.Look(true);
        }
        catch (Exception ex)
        {
            AppLogger.Write("airdrop", $"Start failed: {ex.Message}");
        }
        finally
        {
            _restartingAirDrop = false;
        }
    }

    async Task RunWatchdogAsync()
    {
        if (!IsAirDropHardwareSupported || !Settings.AirDropEnabled || !RadioOn) return;
        int now = await Task.Run(AirDropEngine.GetAwdlInterfaceIndex);
        if (now < 0) return;
        if (!AirDrop.Running) await RestartAirDropAsync();
        else if (_awdlIndex < 0) _awdlIndex = now;
        else if (now != _awdlIndex) await RestartAirDropAsync();
    }

    public void TriggerNearbyScan(bool forceWake = false)
    {
        if (!IsAirDropHardwareSupported || !Settings.AirDropEnabled) return;
        Service.SetPanelVisible(true);
        if (forceWake)
        {
            Service.Wake();
            if (AirDrop.Running) AirDrop.Look(false);
        }
        AirDrop.Look(true);
    }

    public bool SendFilesToPeer(string peerId, string[] files)
    {
        if (files.Length == 0) return false;
        var peer = Peers.FirstOrDefault(p => p.Id == peerId);
        if (peer is { Busy: true }) return false;
        var txId = Guid.NewGuid().ToString("N")[..8];
        var peerName = peer?.Name ?? "Mobile user";
        var filesCopy = files.ToArray();
        var summary = AirDropTransferHelper.SummarizeItems(filesCopy);
        var countLabel = filesCopy.Length > 1 ? $"{filesCopy.Length} files" : summary;

        _sendJobs[txId] = new SendJob(txId, peerId, peerName, filesCopy);
        if (peer is not null)
        {
            peer.Busy = true;
            peer.Progress = 0;
            peer.Status = "Preparing...";
        }
        _mainWindow?.ShowSendStatus("Accent", $"Sending {countLabel} to {peerName}...", $"Preparing {summary}");
        if (!AirDrop.SendFiles(txId, peerId, filesCopy))
        {
            _sendJobs.Remove(txId);
            if (peer is not null)
            {
                peer.Busy = false;
                peer.SetStickyStatus("Failed to start", TimeSpan.FromSeconds(5));
            }
            _mainWindow?.ShowSendStatus("Danger", $"Could not start send to {peerName}", "Check AirDrop readiness and try again.");
            AppLogger.Write("airdrop", "Failed to enqueue send");
            return false;
        }
        return true;
    }

    void NotifySentCompleted(string peerName, string[] files)
    {
        try
        {
            var (title, body) = AirDropTransferHelper.FormatSendCompletedNotification(peerName, files);
            _lastBalloonTab = "nearby";
            _tray?.ShowBalloonTip(5000, title, body, Forms.ToolTipIcon.Info);
            System.Media.SystemSounds.Asterisk.Play();
        }
        catch { }
    }

    void NotifyIncomingFile(string sender, string summary, long? totalBytes, bool autoAccept)
    {
        try
        {
            var (title, body) = AirDropTransferHelper.FormatIncomingNotification(sender, summary, totalBytes, autoAccept);
            _lastBalloonTab = "nearby";
            _tray?.ShowBalloonTip(7000, title, body, Forms.ToolTipIcon.Info);
            System.Media.SystemSounds.Asterisk.Play();
        }
        catch { }
    }

    void PromptRetryDeclinedSend(SendJob? job, string title, string prompt)
    {
        try
        {
            var firstLine = prompt.Split('\n')[0];
            _tray?.ShowBalloonTip(5000, title, firstLine, Forms.ToolTipIcon.Warning);
            System.Media.SystemSounds.Exclamation.Play();
        }
        catch { }

        ShowMainWindow();
        _mainWindow?.SelectNearbyTab();
        var result = _mainWindow is { IsVisible: true }
            ? MessageBox.Show(_mainWindow, prompt, $"AiroSharePlay · {title}", MessageBoxButton.YesNo, MessageBoxImage.Warning)
            : MessageBox.Show(prompt, $"AiroSharePlay · {title}", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (result == MessageBoxResult.Yes && job is not null)
        {
            TriggerNearbyScan();
            SendFilesToPeer(job.PeerId, job.Files);
        }
    }

    public void AnswerOffer(string id, bool accept)
    {
        AirDrop.Answer(id, accept);
        if (!accept && Offers.FirstOrDefault(x => x.Id == id) is { } off) Offers.Remove(off);
        else if (Offers.FirstOrDefault(x => x.Id == id) is { } acc)
        {
            acc.IsPendingDecision = false;
            acc.Status = "Accepting...";
        }
        _mainWindow?.UpdateOffersHeader();
    }

    public void DismissOffer(string id)
    {
        if (Offers.FirstOrDefault(x => x.Id == id) is { } off && (off.IsCompleted || (!off.IsPendingDecision && !off.IsActive)))
            Offers.Remove(off);
    }

    public void ClearCompletedOffers()
    {
        foreach (var done in Offers.Where(o => o.IsCompleted || (!o.IsPendingDecision && !o.IsActive)).ToList())
            Offers.Remove(done);
    }

    public void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow(this);
            _mainWindow.Closing += (_, e) =>
            {
                e.Cancel = true;
                _mainWindow.Hide();
                Service.SetPanelVisible(false);
                AirDrop.Look(false);
            };
        }
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized) _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Topmost = true;
        _mainWindow.Activate();
        _mainWindow.Topmost = false;
        AppLogger.Write("ui", $"ShowMainWindow visible={_mainWindow.IsVisible}");
        TriggerNearbyScan();
    }

    public void ShowAirPlayWindow(string? url = null, string? deviceName = null, bool mirroring = true)
    {
        if (!Settings.AirPlayEnabled)
        {
            Settings.AirPlayEnabled = true;
            SettingsStore.Save(Settings);
            ApplySettings();
        }
        if (_airPlayWindow is null)
        {
            var w = new AirPlayWindow(() => AirPlay.EndSession());
            w.Closed += (_, _) => { if (_airPlayWindow == w) _airPlayWindow = null; };
            _airPlayWindow = w;
        }
        var target = url ?? AirPlay.ViewerUrl;
        if (!string.IsNullOrWhiteSpace(target)) _airPlayWindow.LoadUrl(target);
        if (!string.IsNullOrWhiteSpace(deviceName)) _airPlayWindow.SetSession(deviceName, mirroring);
        _airPlayWindow.Show();
        if (_airPlayWindow.WindowState == WindowState.Minimized) _airPlayWindow.WindowState = WindowState.Normal;
        _airPlayWindow.Topmost = true;
        _airPlayWindow.Activate();
        _airPlayWindow.Topmost = false;
    }

    void InitTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open AiroSharePlay", null, (_, _) => Dispatcher.Invoke(ShowMainWindow));
        menu.Items.Add("Open AirPlay Window", null, (_, _) => Dispatcher.Invoke(() => ShowAirPlayWindow()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Dispatcher.Invoke(QuitCleanly));

        System.Drawing.Icon? trayIcon = null;
        try
        {
            if (GetResourceStream(new Uri("pack://application:,,,/Assets/airoshareplay.ico"))?.Stream is { } iconStream)
                trayIcon = new System.Drawing.Icon(iconStream);
        }
        catch { }
        trayIcon ??= (!string.IsNullOrEmpty(Environment.ProcessPath) && File.Exists(Environment.ProcessPath)
            ? System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath)
            : null) ?? System.Drawing.SystemIcons.Application;

        _tray = new Forms.NotifyIcon
        {
            Text = "AiroSharePlay",
            Icon = trayIcon,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => Dispatcher.Invoke(ShowMainWindow);
        _tray.BalloonTipClicked += (_, _) => Dispatcher.Invoke(() =>
        {
            ShowMainWindow();
            if (_lastBalloonTab == "clipboard") _mainWindow?.SelectClipboardTab();
            else _mainWindow?.SelectNearbyTab();
        });
    }

    async void QuitCleanly()
    {
        _watchdogTimer?.Stop();
        _sweepTimer?.Stop();
        _clipWatch?.Stop();
        ClipboardMdns.Dispose();
        ClipboardServer.Dispose();
        if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
        _airPlayWindow?.CloseOnSessionEnd();
        AirPlay.Dispose();
        await AirDrop.StopAsync();
        await Service.QuitAsync();
        Service.Dispose();
        try { _showSignal?.Set(); } catch { }
        _showSignal?.Dispose();
        _showSignal = null;
        _singleInstance?.Dispose();
        Shutdown();
    }

    int RunUiSelfTest()
    {
        Settings = new AppSettings
        {
            AirPlayEnabled = true,
            AirPlayAutoOpen = true,
            AirPlaySound = true,
            AirPlayMusic = true,
            ThemeMode = "Dark",
        };
        SettingsStore.Normalize(Settings);
        ApplyTheme();

        var tempClipDir = Path.Combine(Path.GetTempPath(), $"asp_uiselftest_{Environment.ProcessId}");
        ClipboardHistory = new ClipboardHistoryStore(Path.Combine(tempClipDir, "history.json"), Path.Combine(tempClipDir, "cache"));
        ClipboardHistory.AddText("iPhone", "https://github.com/asepsayyad007/AiroSharePlay");
        RefreshClipboardCollection();
        WifiCompatibility = Core.WifiCompatibility.Evaluate([]);
        var mw = new MainWindow(this) { ShowInTaskbar = false, Left = -32000, Top = -32000 };
        mw.Show();
        mw.UpdateLayout();
        if (!Settings.AirPlayAutoOpen || !Settings.AirPlaySound || !Settings.AirPlayMusic)
        {
            Console.Error.WriteLine("FAIL: RefreshSettingsUi mutated AirPlay flags during MainWindow load");
            return 1;
        }
        WifiCompatibility = Core.WifiCompatibility.Evaluate([new RawPnpDevice(@"PCI\VEN_17CB&DEV_1107\4&1", "Qualcomm WCN7850")]);
        mw.RefreshSettingsUi();
        mw.RefreshStatus();
        mw.UpdateLayout();

        WifiCompatibility = Core.WifiCompatibility.Evaluate([new RawPnpDevice(@"PCI\VEN_8086&DEV_7A70\3&1", "Killer(R) Wi-Fi 6E AX1650i")]);
        mw.RefreshSettingsUi();
        mw.RefreshStatus();
        mw.ShowSendStatus("Accent", "Sending 2 files...", "Send to PC.shortcut, Copy from PC.shortcut");
        mw.ShowSendStatus("Success", "Sent 2 files to Test iPhone", "Send to PC.shortcut, Copy from PC.shortcut delivered.");
        mw.ClearStagedFiles();
        Offers.Add(new TransferOffer
        {
            Id = "testoffer1",
            Sender = "Test iPhone",
            Summary = "IMG_0824.HEIC",
            IsPendingDecision = false,
            IsActive = false,
            IsCompleted = true,
            SavedFolder = tempClipDir,
            Status = "Saved",
        });
        mw.UpdateOffersHeader();
        ClearCompletedOffers();
        mw.UpdateOffersHeader();
        mw.SelectClipboardTab();
        mw.RefreshClipboardUi();
        mw.ToggleManualShortcutDetails(true);
        mw.UpdateLayout();
        mw.SelectSettingsTab();
        Settings.ThemeMode = "Light";
        ApplyTheme();
        mw.UpdateLayout();
        mw.Close();

        var ap = new AirPlayWindow { ShowInTaskbar = false, Left = -32000, Top = -32000 };
        ap.Show();
        ap.FitVideoSize(1170, 2532);
        ap.CloseOnSessionEnd();
        try { if (Directory.Exists(tempClipDir)) Directory.Delete(tempClipDir, true); } catch { }

        Console.WriteLine("PASS: UI self-test (Dark/Light MainWindow + AirPlayWindow + Settings intact)");
        return 0;
    }
}
