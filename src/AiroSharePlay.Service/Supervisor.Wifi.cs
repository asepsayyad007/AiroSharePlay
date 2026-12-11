// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NekoDrop.Service;

public sealed partial class Supervisor
{

    // Each control connection owns its visibility hint until it disconnects.
    readonly HashSet<object> _visiblePanels = [];

    internal void SetPanelVisible(object client, bool visible)
    {
        lock (_lock)
        {
            bool wasOpen = _visiblePanels.Count != 0;
            if (visible) _visiblePanels.Add(client);
            else _visiblePanels.Remove(client);
            bool open = _visiblePanels.Count != 0;
            if (open != wasOpen && Chip.Traits.PanelHints)
                RadioCommand(open ? "panel-open" : "panel-closed");
        }
    }

    void RadioCommand(string line)
    {
        try
        {
            lock (_lock)
            {
                if (_radio is not { HasExited: false } r) return;
                r.StandardInput.WriteLine(line);
                r.StandardInput.Flush();
            }
        }
        catch (Exception) { }
    }

    /// <summary>Refreshes the list; `ssid` makes it a directed scan (hidden networks).</summary>
    public void WifiScan(string? ssid = null, bool background = false)
    {
        if (State != RadioState.On) return;
        var mtkBackground = background && Chip.Traits.SlowScan;
        lock (_lock)
        {
            _scanPending = [];
            _scanBusy = true;
            _scanStartedAt = DateTime.UtcNow;
            _mtkBackgroundScanSsid = mtkBackground ? ssid : null;
        }
        var cmd = mtkBackground ? "scan-bg" : "scan";
        RadioCommand(string.IsNullOrEmpty(ssid) ? cmd : cmd + " " + Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(ssid)));
        Publish();
    }

    /// <summary>Joins `ssid` (from the last scan). Returns "" or why not.</summary>
    public string WifiConnect(string ssid, string? password, bool? autoConnect, bool hidden) =>
        WifiConnect(ssid, password, autoConnect, hidden, JoinOrigin.Manual);

    string WifiConnect(string ssid, string? password, bool? autoConnect, bool hidden, JoinOrigin origin,
                       bool retry = false, WifiSelection.AccessPoint? automaticTarget = null)
    {
        // Only Concurrent runs a station beside AirDrop. In On demand / Off the
        // relaunch below joined nothing and only restarted the radio, which
        // reset discovery each time the user tried again (#11).
        if (EffectiveMode() != NetMode.Concurrent) return "needs concurrent mode";
        WifiSelection.AccessPoint? target;
        bool hadName;
        bool stale;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            stale = now - _scanAt > StaleScan;
            var aps = _scan.Where(ap => ap.Ssid == ssid).ToArray();
            hadName = aps.Length != 0;
            if (automaticTarget is not null)
            {
                if (stale || !aps.Contains(automaticTarget) || IsCooling(automaticTarget, now)) return "";
                target = automaticTarget;
            }
            else
                target = WifiSelection.ForName(retry ? aps.Where(ap => !IsCooling(ap, now)) : aps,
                                               _known.SelectionProfile(ssid), password);
        }
        // An iPhone hotspot comes back with a new BSSID: joining the address
        // from an old scan sent every authentication into the void until a later
        // scan happened to catch the new one (#27). Look by name again first.
        var isHidden = hidden || _known.Find(ssid)?.Hidden == true;
        if (target is not null && stale && !_scanBusy && State == RadioState.On)
        {
            lock (_lock) _pendingConnect = (ssid, password, autoConnect, origin, retry);
            WifiScan(ssid);
            return "";
        }
        if (target is null)
        {
            if (hadName)
                return retry ? "no compatible access point ready to retry yet" : "no compatible access point for this network";
            if (_scanBusy)
            {
                if (!isHidden) return "still scanning; try again in a moment";
                // Queue directed scan after the active wildcard scan finishes (#50).
                lock (_lock) _pendingConnect = (ssid, password, autoConnect, origin, retry);
                return "";
            }
            // Not in the list (hidden, or out of the last scan): look for it by name first.
            lock (_lock) _pendingConnect = (ssid, password, autoConnect, origin, retry);
            WifiScan(ssid);
            return "";
        }
        var security = target.Security;
        if (!WifiSelection.IsJoinable(security))
            return security switch
            {
                "802.1x" => "enterprise (802.1X) networks are not supported yet",
                "wep" => "WEP networks are not supported",
                _ => "this network's security is not supported",
            };
        // Enhanced Open (OWE) has no password: the radio sees it in the beacon and encrypts.
        var open = WifiSelection.IsOpen(security);
        if (Wlan.HasLineBreakOrNull(ssid) || Wlan.HasLineBreakOrNull(password))
            return "the network name or password contains invalid characters";
        string? pass = null, psk = null;
        if (!open)
        {
            if (!string.IsNullOrEmpty(password))
            {
                if (password.Length == 64 && password.All(Uri.IsHexDigit)) psk = password;
                else if (password.Length is >= 8 and <= 63) pass = password;
                else return "the password must be 8 to 63 characters";
            }
            else if (_known.Find(ssid) is { HasKey: true } k)
            {
                pass = k.Passphrase;
                psk = k.PskHex;
            }
            else return "password needed";
            // SAE works from the password itself; a stored 64-digit key cannot do WPA3.
            if (security == "wpa3-sae" && pass is null) return "WPA3 needs the Wi-Fi password itself, not a 64-digit key";
        }
        var net = new Wlan.Network(ssid, target.Bssid, target.Channel, security, pass, psk, open);
        lock (_lock)
        {
            if (origin == JoinOrigin.Automatic &&
                (!CanAutoJoin() || !_scan.Contains(target) || IsCooling(target, DateTime.UtcNow) ||
                 _known.SelectionProfile(ssid) is not { AutoConnect: true })) return "";
            if (origin != JoinOrigin.Automatic)
            {
                _known.Remember(ssid, pass, psk, open, autoConnect, hidden: hidden ? true : null);
                bool awaitManualSuccess = origin == JoinOrigin.Manual &&
                    (!retry || _pendingManualSuccess is not null && ReferenceEquals(_pendingManualSuccess, _net));
                _pendingManualSuccess = awaitManualSuccess ? net : null;
            }
            _net = net;
            _joinOrigin = origin;
            _wifiJoinQueued = true;
            _pendingConnect = null;
            _userChose = origin == JoinOrigin.Manual;
            _userOff = false;
            _wifiError = "";
            _staSsid = ssid;
        }
        Say($"Wi-Fi: joining \"{ssid}\" ({(origin == JoinOrigin.Automatic ? "auto-connect" : origin == JoinOrigin.Manual ? "chosen in nekodrop" : "inherited from Windows")}, channel {net.Channel})");
        _ = Task.Run(() => Relaunch(_channel == 0 ? _cfg.StartChannel : _channel, net));
        return "";
    }

    public void WifiDisconnect()
    {
        lock (_lock)
        {
            _userOff = true;
            _userChose = false;
            _net = null;
            _pendingManualSuccess = null;
            _wifiJoinQueued = false;
            _pendingConnect = null;
            _staSsid = "";
            _wifi = "";
        }
        Say("Wi-Fi: disconnected by the user");
        Publish();
        _ = Task.Run(() => Relaunch(_channel == 0 ? _cfg.StartChannel : _channel));
    }

    public void WifiForget(string ssid)
    {
        _known.Forget(ssid);
        if (ssid == _staSsid) WifiDisconnect();
        else Publish();
    }

    public void WifiAuto(string ssid, bool on)
    {
        _known.SetAutoConnect(ssid, on);
        if (on) lock (_lock) _hiddenProbed.Remove(ssid);
        Publish();
    }

    bool CanAutoJoin() => _wanted && State == RadioState.On && !_userOff && _wifi != "connected" &&
                          !_wifiJoinQueued && _pendingConnect is null && EffectiveMode() == NetMode.Concurrent;

    /// <summary>After a scan: a pending connect by name, or auto-connect when Wi-Fi is down.</summary>
    void AfterScan()
    {
        (string Ssid, string? Password, bool? Auto, JoinOrigin Origin, bool Retry)? pending;
        lock (_lock)
        {
            pending = _pendingConnect;
            _pendingConnect = null;
        }
        if (pending is { } pc)
        {
            bool found;
            lock (_lock) found = _scan.Any(ap => ap.Ssid == pc.Ssid);
            // A scan hears a DFS channel's access point only by its beacons, and
            // one scan in three missed the MT7902's 5 GHz one: look twice more.
            if (!found && _pendingScans < 2)
            {
                _pendingScans++;
                lock (_lock) _pendingConnect = pc;
                WifiScan(pc.Ssid);
                return;
            }
            _pendingScans = 0;
            /* A 5 GHz-only station (MT7922/MT7902) inheriting Windows' 2.4 GHz network
             * that has no 5 GHz access point: staying would leave the PC offline (#162).
             * Give the card back and remember the network, as for an unsupported one. */
            if (!found && pc.Origin == JoinOrigin.Inherited && !_caps.StationOn24GHz)
            {
                bool fallback;
                lock (_lock)
                {
                    fallback = !_userChose && EffectiveMode() == NetMode.Concurrent;
                    if (fallback)
                    {
                        _cfg.UnsupportedNetworks[pc.Ssid] = new UnsupportedNetwork { Reason = "24ghz-only", SeenUtc = DateTime.UtcNow };
                        _cfg.Save();
                        _fallbackReason = "24ghz-only";
                    }
                }
                if (fallback)
                {
                    Say($"Wi-Fi: \"{pc.Ssid}\" has no 5 GHz access point and this card joins 5 GHz only; giving the card back to Windows, AirDrop runs on demand");
                    _ = Task.Run(() => Stop("2.4 GHz-only Wi-Fi", giveBack: true));
                    Publish();
                    return;
                }
            }
            var why = found ? WifiConnect(pc.Ssid, pc.Password, pc.Auto, false, pc.Origin, pc.Retry)
                            : $"\"{pc.Ssid}\" was not found";
            if (why != "") lock (_lock) _wifiError = why;
            Publish();
            return;
        }
        lock (_lock) if (!CanAutoJoin()) return;
        // Auto-join can restart the radio. Don't do that to an AirDrop transfer
        // that started during the scan's home windows (#54/#56).
        if (Chip.Traits.SlowScan &&
            DateTime.UtcNow - _lastUse <= TimeSpan.FromSeconds(10)) return;
        if (DateTime.UtcNow - _wifiDownSince < TimeSpan.FromSeconds(20)) return;
        // Beside a wired connection Wi-Fi is joined only from the Wi-Fi window (issue #1).
        if (Wlan.WiredUp()) return;
        WifiSelection.AccessPoint? best;
        lock (_lock)
        {
            if (!CanAutoJoin()) return;
            var now = DateTime.UtcNow;
            best = WifiSelection.Automatic(_scan, _known.SelectionProfile, ap => IsCooling(ap, now));
        }
        if (best is null)
        {
            string? nextHidden = null;
            lock (_lock)
            {
                if (!CanAutoJoin()) return;
                nextHidden = _known.All()
                    .FirstOrDefault(k => k is { HasKey: true, AutoConnect: true, Hidden: true } && !_hiddenProbed.Contains(k.Ssid))
                    ?.Ssid;
                if (nextHidden is not null) _hiddenProbed.Add(nextHidden);
            }
            if (nextHidden is not null) WifiScan(nextHidden, background: true);
            return;
        }
        WifiConnect(best.Ssid, null, null, false, JoinOrigin.Automatic, automaticTarget: best);
    }

    /// <summary>
    /// The "nekodrop" adapter after any wired one: with the automatic metric both
    /// got 25 and traffic could leave through Wi-Fi (issue #1).
    /// </summary>
    void SetTapMetric()
    {
        var tap = StationTap.Find();
        if (tap is null) return;
        SetInterfaceMetric(tap.Name, TapMetric);
    }

    bool SetInterfaceMetric(string interfaceName, int metric, bool logErrors = true)
    {
        bool ok = true;
        foreach (var family in new[] { "ipv4", "ipv6" })
        {
            try
            {
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"))
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                };
                foreach (var a in new[] { "interface", family, "set", "interface", interfaceName, $"metric={metric}" })
                    psi.ArgumentList.Add(a);
                using var p = Process.Start(psi);
                if (p is null)
                {
                    ok = false;
                    continue;
                }
                // Read before waiting: a full pipe would block netsh.
                var output = p.StandardOutput.ReadToEndAsync();
                var errors = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(10000))
                {
                    ok = false;
                    try { p.Kill(true); } catch (Exception) { }
                    if (logErrors) Say($"could not set the {interfaceName} adapter's {family} metric: netsh timed out");
                    continue;
                }
                if (p.ExitCode != 0)
                {
                    ok = false;
                    if (logErrors)
                    {
                        // What netsh said, so the log tells a missing adapter from a refusal (issue #3).
                        var why = string.Join(" ", (output.Wait(1000) ? output.Result : "") + " " + (errors.Wait(1000) ? errors.Result : ""))
                            .Replace("\r", " ").Replace("\n", " ").Trim();
                        Say($"could not set the {interfaceName} adapter's {family} metric (netsh exit {p.ExitCode}): {why}");
                    }
                }
            }
            catch (Exception e)
            {
                ok = false;
                if (logErrors) Say($"could not set the {interfaceName} adapter's metric: " + e.Message);
            }
        }
        return ok;
    }

    static NetworkInterface? FindAwdlInterface()
    {
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces();
            return interfaces.FirstOrDefault(n =>
                       n.OperationalStatus == OperationalStatus.Up &&
                       n.Name.Equals("awdl0", StringComparison.OrdinalIgnoreCase))
                   ?? interfaces.FirstOrDefault(n =>
                       n.OperationalStatus == OperationalStatus.Up &&
                       (n.Name.StartsWith("awdl0", StringComparison.OrdinalIgnoreCase) ||
                        n.Description.Contains("winawdl", StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception)
        {
            return null;
        }
    }

    bool IsCurrentAwdld(Process awdld)
    {
        try
        {
            return ReferenceEquals(Volatile.Read(ref _awdld), awdld) && !awdld.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    async Task SetAwdlMetricAsync(Process awdld, CancellationToken ct)
    {
        var wait = Stopwatch.StartNew();
        try { await Task.Delay(300, ct); }
        catch (OperationCanceledException) { return; }

        int attempts = 0;
        while (!ct.IsCancellationRequested && IsCurrentAwdld(awdld))
        {
            var nic = FindAwdlInterface();
            if (nic is not null)
            {
                attempts++;
                bool finalAttempt = attempts >= 5 || wait.Elapsed >= TimeSpan.FromSeconds(15);
                if (SetInterfaceMetric(nic.Name, AwdlMetric, logErrors: finalAttempt) || finalAttempt)
                    return;
            }
            else if (wait.Elapsed >= TimeSpan.FromSeconds(15))
            {
                Say("could not find the awdl0 adapter to set its metric");
                return;
            }

            try { await Task.Delay(500, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// High enough that wired Ethernet always wins the default route: Windows
    /// often assigns RouteMetric 256 + InterfaceMetric 25 = 281 to Ethernet,
    /// which lost to nekodrop's earlier 75 + 75 = 150 (issue #11).
    /// </summary>
    const int TapMetric = 500;

    /// <summary>
    /// High enough that Wintun's default automatic metric (5) cannot hijack IPv4/IPv6
    /// multicast routes and break Bonjour/mDNSResponder; AirDrop binds awdl0 explicitly
    /// by interface index and does not rely on a low metric.
    /// </summary>
    const int AwdlMetric = 9999;
}
