// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Text.Json;

namespace NekoDrop.Service;

/// <summary>
/// The Wi-Fi card's wake settings (#412): Device Manager's Power Management tab,
/// kept by Windows in root\wmi as MSPower_DeviceEnable, MSPower_DeviceWakeEnable
/// and MSNdis_DeviceWakeOnMagicPacketOnly. When the vendor driver gets the card
/// back they return to their defaults, and Wake-on-LAN / WoWLAN stops working.
/// While the vendor driver has the card they are copied to
/// %ProgramData%\nekodrop\wlan-wake.json; after it gets the card back, the ones
/// that were on and came back off are turned on again. nekodrop never turns a
/// wake setting off.
/// </summary>
static class WlanWake
{
    /// <summary>Applied in this order: Windows refuses wake while the device may not be powered down, and magic-packet-only without wake.</summary>
    internal static readonly (string Class, string Property)[] Settings =
    [
        ("MSPower_DeviceEnable", "Enable"),
        ("MSPower_DeviceWakeEnable", "Enable"),
        ("MSNdis_DeviceWakeOnMagicPacketOnly", "EnableWakeOnMagicPacketOnly"),
    ];

    sealed record Saved(string InstanceId, Dictionary<string, bool> Values);

    static string File => Path.Combine(ServiceConfig.Folder, "wlan-wake.json");
    static readonly object Gate = new();

    /// <summary>The settings to turn on again: on before, off now. Never one to turn off.</summary>
    internal static string[] ToEnable(IReadOnlyDictionary<string, bool> saved, IReadOnlyDictionary<string, bool> now) =>
        [.. Settings.Select(s => s.Class)
            .Where(c => saved.TryGetValue(c, out var was) && was && now.TryGetValue(c, out var is_) && !is_)];

    /// <summary>
    /// Only the vendor's NDIS driver has MSNdis_* instances; nekodrop's register
    /// proxy has MSPower_* ones of its own, which must never be copied as the user's.
    /// </summary>
    internal static bool FromVendorDriver(IReadOnlyDictionary<string, bool> values) =>
        values.ContainsKey("MSNdis_DeviceWakeOnMagicPacketOnly");

