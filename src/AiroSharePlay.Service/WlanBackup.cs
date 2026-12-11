// SPDX-License-Identifier: GPL-2.0-only
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace NekoDrop.Service;

/// <summary>
/// Keeps Windows' saved Wi-Fi networks across the card changing hands.
/// Windows files them per WLAN interface; while nekodrop holds the card there
/// is none, and when Intel's driver comes back the interface can get a new
/// GUID, which leaves every saved network behind under the old one.
///
/// Before the card is taken, the all-user profiles are copied to
/// %ProgramData%\nekodrop\wlan-backup (SYSTEM and Administrators only). Keys
/// stay as Windows keeps them (protected=true, encrypted for this machine):
/// the backup is no easier to read than Windows' own store. Once Intel's
/// interface is back, every backed-up profile it does not have is added
/// again, and so is any profile left in this device's former interface folder in
/// Windows' store (networks lost before this backup existed). A profile that
/// is already there is never overwritten.
/// </summary>
public static class WlanBackup
{
    /// <summary>The boot restore, a give-back and a take can overlap.</summary>
    static readonly object Gate = new();

    static string Dir => Path.Combine(ServiceConfig.Folder, "wlan-backup");

    /// <summary>Windows' own profile store, one folder per interface GUID.</summary>
    static string WindowsStore => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Microsoft", "Wlansvc", "Profiles", "Interfaces");

    /// <summary>Ids: Windows' ID of each 802.1X profile, which its sign-in is filed under (WlanUserData, #334).</summary>
    sealed record Index(string Interface, List<string> Profiles, string? InstanceId = null, Dictionary<string, Guid>? Ids = null);

    /// <summary>Profile name to Windows' ID (the file name in its store) for an interface's 802.1X profiles.</summary>
    static Dictionary<string, Guid> EnterpriseIds(Guid iface)
    {
        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
        try
        {
            var dir = Path.Combine(WindowsStore, iface.ToString("B"));
            if (Directory.Exists(dir))
                foreach (var f in Directory.GetFiles(dir, "*.xml"))
                {
                    if (!Guid.TryParse(Path.GetFileNameWithoutExtension(f), out var id)) continue;
                    var xml = File.ReadAllText(f);
                    if (WlanUserData.Enterprise(xml) && ProfileName(xml) is { } name) ids[name] = id;
                }
        }
        catch (Exception) { /* without the IDs Windows asks to sign in again, as before */ }
        return ids;
    }

    static bool WasInterfaceOf(Guid guid, string instanceId)
    {
        var path = $@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Network\{{4d36e972-e325-11ce-bfc1-08002be10318}}\{guid:B}\Connection";
        return string.Equals(Microsoft.Win32.Registry.GetValue(path, "PnpInstanceID", null) as string,
                             instanceId, StringComparison.OrdinalIgnoreCase);
    }

