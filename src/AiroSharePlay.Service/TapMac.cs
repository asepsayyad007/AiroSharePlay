// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Net.NetworkInformation;

namespace NekoDrop.Service;

/// <summary>
/// The MAC address nekodrop's own Wi-Fi connection shows the router (#96). In
/// Concurrent mode the station sends from the "nekodrop" TAP adapter, whose
/// MAC is its own; routers then see a new device (another DHCP lease, MAC
/// filters and device names no longer apply). Before the card is taken, the
/// address Windows' Wi-Fi adapter was using is remembered, and the TAP
/// adapter is given it. The two never run at once: while nekodrop has the
/// card, Windows' adapter is gone; once it is given back, the TAP adapter is
/// disconnected.
/// </summary>
static class TapMac
{
    /// <summary>The address Windows' Wi-Fi adapter uses now (12 hex digits), or null.</summary>
    public static string? WindowsWifiMac(Guid interfaceId)
    {
        try
        {
            var wifi = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
                n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                Guid.TryParse(n.Id, out var id) && id == interfaceId);
            return wifi is null ? null : Valid(wifi.GetPhysicalAddress().ToString());
        }
        catch (NetworkInformationException) { return null; }
    }

    // A legacy unscoped address may have come from an active USB Wi-Fi adapter.
    internal static string? StationMac(ServiceConfig cfg, string? instanceId)
    {
        if (!cfg.KeepWindowsMac || string.IsNullOrEmpty(instanceId)) return null;
        if (string.Equals(cfg.WindowsMacCard, instanceId, StringComparison.OrdinalIgnoreCase) &&
            FormatColon(cfg.WindowsMac) is string live) return live;
        return HardwareMac(cfg, instanceId);
    }

    internal static string? HardwareMac(ServiceConfig cfg, string instanceId) =>
        !string.IsNullOrEmpty(instanceId) && string.Equals(cfg.HardwareMacCard, instanceId, StringComparison.OrdinalIgnoreCase)
            ? FormatColon(cfg.HardwareMac) : null;

    internal static string? Mt7925FirmwareMac(string line)
    {
        if (!line.StartsWith("MT7925 firmware ", StringComparison.Ordinal) &&
            !line.StartsWith("MT7927 firmware ", StringComparison.Ordinal)) return null;
        int at = line.LastIndexOf(", MAC ", StringComparison.Ordinal);
        if (at < 0 || line.Length != at + 6 + 17) return null;
        var mac = Valid(line[(at + 6)..]);
        return mac is not null && (Convert.ToByte(mac[..2], 16) & 2) == 0 ? mac : null;
    }

    /// <summary>12 hex digits of a unicast address that is not all zeros, upper case; else null.</summary>
    public static string? Valid(string? mac)
    {
        if (mac is null) return null;
        mac = mac.Replace("-", "").Replace(":", "").Trim().ToUpperInvariant();
        if (mac.Length != 12 || !mac.All(Uri.IsHexDigit) || mac == "000000000000") return null;
        return (Convert.ToByte(mac[..2], 16) & 1) != 0 ? null : mac; /* multicast bit */
    }

    /// <summary>Formats a valid 12-hex MAC as "AA:BB:CC:DD:EE:FF", or null.</summary>
    public static string? FormatColon(string? mac)
    {
        var v = Valid(mac);
        if (v is null) return null;
        return $"{v[0..2]}:{v[2..4]}:{v[4..6]}:{v[6..8]}:{v[8..10]}:{v[10..12]}";
    }

    // The legacy setting was only ever applied to the canonical TAP, never a backup.
    public static string ResetLegacy()
    {
        var tap = StationTap.Find(canonicalOnly: true);
        if (tap is null) return "the original nekodrop TAP adapter was not found";
        var command = $$"""
            $ErrorActionPreference = 'Stop'
            $property = Get-NetAdapterAdvancedProperty -Name 'nekodrop' -RegistryKeyword NetworkAddress -ErrorAction Stop
            $tap = Get-NetAdapter -Name 'nekodrop' -ErrorAction Stop
            if ([guid]$tap.InterfaceGuid -ne [guid]'{{tap.Id}}') { throw 'The original station TAP changed before MAC reset' }
            $property | Reset-NetAdapterAdvancedProperty -ErrorAction Stop
            """;
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return "cannot start PowerShell";
            var output = p.StandardOutput.ReadToEndAsync();
            var errors = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(30000)) { try { p.Kill(); } catch (Exception) { } return "PowerShell did not finish"; }
            if (p.ExitCode != 0)
                return ((errors.Wait(1000) ? errors.Result : "") + " " + (output.Wait(1000) ? output.Result : ""))
                    .Replace("\r", " ").Replace("\n", " ").Trim();
            return "";
        }
        catch (Exception e) { return e.Message; }
    }
}