    internal static Dictionary<string, bool>? Parse(string json)
    {
        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, bool>>(json.Trim());
            return values is null ? null : new(values.Where(kv => Settings.Any(s => s.Class == kv.Key)));
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Copies the wake settings while the vendor driver has the card (call in the background).</summary>
    public static void Save(Action<string> say, string instanceId)
    {
        var now = Read(instanceId, out var error);
        if (now is null) { say("Wi-Fi: could not read the card's wake settings: " + error); return; }
        if (!FromVendorDriver(now)) return; /* not on the vendor driver (any more): keep the last copy */
        lock (Gate)
        {
            try
            {
                if (now.Values.All(v => !v))
                {
                    System.IO.File.Delete(File);
                    return;
                }
                Directory.CreateDirectory(ServiceConfig.Folder);
                var json = JsonSerializer.Serialize(new Saved(instanceId, now));
                if (System.IO.File.Exists(File) && System.IO.File.ReadAllText(File) == json) return;
                System.IO.File.WriteAllText(File, json);
                say("Wi-Fi: keeping the card's wake settings (" +
                    string.Join(", ", now.Select(kv => $"{kv.Key} {(kv.Value ? "on" : "off")}")) + ")");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                say("Wi-Fi: could not keep the card's wake settings: " + e.Message);
            }
        }
    }

    /// <summary>
    /// After the vendor driver has the card back: turns on again the wake settings
    /// that were on and came back off. Waits up to <paramref name="wait"/> for them to appear.
    /// </summary>
    /// <summary>
    /// After the vendor driver has the card (back): turn the saved settings on again,
    /// then copy them anew. A copy is only taken once nothing is left to turn on, so a
    /// failed attempt never replaces the user's settings with the defaults.
    /// </summary>
    public static void Sync(Action<string> say, string instanceId, TimeSpan wait, CancellationToken token = default)
    {
        if (Restore(say, instanceId, wait, token)) Save(say, instanceId);
    }

    /// <summary>False when saved settings could not be checked or set again.</summary>
    static bool Restore(Action<string> say, string instanceId, TimeSpan wait, CancellationToken token)
    {
        Saved? saved;
        lock (Gate)
        {
            try
            {
                if (!System.IO.File.Exists(File)) return true;
                saved = JsonSerializer.Deserialize<Saved>(System.IO.File.ReadAllText(File));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return true; }
        }
        if (saved is null || !string.Equals(saved.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase)) return true;
        var deadline = DateTime.UtcNow + wait;
        Dictionary<string, bool>? now;
        string error;
        while (true)
        {
            now = Read(instanceId, out error);
            if (now is not null && FromVendorDriver(now)) break;
            if (DateTime.UtcNow >= deadline || token.IsCancellationRequested)
            {
                say("Wi-Fi: the card's wake settings did not come back; not set again" + (now is null ? ": " + error : ""));
                return false;
            }
            Thread.Sleep(2000);
        }
        var enable = ToEnable(saved.Values, now);
        if (enable.Length == 0) return true;
        var result = Enable(instanceId, enable);
        say(result == ""
            ? "Wi-Fi: turned the card's wake settings on again: " + string.Join(", ", enable)
            : "Wi-Fi: turning the card's wake settings on again failed: " + result);
        return result == "";
    }

    const string ReadScript = """
        $ErrorActionPreference = 'Stop'
        $id = $env:NEKODROP_WAKE_DEVICE
        $out = [ordered]@{}
        foreach ($s in @(@('MSPower_DeviceEnable','Enable'), @('MSPower_DeviceWakeEnable','Enable'),
                         @('MSNdis_DeviceWakeOnMagicPacketOnly','EnableWakeOnMagicPacketOnly'))) {
          $i = @(Get-CimInstance -Namespace root\wmi -ClassName $s[0] -ErrorAction SilentlyContinue |
                 Where-Object { "$($_.InstanceName)".StartsWith($id, [StringComparison]::OrdinalIgnoreCase) }) | Select-Object -First 1
          if ($i) { $out[$s[0]] = [bool]$i.($s[1]) }
        }
        $out | ConvertTo-Json -Compress
        """;

    const string EnableScript = """
        $ErrorActionPreference = 'Stop'
        $id = $env:NEKODROP_WAKE_DEVICE
        $want = $env:NEKODROP_WAKE_ENABLE -split ','
        foreach ($s in @(@('MSPower_DeviceEnable','Enable'), @('MSPower_DeviceWakeEnable','Enable'),
                         @('MSNdis_DeviceWakeOnMagicPacketOnly','EnableWakeOnMagicPacketOnly'))) {
          if ($want -notcontains $s[0]) { continue }
          $i = @(Get-CimInstance -Namespace root\wmi -ClassName $s[0] |
                 Where-Object { "$($_.InstanceName)".StartsWith($id, [StringComparison]::OrdinalIgnoreCase) }) | Select-Object -First 1
          if (-not $i) { throw "$($s[0]) not found" }
          Set-CimInstance -InputObject $i -Property @{ $s[1] = $true }
        }
        """;

    static Dictionary<string, bool>? Read(string instanceId, out string error)
    {
        var (code, output, err) = Run(ReadScript, instanceId, null);
        error = err;
        if (code != 0) return null;
        var values = Parse(output.Length == 0 ? "{}" : output);
        if (values is null) error = "unexpected output: " + output;
        return values;
    }

    static string Enable(string instanceId, string[] classes)
    {
        var (code, output, err) = Run(EnableScript, instanceId, string.Join(",", classes));
        return code == 0 ? "" : (err + " " + output).Trim();
    }

    /// <summary>The device ID goes in through the environment, never into the script text.</summary>
    static (int Code, string Output, string Error) Run(string script, string instanceId, string? enable)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script })
                psi.ArgumentList.Add(a);
            psi.Environment["NEKODROP_WAKE_DEVICE"] = instanceId;
            if (enable is not null) psi.Environment["NEKODROP_WAKE_ENABLE"] = enable;
            using var p = Process.Start(psi);
            if (p is null) return (-1, "", "cannot start PowerShell");
            var output = p.StandardOutput.ReadToEndAsync();
            var errors = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(30000)) { try { p.Kill(); } catch (Exception) { } return (-1, "", "PowerShell did not finish"); }
            string Text(Task<string> t) => (t.Wait(1000) ? t.Result : "").Replace("\r", " ").Replace("\n", " ").Trim();
            return (p.ExitCode, Text(output), Text(errors));
        }
        catch (Exception e) { return (-1, "", e.Message); }
    }

    internal static IEnumerable<string> SelfTest()
    {
        var on = new Dictionary<string, bool>
        {
            ["MSPower_DeviceEnable"] = true, ["MSPower_DeviceWakeEnable"] = true, ["MSNdis_DeviceWakeOnMagicPacketOnly"] = true,
        };
        var reset = new Dictionary<string, bool>
        {
            ["MSPower_DeviceEnable"] = true, ["MSPower_DeviceWakeEnable"] = false, ["MSNdis_DeviceWakeOnMagicPacketOnly"] = false,
        };
        // #412: the two wake flags came back off.
        if (!ToEnable(on, reset).SequenceEqual(["MSPower_DeviceWakeEnable", "MSNdis_DeviceWakeOnMagicPacketOnly"]))
            yield return "wake: #412 reset not turned on again in order";
        // Never turn anything off, and nothing to do when Windows kept them.
        if (ToEnable(reset, on).Length != 0) yield return "wake: would change settings the user had off";
        if (ToEnable(on, on).Length != 0) yield return "wake: changes settings Windows kept";
        // A setting the device does not have now is left alone.
        if (ToEnable(on, new Dictionary<string, bool> { ["MSPower_DeviceWakeEnable"] = false }).SequenceEqual(["MSPower_DeviceWakeEnable"]) is false)
            yield return "wake: missing settings not skipped";
        // The register proxy has MSPower_* but no MSNdis_*: never saved as the user's.
        if (FromVendorDriver(new Dictionary<string, bool> { ["MSPower_DeviceEnable"] = false, ["MSPower_DeviceWakeEnable"] = false }))
            yield return "wake: proxy driver values taken as the vendor's";
        if (!FromVendorDriver(reset)) yield return "wake: vendor driver values not recognised";
        if (Parse("{\"MSPower_DeviceWakeEnable\":true,\"Other\":true}") is not { Count: 1 } parsed || !parsed["MSPower_DeviceWakeEnable"])
            yield return "wake: PowerShell output not parsed";
        if (Parse("not json") is not null) yield return "wake: bad output accepted";
        if (Parse("{}") is not { Count: 0 }) yield return "wake: empty output not read as no settings";
    }
}
