// SPDX-License-Identifier: GPL-2.0-only
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NekoDrop.Service;

/// <summary>
/// The Wi-Fi networks nekodrop can join itself, like Windows' saved networks:
/// imported from Windows' profiles while Intel's driver has the card, and
/// added when the user connects with a password. Stored encrypted with DPAPI
/// (machine scope) in a file only SYSTEM and Administrators can open, since
/// once nekodrop owns the card Windows' own profiles can no longer be read.
/// </summary>
public sealed class KnownNetworks
{
    public sealed class Entry
    {
        public string Ssid { get; set; } = "";
        public string? Passphrase { get; set; }
        public string? PskHex { get; set; }
        public bool Open { get; set; }
        public bool AutoConnect { get; set; } = true;
        public bool Hidden { get; set; }
        public DateTime LastUsed { get; set; }
        // LastUsed is a request/import hint for Windows hand-back. These two
        // timestamps are only written after the station's IPv4 gateway answers.
        public DateTime LastSuccess { get; set; }
        public DateTime LastManualSuccess { get; set; }
        [JsonIgnore] public bool HasKey => Open || Passphrase is not null || PskHex is not null;
    }

    static string FilePath => Path.Combine(ServiceConfig.Folder, "networks.dat");
    readonly object _lock = new();
    List<Entry> _entries = [];

    public static KnownNetworks Load()
    {
        var k = new KnownNetworks();
        try
        {
            ServiceConfig.RejectReparsePoint(ServiceConfig.Folder);
            ServiceConfig.RejectReparsePoint(FilePath);
            if (File.Exists(FilePath))
            {
                var plain = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, DataProtectionScope.LocalMachine);
                k._entries = JsonSerializer.Deserialize<List<Entry>>(plain) ?? [];
            }
        }
        catch (Exception) { k._entries = []; }
        return k;
    }

    void Save()
    {
        var data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(_entries), null, DataProtectionScope.LocalMachine);
        ServiceConfig.WriteSecureAtomic(FilePath, data);
    }

    public Entry? Find(string ssid)
    {
        lock (_lock) return _entries.FirstOrDefault(e => e.Ssid == ssid);
    }

    public List<Entry> All()
    {
        lock (_lock) return [.. _entries.OrderByDescending(e => e.LastUsed)];
    }

    internal WifiSelection.Profile? SelectionProfile(string ssid)
    {
        lock (_lock)
        {
            var e = _entries.FirstOrDefault(e => e.Ssid == ssid);
            return e is null ? null : new(e.AutoConnect, e.Open, e.Passphrase is not null,
                                          e.PskHex is not null, e.LastSuccess, e.LastManualSuccess);
        }
    }

    internal void ConfirmConnection(string ssid, bool manual, DateTime now)
    {
        lock (_lock)
        {
            if (_entries.FirstOrDefault(e => e.Ssid == ssid) is not { } e) return;
            e.LastSuccess = now;
            e.LastUsed = now;
            if (manual) e.LastManualSuccess = now;
            Save();
        }
    }

    /// <summary>Adds or updates a network (a new password replaces the old one).</summary>
    public void Remember(string ssid, string? passphrase, string? pskHex, bool open,
                         bool? autoConnect = null, bool used = true, bool? hidden = null)
    {
        lock (_lock)
        {
            var e = _entries.FirstOrDefault(x => x.Ssid == ssid);
            if (e is null) _entries.Add(e = new Entry { Ssid = ssid });
            if (passphrase is not null || pskHex is not null || open)
            {
                e.Passphrase = passphrase;
                e.PskHex = pskHex;
                e.Open = open;
            }
            if (autoConnect is bool a) e.AutoConnect = a;
            if (hidden is bool h) e.Hidden = h;
            if (used) e.LastUsed = DateTime.UtcNow;
            Save();
        }
    }

    public bool Forget(string ssid)
    {
        lock (_lock)
        {
            var removed = _entries.RemoveAll(e => e.Ssid == ssid) > 0;
            if (removed) Save();
            return removed;
        }
    }

    public void SetAutoConnect(string ssid, bool on)
    {
        lock (_lock)
        {
            if (_entries.FirstOrDefault(e => e.Ssid == ssid) is { } e)
            {
                e.AutoConnect = on;
                Save();
            }
        }
    }

    /// <summary>Windows' saved profiles (only while Intel's driver has the card).</summary>
    public int ImportFromWindows(Guid interfaceId)
    {
        var profiles = Wlan.SavedProfiles(interfaceId);
        if (profiles.Count == 0) return 0;
        var n = 0;
        var dirty = false;
        lock (_lock)
        {
            foreach (var p in profiles)
            {
                if (_entries.FirstOrDefault(e => e.Ssid == p.Ssid) is { } existing)
                {
                    if (existing.HasKey)
                    {
                        if (p.Hidden && !existing.Hidden) { existing.Hidden = true; dirty = true; }
                        continue;
                    }
                }
                else _entries.Add(existing = new Entry { Ssid = p.Ssid });
                // Updated in place: the last-used and last-success times stay.
                existing.Passphrase = p.Passphrase;
                existing.PskHex = p.PskHex;
                existing.Open = p.Open;
                existing.AutoConnect = p.AutoConnect;
                existing.Hidden = p.Hidden;
                dirty = true;
                n++;
            }
            if (dirty) Save();
        }
        return n;
    }
}
