using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AiroSharePlay.Core;
using Forms = System.Windows.Forms;

namespace AiroSharePlay.App;

public partial class MainWindow : Window
{
    readonly App _app;
    readonly ObservableCollection<string> _stagedFiles = [];
    string _lastQrUrl = "";

    public MainWindow(App app)
    {
        _app = app;
        InitializeComponent();
        OffersList.ItemsSource = _app.Offers;
        PeersList.ItemsSource = _app.Peers;
        ClipHistoryList.ItemsSource = _app.ClipboardItems;
        Radar.ItemsSource = _app.Peers;
        Radar.PeerClicked += SendOrPickAndSend;
        Radar.FilesDroppedOnPeer += (peerId, files) => _app.SendFilesToPeer(peerId, files);
        _app.Offers.CollectionChanged += (_, _) => UpdateOffersHeader();
        _app.Peers.CollectionChanged += (_, _) => UpdatePeerView();
        _app.ClipboardItems.CollectionChanged += (_, _) => RefreshClipboardUi();
        SourceInitialized += (_, _) => NativeBackdrop.ApplyWindowChrome(this, NativeBackdrop.IsDarkPreferred(_app.Settings.ThemeMode));
        Loaded += (_, _) =>
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            if (ver is not null) AboutVersionText.Text = $"v{ver.Major}.{ver.Minor}.{ver.Build}";
            RefreshSettingsUi();
            RefreshStatus();
            RefreshClipboardUi();
            UpdatePeerView();
            UpdateOffersHeader();
        };
    }

    public void RefreshStatus()
    {
        SideDeviceName.Text = _app.Settings.DeviceName;
        Radar.DeviceName = _app.Settings.DeviceName;
        var compat = _app.WifiCompatibility;
        bool hwOk = _app.IsAirDropHardwareSupported;
        Radar.SetScanning(hwOk && _app.Settings.AirDropEnabled && IsVisible);
        Radar.SetCaption(!hwOk
            ? (compat.OverallLevel == WifiSupportLevel.NoneDetected
                ? "No compatible Wi-Fi card — AirDrop won't work (AirPlay ready)"
                : "Wi-Fi card incompatible with AirDrop — AirPlay Mirror ready")
            : _app.RadioOn
                ? "Scanning nearby Apple devices..."
                : _app.RadioState == "error"
                    ? "AirDrop radio error — click Repair Service below"
                    : _app.ServiceNeedsRepair && _app.ServiceConnected
                        ? "AirDrop driver & service repair needed"
                        : _app.ServiceConnected
                            ? "Waking AirDrop radio..."
                            : "AirDrop service offline — AirPlay ready");
        EmptyPeersHint.Text = hwOk
            ? "1. On iPhone/Mac open Control Center → AirDrop → \"Everyone for 10 Minutes\".  2. Drag files here or use Share → AiroSharePlay on iPhone."
            : "AirDrop will not work on this PC's Wi-Fi hardware. Switch to AirPlay Mirror to stream your Apple device's screen and audio.";
        QuickAutoAcceptBtn.Content = _app.Settings.AirDropAutoAccept ? "Auto-Accept: On" : "Ask First";
        QuickAutoAcceptBtn.IsEnabled = hwOk;

        string adState = !hwOk
            ? (compat.OverallLevel == WifiSupportLevel.NoneDetected ? "No Wi-Fi Card" : "AirDrop Incompatible")
            : !_app.Settings.AirDropEnabled ? "AirDrop Off"
            : _app.RadioOn ? $"AirDrop Ready (Ch {_app.Channel})"
            : _app.RadioState == "error" ? "AirDrop Error"
            : _app.ServiceConnected ? "AirDrop Standby"
            : "AirDrop Service Offline";

        string apState = !_app.Settings.AirPlayEnabled ? "AirPlay Off"
            : !string.IsNullOrWhiteSpace(_app.AirPlay.ActiveDeviceName) ? $"AirPlay: {_app.AirPlay.ActiveDeviceName}"
            : _app.AirPlay.IsRunning ? "AirPlay Ready"
            : "AirPlay Stopped";

        HeaderStatusText.Text = $"{adState} · {apState}";
        StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            ((hwOk && _app.RadioOn) || _app.AirPlay.IsRunning) ? "Success" : "Warning");

        if (!hwOk)
        {
            SetBeaconBanner("Danger", compat.Headline, compat.Detail, showAirPlay: true);
        }
        else if (_app.Settings.AirDropEnabled && !_app.ServiceConnected && RuntimeLocator.FindServiceExe() is not null)
        {
            SetBeaconBanner("Warning",
                "AirDrop system service is not enabled",
                "Click Enable AirDrop Service once (Administrator UAC) to install the built-in service, register-proxy driver, TAP adapter, and firewall rules.",
                showInstall: true, installText: "Enable AirDrop Service");
        }
        else if (_app.Settings.AirDropEnabled && (_app.RadioState == "error" || (_app.ServiceConnected && _app.ServiceNeedsRepair)) && RuntimeLocator.FindServiceExe() is not null)
        {
            string body = !string.IsNullOrWhiteSpace(_app.RadioDetail)
                ? $"{_app.RadioDetail} Click Repair AirDrop Service (UAC) to install the bundled driver certificate, TAP adapter, and firewall rules."
                : "Click Repair AirDrop Service (UAC) to update the system service, driver certificate, TAP adapter, and firewall rules.";
            SetBeaconBanner("Warning",
                _app.RadioState == "error" ? "AirDrop radio failed to start" : "AirDrop service or driver setup is incomplete",
                body, showInstall: true, installText: "Repair AirDrop Service", showRetry: _app.ServiceConnected);
        }
        else if (_app.BeaconUnavailable)
        {
            SetBeaconBanner("Warning",
                "Windows Bluetooth is turned off",
                "Turn on Bluetooth on this PC so iPhones on \"Everyone\" appear automatically (without Bluetooth, open the Share Sheet on your phone).",
                showBluetooth: true);
        }
        else if (_app.ContactsOnlyCount > 0 && _app.Peers.Count == 0)
        {
            SetBeaconBanner("Warning",
                $"{_app.ContactsOnlyCount} device(s) set to Contacts Only",
                "Switch AirDrop on your iPhone/Mac to \"Everyone for 10 Minutes\" so this PC can see it.");
        }
        else
        {
            BeaconHintBanner.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(_app.AirPlay.ActiveDeviceName))
        {
            AirPlayHeroTitle.Text = $"Connected to {_app.AirPlay.ActiveDeviceName}";
            AirPlayHeroHint.Text = _app.AirPlay.ActiveMirroring
                ? "Screen Mirroring active in the standalone AirPlay window."
                : "Playing AirPlay audio.";
            StopAirPlayBtn.Visibility = Visibility.Visible;
        }
        else
        {
            AirPlayHeroTitle.Text = _app.Settings.AirPlayEnabled ? "AirPlay Receiver Ready" : "AirPlay Receiver Paused";
            AirPlayHeroHint.Text = _app.Settings.AirPlayEnabled
                ? $"1. Keep iPhone & PC on the same Wi-Fi.  2. Open Control Center → Screen Mirroring → tap \"{_app.Settings.DeviceName}\" (window & audio open automatically)."
                : "Turn on the switch below to advertise AirPlay on Wi-Fi.";
            StopAirPlayBtn.Visibility = Visibility.Collapsed;
        }
    }

    public void RefreshSettingsUi()
    {
        _loadingSettings = true;
        try
        {
            var s = _app.Settings;
            SetDeviceNameBox.Text = s.DeviceName;
            SetFolderBox.Text = s.SaveFolder;
            SetAirDropOnBox.IsChecked = s.AirDropEnabled;
            SetAutoAcceptBox.IsChecked = s.AirDropAutoAccept;
            (s.AirDropMode switch { "ondemand" => ModeOnDemand, "off" => ModeOff, _ => ModeConcurrent }).IsChecked = true;
            (s.ThemeMode switch { "Light" => ThemeLightBtn, "System" => ThemeSystemBtn, _ => ThemeDarkBtn }).IsChecked = true;

            ApEnabledBox.IsChecked = s.AirPlayEnabled;
            ApAutoOpenBox.IsChecked = s.AirPlayAutoOpen;
            ApSoundBox.IsChecked = s.AirPlaySound;
            ApMusicBox.IsChecked = s.AirPlayMusic;

            ClipEnabledBox.IsChecked = s.ClipboardEnabled;
            ClipAutoCopyBox.IsChecked = s.ClipboardAutoCopy;
            ClipAutoOpenLinksBox.IsChecked = s.ClipboardAutoOpenLinks;
            ClipAutoCaptureBox.IsChecked = s.ClipboardAutoCapturePc;
            ClipRequireTokenBox.IsChecked = s.ClipboardRequireToken;
            ClipMdnsBox.Text = s.ClipboardMdnsHost;
            ClipPortBox.Text = s.ClipboardPort.ToString();
            ClipTokenBox.Text = s.ClipboardToken;

            var compat = _app.WifiCompatibility;
            bool hwOk = compat.CanUseAirDrop;
            SetAirDropOnBox.IsEnabled = hwOk;
            SetAutoAcceptBox.IsEnabled = hwOk;
            ModeConcurrent.IsEnabled = hwOk;
            ModeOnDemand.IsEnabled = hwOk;
            ModeOff.IsEnabled = hwOk;

            WifiCompatBox.SetResourceReference(Border.BorderBrushProperty,
                compat.OverallLevel switch
                {
                    WifiSupportLevel.Supported => "Success",
                    WifiSupportLevel.SupportedLimited => "Warning",
                    _ => "Danger",
                });
            WifiCompatTitle.Text = compat.Headline;
            WifiCompatMeta.Text = compat.Cards.Count > 0
                ? string.Join(" · ", compat.Cards.Select(c =>
                    string.IsNullOrWhiteSpace(c.AdapterName) || c.AdapterName.Equals(c.ChipName, StringComparison.OrdinalIgnoreCase)
                        ? $"{c.ChipName} [{c.ShortId}]"
                        : $"{c.AdapterName} [{c.ShortId}]"))
                : "No PCIe or USB wireless LAN adapter detected";
            WifiCompatMeta.Visibility = Visibility.Visible;
            WifiCompatNote.Text = hwOk
                ? compat.Detail
                : $"{compat.Detail}";
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    void PeerView_Checked(object sender, RoutedEventArgs e)
    {
        if (Radar is null || PeersList is null) return;
        UpdatePeerView();
    }

    void UpdatePeerView()
    {
        if (Radar is null || PeersList is null || EmptyPeersCard is null) return;
        bool useList = ViewListBtn.IsChecked == true || _app.Peers.Count > Controls.RadarGeometry.MaxOnRadar;
        Radar.Visibility = useList ? Visibility.Collapsed : Visibility.Visible;
        PeersList.Visibility = useList && _app.Peers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyPeersCard.Visibility = useList && _app.Peers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void UpdateStagedBanner()
    {
        if (_stagedFiles.Count == 0)
        {
            StagedTitle.Text = "Drop files here or press Ctrl+V";
            StagedHint.Text = "1. Set iPhone AirDrop to Everyone for 10 Minutes  ·  2. Click your iPhone below to send.";
            return;
        }
        StagedTitle.Text = _stagedFiles.Count == 1
            ? Path.GetFileName(_stagedFiles[0])
            : $"{_stagedFiles.Count} items ready to send";
        StagedHint.Text = string.Join(", ", _stagedFiles.Select(Path.GetFileName).Take(4));
    }

    public void ClearStagedFiles()
    {
        _stagedFiles.Clear();
        UpdateStagedBanner();
    }

    public void ShowSendStatus(string tone, string title, string detail)
    {
        var (bgKey, borderKey) = tone switch
        {
            "Success" => ("SuccessSubtle", "Success"),
            "Danger" => ("DangerSubtle", "Danger"),
            "Warning" => ("CardAltBg", "Warning"),
            _ => ("AccentSubtle", "Accent"),
        };
        SendStatusBanner.SetResourceReference(Border.BackgroundProperty, bgKey);
        SendStatusBanner.SetResourceReference(Border.BorderBrushProperty, borderKey);
        SendStatusTitle.Text = title;
        SendStatusDetail.Text = detail;
        SendStatusBanner.Visibility = Visibility.Visible;
    }

    public void HideSendStatus() => SendStatusBanner.Visibility = Visibility.Collapsed;

    void DismissSendStatus_Click(object sender, RoutedEventArgs e) => HideSendStatus();

    public void SelectNearbyTab()
    {
        if (NavNearby is not null) NavNearby.IsChecked = true;
    }

    public void SelectClipboardTab()
    {
        if (NavClipboard is not null) NavClipboard.IsChecked = true;
    }

    public void SelectSettingsTab()
    {
        if (NavSettings is not null) NavSettings.IsChecked = true;
    }

    public void ToggleManualShortcutDetails(bool show)
    {
        ManualShortcutDetailsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ToggleManualStepsBtn.Content = show ? "Hide Advanced" : "Manual Build / Advanced";
    }

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageNearby is null) return;
        PageNearby.Visibility = NavNearby.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageAirPlay.Visibility = NavAirPlay.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageClipboard.Visibility = NavClipboard.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageAbout.Visibility = NavAbout.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavNearby.IsChecked == true) _app.TriggerNearbyScan();
        if (NavClipboard.IsChecked == true) RefreshClipboardUi();
    }

    void QuickAutoAccept_Click(object sender, RoutedEventArgs e)
    {
        _app.Settings.AirDropAutoAccept = !_app.Settings.AirDropAutoAccept;
        SettingsStore.Save(_app.Settings);
        _app.ApplySettings();
        RefreshSettingsUi();
        RefreshStatus();
    }

    void Window_PreviewDragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)
            ? System.Windows.DragDropEffects.Copy
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    void Window_PreviewDrop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is not string[] dropped) return;
        StagePaths(dropped);
        NavNearby.IsChecked = true;
    }

    void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) != 0 &&
            FocusManager.GetFocusedElement(this) is not TextBox)
        {
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList().Cast<string>().ToArray();
                StagePaths(files);
                e.Handled = true;
            }
        }
    }

    void StagePaths(IEnumerable<string> paths)
    {
        bool added = false;
        foreach (var p in paths.Where(x => File.Exists(x) || Directory.Exists(x)))
        {
            if (!_stagedFiles.Contains(p, StringComparer.OrdinalIgnoreCase))
            {
                _stagedFiles.Add(p);
                added = true;
            }
        }
        if (added) HideSendStatus();
        UpdateStagedBanner();
    }

    void PickFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Select files to send via AirDrop" };
        if (dlg.ShowDialog(this) == true) StagePaths(dlg.FileNames);
    }

    void ClearFiles_Click(object sender, RoutedEventArgs e) => ClearStagedFiles();

    void ScanNearby_Click(object sender, RoutedEventArgs e)
    {
        if (!_app.IsAirDropHardwareSupported)
        {
            _app.RefreshWifiCompatibility();
            return;
        }
        Radar.PulseNow();
        _app.TriggerNearbyScan(forceWake: true);
    }

    void OpenAirPlayTab_Click(object sender, RoutedEventArgs e)
    {
        if (NavAirPlay is not null) NavAirPlay.IsChecked = true;
    }

    void RecheckWifi_Click(object sender, RoutedEventArgs e) => _app.RefreshWifiCompatibility();

    void SetBeaconBanner(string borderKey, string title, string body,
        bool showInstall = false, string installText = "Enable AirDrop Service",
        bool showRetry = false, bool showAirPlay = false, bool showBluetooth = false)
    {
        BeaconHintBanner.SetResourceReference(Border.BorderBrushProperty, borderKey);
        BeaconHintTitle.Text = title;
        BeaconHintBody.Text = body;
        InstallServiceBtn.Content = installText;
        InstallServiceBtn.Visibility = showInstall ? Visibility.Visible : Visibility.Collapsed;
        RetryWakeBtn.Visibility = showRetry ? Visibility.Visible : Visibility.Collapsed;
        OpenAirPlayBannerBtn.Visibility = showAirPlay ? Visibility.Visible : Visibility.Collapsed;
        BluetoothSettingsBtn.Visibility = showBluetooth ? Visibility.Visible : Visibility.Collapsed;
        BeaconHintBanner.Visibility = Visibility.Visible;
    }

    void OpenBluetoothSettings_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });

    void RetryWake_Click(object sender, RoutedEventArgs e) => _app.Service.Wake(retry: true);

    async void InstallService_Click(object sender, RoutedEventArgs e)
    {
        InstallServiceBtn.IsEnabled = false;
        RetryWakeBtn.IsEnabled = false;
        try
        {
            await _app.InstallOrRepairServiceAsync();
        }
        catch (Exception) { }
        finally
        {
            InstallServiceBtn.IsEnabled = true;
            RetryWakeBtn.IsEnabled = true;
            RefreshStatus();
        }
    }

    void PeerCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string peerId }) SendOrPickAndSend(peerId);
    }

    void SendToPeer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string peerId })
        {
            e.Handled = true;
            SendOrPickAndSend(peerId);
        }
    }

    void SendOrPickAndSend(string peerId)
    {
        if (_stagedFiles.Count == 0)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Choose files to send" };
            if (dlg.ShowDialog(this) != true) return;
            StagePaths(dlg.FileNames);
        }
        if (_stagedFiles.Count == 0) return;
        var batch = _stagedFiles.ToArray();
        if (_app.SendFilesToPeer(peerId, batch))
            ClearStagedFiles();
    }

    void AcceptOffer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id }) _app.AnswerOffer(id, accept: true);
    }

    public void UpdateOffersHeader()
    {
        if (OffersHeader is null) return;
        bool anyOffer = _app.Offers.Count > 0;
        bool anyCompleted = _app.Offers.Any(o => o.IsCompleted || (!o.IsPendingDecision && !o.IsActive));
        OffersHeader.Visibility = anyOffer ? Visibility.Visible : Visibility.Collapsed;
        ClearCompletedOffersBtn.Visibility = anyCompleted ? Visibility.Visible : Visibility.Collapsed;
    }

    void DeclineOffer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id }) _app.AnswerOffer(id, accept: false);
    }

    void DismissOffer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id }) _app.DismissOffer(id);
    }

    void ClearCompletedOffers_Click(object sender, RoutedEventArgs e) => _app.ClearCompletedOffers();

    void OpenSavedFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = (sender as FrameworkElement)?.Tag as string ?? _app.Settings.SaveFolder;
        if (Directory.Exists(dir)) Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }

    void OpenAirPlay_Click(object sender, RoutedEventArgs e) => _app.ShowAirPlayWindow();
    void StopAirPlay_Click(object sender, RoutedEventArgs e) => _app.AirPlay.EndSession();

    public void RefreshClipboardUi()
    {
        if (ClipStatusText is null) return;
        var s = _app.Settings;
        bool running = _app.ClipboardServer.IsRunning;
        int port = running ? _app.ClipboardServer.Port : s.ClipboardPort;
        string mdns = $"{s.ClipboardMdnsHost}.local";
        ClipStatusText.Text = !s.ClipboardEnabled
            ? "Wi-Fi Clipboard Sync is paused (enable in Settings)"
            : running
                ? $"Ready on Wi-Fi · Your iPhone connects to http://{mdns}:{port}"
                : $"Could not listen on port {s.ClipboardPort} (check if another app uses this port)";

        var ips = MdnsResponder.GetLanIpv4Addresses();
        bool hasBundled = RuntimeLocator.FindShortcutFile(ClipboardServer.SendShortcutFileName) is not null &&
                          RuntimeLocator.FindShortcutFile(ClipboardServer.CopyShortcutFileName) is not null;
        var authMode = s.ClipboardRequireToken ? "PIN Required" : "No PIN (Permanent URL)";
        ClipLanFallbackText.Text =
            $"Bundled Shortcuts: {(hasBundled ? "Ready" : "Missing")} · Auto-Copy to PC: {(s.ClipboardAutoCopy ? "On" : "Off")} · Auto-Open Links: {(s.ClipboardAutoOpenLinks ? "On" : "Off")} · {authMode}";

        ClipLanIpAdvancedText.Text = ips.Count > 0
            ? $"LAN IP fallback (if a router blocks .local): {string.Join(", ", ips.Take(2).Select(ip => $"http://{ip}:{port}/clip"))} · Permanent host: http://{mdns}:{port}"
            : $"Permanent host: http://{mdns}:{port}";

        var endpoint = ClipboardServer.FormatClipUrl(s, port);
        var portalUrl = ClipboardServer.FormatPortalUrl(s, port);
        ClipEndpointPreview.Text = $"Your PC URL (paste once if iPhone asks on setup): {endpoint}";

        EmptyClipHistoryCard.Visibility = _app.ClipboardItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (!string.Equals(_lastQrUrl, portalUrl, StringComparison.Ordinal))
        {
            _lastQrUrl = portalUrl;
            try { ClipQrImage.Source = BuildQrBitmap(portalUrl, scale: 6); }
            catch { ClipQrImage.Source = null; }
        }
    }

    static BitmapSource BuildQrBitmap(string url, int scale = 6)
    {
        var matrix = QrCodeGenerator.Encode(url);
        int n = matrix.GetLength(0);
        const int quiet = 4;
        int side = (n + quiet * 2) * scale;
        var pixels = new byte[side * side];
        Array.Fill(pixels, (byte)255);
        for (int my = 0; my < n; my++)
        {
            for (int mx = 0; mx < n; mx++)
            {
                if (!matrix[my, mx]) continue;
                int y0 = (my + quiet) * scale;
                int x0 = (mx + quiet) * scale;
                for (int dy = 0; dy < scale; dy++)
                {
                    int row = (y0 + dy) * side + x0;
                    for (int dx = 0; dx < scale; dx++)
                        pixels[row + dx] = 0;
                }
            }
        }
        var bmp = BitmapSource.Create(side, side, 96, 96, PixelFormats.Gray8, null, pixels, side);
        bmp.Freeze();
        return bmp;
    }

    void ShowClipFeedback(string msg)
    {
        ClipFeedbackText.Text = msg;
        ClipFeedbackText.Visibility = Visibility.Visible;
    }

    void CapturePcClip_Click(object sender, RoutedEventArgs e)
    {
        _app.CapturePcClipboardNow();
        ShowClipFeedback(_app.ClipboardItems.Count > 0
            ? $"Captured: {_app.ClipboardItems[0].Title}"
            : "Windows clipboard is empty or protected.");
    }

    void StageTextForMobile_Click(object sender, RoutedEventArgs e)
    {
        var txt = ClipStageBox.Text;
        if (string.IsNullOrWhiteSpace(txt))
        {
            ShowClipFeedback("Type or paste text/URL first.");
            return;
        }
        if (_app.StageTextForMobile(txt) is { } staged)
        {
            ClipStageBox.Clear();
            ShowClipFeedback($"Ready for Copy from PC shortcut: {staged.Title}");
        }
    }

    void CopyClipEndpoint_Click(object sender, RoutedEventArgs e)
    {
        var s = _app.Settings;
        int port = _app.ClipboardServer.IsRunning ? _app.ClipboardServer.Port : s.ClipboardPort;
        var url = ClipboardServer.FormatClipUrl(s, port);
        if (PcClipboard.TryWriteText(url))
            ShowClipFeedback($"Copied permanent Shortcut URL: {url}");
    }

    void OpenClipPortal_Click(object sender, RoutedEventArgs e)
    {
        int port = _app.ClipboardServer.IsRunning ? _app.ClipboardServer.Port : _app.Settings.ClipboardPort;
        var localUrl = ClipboardServer.FormatPortalUrl(_app.Settings, port, "127.0.0.1");
        Process.Start(new ProcessStartInfo(localUrl) { UseShellExecute = true });
    }

    void SendShortcutsViaAirDrop_Click(object sender, RoutedEventArgs e)
    {
        var sendPath = RuntimeLocator.FindShortcutFile(ClipboardServer.SendShortcutFileName);
        var copyPath = RuntimeLocator.FindShortcutFile(ClipboardServer.CopyShortcutFileName);
        if (sendPath is null || copyPath is null)
        {
            ShowClipFeedback("Bundled .shortcut files were not found in the shortcuts folder.");
            return;
        }
        if (!_app.IsAirDropHardwareSupported)
        {
            ShowClipFeedback("AirDrop is unavailable on this Wi-Fi card — scan the QR code on iPhone or click Open Shortcuts Folder instead.");
            return;
        }
        _stagedFiles.Clear();
        StagePaths([sendPath, copyPath]);
        NavNearby.IsChecked = true;
        StagedHint.Text = "2 iPhone Shortcuts staged — set iPhone AirDrop to Everyone for 10 Minutes & click it below!";
        ShowClipFeedback("2 bundled shortcuts staged on Nearby Drop — click your iPhone there to send.");
    }

    void OpenShortcutsFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = RuntimeLocator.FindShortcutsDir();
        if (dir is null)
        {
            ShowClipFeedback("Bundled shortcuts folder was not found in the app directory.");
            return;
        }
        Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }

    void ToggleManualSteps_Click(object sender, RoutedEventArgs e)
    {
        ToggleManualShortcutDetails(ManualShortcutDetailsPanel.Visibility != Visibility.Visible);
    }

    void ResetClipToken_Click(object sender, RoutedEventArgs e)
    {
        _app.RegenerateClipboardToken();
        RefreshSettingsUi();
        ShowClipFeedback(_app.Settings.ClipboardRequireToken
            ? "Rotated pairing token — update Shortcuts or re-scan QR."
            : "Token rotated (Note: Require pairing token is currently Off, so your .local/clip URL stays unchanged).");
    }

    void ClearClipHistory_Click(object sender, RoutedEventArgs e)
    {
        _app.ClearClipboardHistory();
        ShowClipFeedback("Cleared recent clipboard history.");
    }

    void CopyClipItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ClipboardItem item })
        {
            _app.CopyHistoryItemToPc(item);
            ShowClipFeedback($"Copied to Windows clipboard: {item.Title}");
        }
    }

    void OpenClipItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ClipboardItem item })
            App.OpenHistoryItem(item);
    }

    bool _loadingSettings;
    void AirPlaySetting_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || !IsLoaded) return;
        _app.Settings.AirPlayEnabled = ApEnabledBox.IsChecked == true;
        _app.Settings.AirPlayAutoOpen = ApAutoOpenBox.IsChecked == true;
        _app.Settings.AirPlaySound = ApSoundBox.IsChecked == true;
        _app.Settings.AirPlayMusic = ApMusicBox.IsChecked == true;
        SettingsStore.Save(_app.Settings);
        _app.ApplySettings();
        RefreshStatus();
    }

    void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog { SelectedPath = SetFolderBox.Text };
        if (dlg.ShowDialog() == Forms.DialogResult.OK) SetFolderBox.Text = dlg.SelectedPath;
    }

    void OpenSaveFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_app.Settings.SaveFolder);
        Process.Start(new ProcessStartInfo("explorer.exe", _app.Settings.SaveFolder) { UseShellExecute = true });
    }

    void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppLogger.DataDir);
        Process.Start(new ProcessStartInfo("explorer.exe", AppLogger.DataDir) { UseShellExecute = true });
    }

    void OpenUrl_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url } && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        _loadingSettings = true;
        try
        {
            var s = _app.Settings;
            if (!string.IsNullOrWhiteSpace(SetDeviceNameBox.Text)) s.DeviceName = SetDeviceNameBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(SetFolderBox.Text)) s.SaveFolder = SetFolderBox.Text.Trim();
            s.AirDropEnabled = SetAirDropOnBox.IsChecked == true;
            s.AirDropAutoAccept = SetAutoAcceptBox.IsChecked == true;
            s.AirDropMode = ModeOnDemand.IsChecked == true ? "ondemand" : ModeOff.IsChecked == true ? "off" : "concurrent";
            s.ThemeMode = ThemeLightBtn.IsChecked == true ? "Light" : ThemeSystemBtn.IsChecked == true ? "System" : "Dark";
            s.ClipboardEnabled = ClipEnabledBox.IsChecked == true;
            s.ClipboardAutoCopy = ClipAutoCopyBox.IsChecked == true;
            s.ClipboardAutoOpenLinks = ClipAutoOpenLinksBox.IsChecked == true;
            s.ClipboardAutoCapturePc = ClipAutoCaptureBox.IsChecked == true;
            s.ClipboardRequireToken = ClipRequireTokenBox.IsChecked == true;
            s.ClipboardMdnsHost = ClipMdnsBox.Text;
            if (int.TryParse(ClipPortBox.Text.Trim(), out int clipPort)) s.ClipboardPort = clipPort;
            s.ClipboardToken = ClipTokenBox.Text;
            SettingsStore.Save(s);
            _app.ApplyTheme();
            _app.ApplySettings(syncRadioMode: true);
            RefreshSettingsUi();
            RefreshStatus();
        }
        finally
        {
            _loadingSettings = false;
        }
    }
}