    // A backup made before the PCI instance was recorded may belong to a USB WLAN.
    // Keep unrelated snapshots in place. The first card keeps the standalone restore path.
    static string BackupDirectory(string instanceId, Guid current)
    {
        ServiceConfig.RejectReparsePoint(Dir);
        var root = LoadIndex(Dir);
        if (root is null && !File.Exists(Path.Combine(Dir, "index.json")) &&
            (!Directory.Exists(Dir) || !Directory.EnumerateFiles(Dir, "*.xml").Any())) return Dir;
        if (root is not null && (root.InstanceId is not null
            ? string.Equals(root.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase)
            : Guid.TryParse(root.Interface, out var old) && (old == current || WasInterfaceOf(old, instanceId)))) return Dir;
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(instanceId.ToUpperInvariant()));
        var directory = Path.Combine(Dir, Convert.ToHexString(hash));
        ServiceConfig.RejectReparsePoint(directory);
        return directory;
    }

    /// <summary>
    /// Copies the all-user profiles of the WLAN interface (call while Intel's
    /// driver has the card). Profiles that disappeared from the same interface
    /// were deleted by the user and leave the backup too; with a different
    /// interface GUID nothing is dropped, since that is the loss being guarded
    /// against. Returns the number of profiles in the backup.
    /// </summary>
    public static int Save(Action<string> say, Card.Info card)
    {
        if (card.NetworkInterfaceId is not Guid guid) return -1;
        lock (Gate) return SaveLocked(say, guid, card.InstanceId);
    }

    static int SaveLocked(Action<string> say, Guid g, string instanceId)
    {
        if (!Open(out var h)) return -1;
        try
        {
            if (!Interfaces(h).Contains(g)) return -1;
            var current = new Dictionary<string, string>();
            foreach (var (name, flags) in ProfileNames(h, g, requireList: true))
            {
                // Group policy profiles come back by themselves; per-user ones
                // can only be read and written in that user's session.
                if ((flags & (WLAN_PROFILE_GROUP_POLICY | WLAN_PROFILE_USER)) != 0) continue;
                uint f = 0; /* keys stay encrypted (protected=true) */
                int error = WlanGetProfile(h, ref g, name, IntPtr.Zero, out var xmlPtr, ref f, out _);
                if (error != 0) throw new System.ComponentModel.Win32Exception(error);
                try { current[name] = Marshal.PtrToStringUni(xmlPtr) ?? ""; }
                finally { WlanFreeMemory(xmlPtr); }
            }

            ServiceConfig.EnsureSecureDirectory();
            ServiceConfig.EnsureSecureDirectory(Dir);
            var directory = BackupDirectory(instanceId, g);
            ServiceConfig.EnsureSecureDirectory(directory);
            var old = LoadIndex(directory);
            var keep = new List<string>();
            if (old is not null && !string.Equals(old.Interface, g.ToString(), StringComparison.OrdinalIgnoreCase))
                keep.AddRange(old.Profiles.Where(p => !current.ContainsKey(p) && File.Exists(FileFor(directory, p))));
            foreach (var (name, xml) in current)
            {
                var path = FileFor(directory, name);
                ServiceConfig.RejectReparsePoint(path);
                File.WriteAllText(path, xml, Encoding.UTF8);
            }
            var names = current.Keys.Concat(keep).ToList();
            var ids = EnterpriseIds(g);
            foreach (var name in keep)
                if (old?.Ids is { } oldIds && oldIds.TryGetValue(name, out var oldId)) ids.TryAdd(name, oldId);
            // Files of profiles the user deleted go too.
            foreach (var f in Directory.GetFiles(directory, "*.xml"))
                if (!names.Any(n => string.Equals(FileFor(directory, n), f, StringComparison.OrdinalIgnoreCase)))
                    File.Delete(f);
            File.WriteAllText(Path.Combine(directory, "index.json"), JsonSerializer.Serialize(new Index(g.ToString(), names, instanceId, ids)));
            if (current.Count > 0 || keep.Count > 0)
                say($"Wi-Fi: backed up {current.Count} saved network(s) of Windows" +
                    (keep.Count > 0 ? $" (and kept {keep.Count} from an earlier interface)" : ""));
            return names.Count;
        }
        catch (Exception e)
        {
            say("Wi-Fi: could not back up Windows' saved networks: " + e.Message);
            return -1;
        }
        finally { WlanCloseHandle(h, IntPtr.Zero); }
    }

    /// <summary>
    /// Adds back every backed-up profile (and every profile stranded in another
    /// interface's folder) that the current WLAN interface lacks. Waits up to
    /// `wait` for Intel's interface to appear. Returns the number added.
    /// </summary>
    public static int Restore(Action<string> say, TimeSpan wait, string instanceId, CancellationToken token = default,
                              string? hardwareMac = null, string? preferredSsid = null)
    {
        try
        {
            var end = DateTime.UtcNow + wait;
            while (true)
            {
                if (token.IsCancellationRequested) return 0;
                if (Open(out var h))
                {
                    try
                    {
                        if (Card.NetworkInterfaceId(instanceId) is Guid g && Interfaces(h).Contains(g))
                            lock (Gate) return RestoreTo(h, g, instanceId, say, token, hardwareMac, preferredSsid);
                    }
                    finally { WlanCloseHandle(h, IntPtr.Zero); }
                }
                if (DateTime.UtcNow >= end) return 0;
                if (token.WaitHandle.WaitOne(1000)) return 0;
            }
        }
        catch (Exception e)
        {
            say("Wi-Fi: could not restore Windows' saved networks: " + e.Message);
            return 0;
        }
    }

    internal static bool NativeInterfacePresent(string instanceId)
    {
        Guid? id;
        try { id = Card.NetworkInterfaceId(instanceId); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // PnP can remove the driver's registry key while the device restarts.
            return false;
        }
        if (id is not Guid guid || !Open(out var handle)) return false;
        try { return Interfaces(handle).Contains(guid); }
        finally { WlanCloseHandle(handle, IntPtr.Zero); }
    }

    /// <summary>
    /// After the vendor driver gets the card back: restore the saved profiles,
    /// then ask Windows to join its default saved network if needed. Returns false
    /// if Wi-Fi should be connected but IPv4 is unusable, so the caller can retry through PnP.
    /// </summary>
    public static bool RestoreAndConnect(Action<string> say, string instanceId, string? preferredSsid = null, CancellationToken token = default,
                                         string? hardwareMac = null)
    {
        if (token.IsCancellationRequested) return false;
        // A static IPv4 setup set by hand comes back first, before Windows joins
        // and DHCP answers on an interface that lost it (#225).
        bool ipv4Restored = false;
        if (Card.NetworkInterfaceId(instanceId) is Guid back)
        {
            WlanIpv4.Restore(say, back, TimeSpan.FromSeconds(15), token);
            ipv4Restored = true;
        }
        if (token.IsCancellationRequested) return false;
        // Windows often auto-joins as soon as the Intel interface is back.
        // Wlan.Current can still fail for a few seconds on that fresh
        // interface; the IP state is the ground truth, and avoids a pointless
        // ConnectDefault / 10 s IPv4 wait.
        if (Card.NetworkInterfaceId(instanceId) is Guid current && Wlan.Ipv4Ready(current)) return true;
        Restore(say, TimeSpan.FromSeconds(60), instanceId, token, hardwareMac, preferredSsid);
        if (token.IsCancellationRequested) return false;
        if (Card.NetworkInterfaceId(instanceId) is not Guid guid) return false;
        if (!ipv4Restored) WlanIpv4.Restore(say, guid, TimeSpan.FromSeconds(15), token);
        if (Wlan.Ipv4Ready(guid)) return true;
        if (Wlan.Current(out _, readKey: false, interfaceId: guid) is not null)
            return Wlan.WaitForIpv4(guid, TimeSpan.FromSeconds(10), token);
        if (Wlan.SoftwareRadioEnabled(guid) == false)
        {
            say("Wi-Fi: Windows software radio is Off; skipping reconnect");
            return true;
        }
        if (Wlan.WiredUp())
        {
            say("Wi-Fi: a wired connection is up; not reconnecting Windows to Wi-Fi");
            return true;
        }
        return Wlan.ConnectDefault(guid, say, preferredSsid, token) &&
               Wlan.WaitForIpv4(guid, TimeSpan.FromSeconds(10), token);
    }

    static int RestoreTo(IntPtr h, Guid guid, string instanceId, Action<string> say, CancellationToken token,
                         string? hardwareMac, string? preferredSsid)
    {
        var have = ProfileNames(h, guid).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var candidates = new List<(string Name, string Xml, string From)>();
        var signIns = new Dictionary<string, Guid>(StringComparer.Ordinal);
        // The backup only speaks for another interface: on the one it was taken
        // from, a missing profile is one the user deleted.
        var directory = BackupDirectory(instanceId, guid);
        var index = LoadIndex(directory);
        var fromBackup = index is not null && !string.Equals(index.Interface, guid.ToString(), StringComparison.OrdinalIgnoreCase);
        if (fromBackup)
        {
            foreach (var (name, id) in index!.Ids ?? []) signIns[name] = id;
            foreach (var name in index.Profiles)
            {
                var path = FileFor(directory, name);
                if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                    candidates.Add((name, File.ReadAllText(path, Encoding.UTF8), "backup"));
            }
        }
        // Profiles stranded under an interface that is no longer there (lost
        // before this backup existed, or by a card re-detected outside
        // nekodrop). Each such folder is taken in once, so a network the user
        // deletes afterwards stays deleted.
        var present = Interfaces(h);
        var done = LoadDone(directory);
        var newlyDone = new List<string>();
        try
        {
            if (Directory.Exists(WindowsStore))
                foreach (var dir in Directory.GetDirectories(WindowsStore))
                {
                    if (!Guid.TryParse(Path.GetFileName(dir), out var other) || present.Contains(other) || !WasInterfaceOf(other, instanceId)) continue;
                    if (done.Contains(other.ToString())) continue;
                    newlyDone.Add(other.ToString());
                    foreach (var f in Directory.GetFiles(dir, "*.xml"))
                    {
                        var xml = File.ReadAllText(f);
                        if (ProfileName(xml) is not { } n) continue;
                        candidates.Add((n, xml, "old interface"));
                        if (WlanUserData.Enterprise(xml) && Guid.TryParse(Path.GetFileNameWithoutExtension(f), out var id)) signIns.TryAdd(n, id);
                    }
                }
        }
        catch (Exception) { /* the store is SYSTEM's; nothing to recover from it then */ }

        // A removed vendor interface loses its registry mapping, but WLAN records the
        // local MAC and interface GUID of each successful security/association handshake.
        if (have.Count == 0 && candidates.Count == 0 && !token.IsCancellationRequested &&
            hardwareMac is not null && !string.IsNullOrEmpty(preferredSsid) &&
            HistoricalProfile(present, hardwareMac, preferredSsid) is { } prior)
            candidates.Add((prior.Name, prior.Xml, "previous native connection"));

        // Right after each profile is added: Windows may join it within a second or two,
        // and asks for the password if its sign-in is not there yet.
        void MoveSignIn(string name)
        {
            if (!signIns.TryGetValue(name, out var from)) return;
            for (int i = 0; i < 10; i++)
            {
                if (EnterpriseIds(guid).TryGetValue(name, out var to))
                {
                    signIns.Remove(name);
                    if (from == to) return;
                    say(WlanUserData.Move(from, to) > 0
                        ? "Wi-Fi: kept the 802.1X sign-in of a restored network"
                        : "Wi-Fi: no 802.1X sign-in to carry over for a restored network");
                    return;
                }
                if (token.WaitHandle.WaitOne(50)) return;
            }
            say("Wi-Fi: a restored 802.1X network has no ID in Windows' store; its sign-in was not carried over");
        }
        // Already back by themselves, but possibly under another ID.
        foreach (var name in signIns.Keys.Where(have.Contains).ToList()) MoveSignIn(name);

        int added = 0, failed = 0;
        var pending = candidates.Where(c => !have.Contains(c.Name)).ToList();
        // Right after the card goes back to Intel's driver its interface exists
        // but is not ready: every profile fails with ERROR_INVALID_STATE (#18).
        // Those are tried again for a while instead of being given up.
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            var notReady = new List<(string Name, string Xml, string From)>();
            failed = 0;
            foreach (var c in pending)
            {
                if (token.IsCancellationRequested) return added;
                if (have.Contains(c.Name)) continue;
                var g = guid;
                var rc = WlanSetProfile(h, ref g, 0, c.Xml, null, false, IntPtr.Zero, out var reason);
                // A protected key Windows will not take on this interface
                // (error 50, reason KEY_MISMATCH, #157): unwrap it here, as
                // SYSTEM, and hand it over in the clear; Windows stores it
                // encrypted again.
                if (rc != 0 && rc != ERROR_INVALID_STATE && rc != ERROR_ALREADY_EXISTS && Unprotected(c.Xml) is { } clear)
                {
                    var rc2 = WlanSetProfile(h, ref g, 0, clear, null, false, IntPtr.Zero, out var reason2);
                    if (rc2 == 0 || rc2 == ERROR_INVALID_STATE) { rc = rc2; reason = reason2; }
                    else say($"Wi-Fi: a saved network from the {c.From} was refused with its key unwrapped too (error {rc2}, reason {reason2})");
                }
                if (rc == 0) { have.Add(c.Name); added++; MoveSignIn(c.Name); }
                else if (rc == ERROR_INVALID_STATE) notReady.Add(c);
                else if (rc != ERROR_ALREADY_EXISTS)
                {
                    failed++;
                    say($"Wi-Fi: could not restore a saved network from the {c.From} (error {rc}, reason {reason})");
                }
            }
            if (notReady.Count == 0 || DateTime.UtcNow >= until)
            {
                failed += notReady.Count;
                if (notReady.Count > 0)
                    say($"Wi-Fi: {notReady.Count} saved network(s) not restored yet: the Wi-Fi interface is not ready (kept for the next try)");
                break;
            }
            pending = notReady;
            if (token.WaitHandle.WaitOne(2000)) return added;
        }
        if (added > 0) say($"Wi-Fi: restored {added} saved network(s) to Windows");
        // Nothing is marked as done while a profile is still missing: the
        // next start tries the backup and the old folders again.
        if (failed > 0) return added;

        ServiceConfig.EnsureSecureDirectory();
        ServiceConfig.EnsureSecureDirectory(Dir);
        ServiceConfig.EnsureSecureDirectory(directory);
        if (fromBackup)
            File.WriteAllText(Path.Combine(directory, "index.json"), JsonSerializer.Serialize(index! with { Interface = guid.ToString(), InstanceId = instanceId, Ids = EnterpriseIds(guid) }));
        if (newlyDone.Count > 0)
            File.AppendAllLines(Path.Combine(directory, "imported-interfaces.txt"), newlyDone);
        return added;
    }

    static HashSet<string> LoadDone(string directory)
    {
        var path = Path.Combine(directory, "imported-interfaces.txt");
        try
        {
            if (!File.Exists(path)) return [];
            ServiceConfig.RejectReparsePoint(path);
            return File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l != "")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception) { return []; }
    }

    static HashSet<Guid> Interfaces(IntPtr h)
    {
        var result = new HashSet<Guid>();
        if (WlanEnumInterfaces(h, IntPtr.Zero, out var list) != 0) return result;
        try
        {
            // WLAN_INTERFACE_INFO_LIST: count, index, then 532-byte entries starting with the GUID.
            int n = Marshal.ReadInt32(list);
            for (int i = 0; i < n; i++) result.Add(Marshal.PtrToStructure<Guid>(list + 8 + i * 532));
        }
        finally { WlanFreeMemory(list); }
        return result;
    }

    /// <summary>
    /// The profile with its protected key decrypted (protected=false), or null
    /// when it has no protected key or the key cannot be decrypted here.
    /// </summary>
    static string? Unprotected(string xml)
    {
        try
        {
            var doc = System.Xml.Linq.XDocument.Parse(xml);
            var root = doc.Root;
            if (root is null) return null;
            var ns = root.Name.Namespace;
            var shared = root.Descendants(ns + "sharedKey").FirstOrDefault();
            var isProtected = shared?.Element(ns + "protected");
            var key = shared?.Element(ns + "keyMaterial");
            if (isProtected is null || key is null ||
                !string.Equals(isProtected.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase)) return null;
            var plain = System.Security.Cryptography.ProtectedData.Unprotect(
                Convert.FromHexString(key.Value.Trim()), null,
                System.Security.Cryptography.DataProtectionScope.LocalMachine);
            var text = Encoding.UTF8.GetString(plain).TrimEnd('\0');
            if (text.Length == 0) return null;
            key.Value = text;
            isProtected.Value = "false";
            return doc.Declaration is null ? doc.ToString() : doc.Declaration + "\n" + doc.ToString();
        }
        catch (Exception) { return null; }
    }

    static (string Name, string Xml)? HistoricalProfile(HashSet<Guid> present, string hardwareMac, string ssid)
    {
        try
        {
            using var fields = new System.Diagnostics.Eventing.Reader.EventLogPropertySelector(
                new[] { "Event/EventData/Data[@Name='Adapter']", "Event/EventData/Data[@Name='DeviceGuid']",
                        "Event/EventData/Data[@Name='SSID']" });
            var query = new System.Diagnostics.Eventing.Reader.EventLogQuery(
                "Microsoft-Windows-WLAN-AutoConfig/Operational", System.Diagnostics.Eventing.Reader.PathType.LogName,
                $"*[System[EventID=11005] and EventData[Data[@Name='LocalMac']='{hardwareMac}']]") { ReverseDirection = true };
            using var log = new System.Diagnostics.Eventing.Reader.EventLogReader(query);
            var checkedGuids = new HashSet<Guid>(present);
            for (int i = 0; i < 128; ++i)
            {
                using var ev = log.ReadEvent() as System.Diagnostics.Eventing.Reader.EventLogRecord;
                if (ev is null) break;
                var data = ev.GetPropertyValues(fields);
                if (data[0] is not string model || !(model.Contains("MT7925", StringComparison.OrdinalIgnoreCase) ||
                                                       model.Contains("RZ717", StringComparison.OrdinalIgnoreCase)) ||
                    !Guid.TryParse(data[1]?.ToString(), out var old) || !string.Equals(data[2]?.ToString(), ssid, StringComparison.Ordinal) ||
                    !checkedGuids.Add(old)) continue;
                var dir = Path.Combine(WindowsStore, old.ToString("B"));
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*.xml"))
                {
                    var xml = File.ReadAllText(file);
                    var root = System.Xml.Linq.XElement.Parse(xml);
                    var ns = root.Name.Namespace;
                    if (root.Element(ns + "SSIDConfig")?.Element(ns + "SSID")?.Element(ns + "name")?.Value == ssid &&
                        root.Element(ns + "name")?.Value is { Length: > 0 } name) return (name, xml);
                }
            }
        }
        catch (Exception) { /* The normal backup remains usable when log history has expired. */ }
        return null;
    }

    static string? ProfileName(string xml)
    {
        try
        {
            var doc = System.Xml.Linq.XDocument.Parse(xml);
            var ns = doc.Root?.Name.Namespace ?? System.Xml.Linq.XNamespace.None;
            return doc.Root?.Element(ns + "name")?.Value;
        }
        catch (Exception) { return null; }
    }

    static Index? LoadIndex(string directory)
    {
        var path = Path.Combine(directory, "index.json");
        try
        {
            if (!File.Exists(path)) return null;
            ServiceConfig.RejectReparsePoint(path);
            return JsonSerializer.Deserialize<Index>(File.ReadAllText(path));
        }
        catch (Exception) { return null; }
    }

    /// <summary>A profile name can hold any character: the file is named by its hex.</summary>
    static string FileFor(string directory, string name) => Path.Combine(directory, Convert.ToHexString(Encoding.UTF8.GetBytes(name)) + ".xml");

    static bool Open(out IntPtr h) => WlanOpenHandle(2, IntPtr.Zero, out _, out h) == 0;

    static List<(string Name, uint Flags)> ProfileNames(IntPtr h, Guid guid, bool requireList = false)
    {
        var result = new List<(string, uint)>();
        int error = WlanGetProfileList(h, ref guid, IntPtr.Zero, out var list);
        if (error != 0)
        {
            if (requireList) throw new System.ComponentModel.Win32Exception(error);
            return result;
        }
        try
        {
            // WLAN_PROFILE_INFO_LIST: count, index, then WCHAR[256] + flags (516 bytes) each.
            int n = Marshal.ReadInt32(list);
            for (int i = 0; i < n; i++)
            {
                var item = list + 8 + i * 516;
                result.Add((Marshal.PtrToStringUni(item, 256).TrimEnd('\0'), (uint)Marshal.ReadInt32(item + 512)));
            }
        }
        finally { WlanFreeMemory(list); }
        return result;
    }

    const uint WLAN_PROFILE_GROUP_POLICY = 1, WLAN_PROFILE_USER = 2;
    const int ERROR_ALREADY_EXISTS = 183;
    const int ERROR_INVALID_STATE = 5023;

    [DllImport("wlanapi.dll")] static extern int WlanOpenHandle(uint version, IntPtr reserved, out uint negotiated, out IntPtr handle);
    [DllImport("wlanapi.dll")] static extern int WlanCloseHandle(IntPtr handle, IntPtr reserved);
    [DllImport("wlanapi.dll")] static extern int WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);
    [DllImport("wlanapi.dll")] static extern int WlanGetProfileList(IntPtr handle, ref Guid iface, IntPtr reserved, out IntPtr list);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] static extern int WlanGetProfile(IntPtr handle, ref Guid iface,
        string profile, IntPtr reserved, out IntPtr xml, ref uint flags, out uint access);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] static extern int WlanSetProfile(IntPtr handle, ref Guid iface,
        uint flags, string xml, string? security, bool overwrite, IntPtr reserved, out uint reason);
    [DllImport("wlanapi.dll")] static extern void WlanFreeMemory(IntPtr memory);
}
