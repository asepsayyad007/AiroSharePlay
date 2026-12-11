// SPDX-License-Identifier: GPL-2.0-only
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace NekoDrop.Service;

/// <summary>
/// Dead DNS servers left on the "nekodrop" adapter. Some VPN clients (Sangfor
/// EasyConnect) set their own DNS servers on every adapter and, once the VPN is
/// off, do not take them back from this one: Wi-Fi is connected and no name
/// resolves. While the station is up, servers set over the ones from DHCP are
/// asked; when none answers twice in a row and a server from DHCP does, the
/// adapter goes back to the DHCP ones. A VPN in use answers, so it is left alone.
///
/// The servers could also be the user's own, at home only (a Pi-hole), so they
/// are kept in %ProgramData%\nekodrop\station-dns.json and tried once per join:
/// where they answer on this Wi-Fi, they are set again.
/// </summary>
sealed class StationDns(Action<string> say)
{
    internal enum Step { None, CheckOverride, TryParked }

    const int DeadRounds = 2;
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    static string File => Path.Combine(ServiceConfig.Folder, "station-dns.json");

    int _busy, _dead;
    string[] _deadServers = [];
    DateTime _triedParkedFor = DateTime.MinValue;

    /// <summary>One round in the background; a round still running is not doubled.</summary>
    public void Check(NetworkInterface tap, IPAddress source, DateTime joinedAt)
    {
        if (!Guid.TryParse(tap.Id, out var id) || Interlocked.Exchange(ref _busy, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try { await Round(id, tap.Name, source, joinedAt); }
            catch (Exception e) { say("Wi-Fi: DNS check: " + e.Message); }
            finally { Volatile.Write(ref _busy, 0); }
        });
    }

    async Task Round(Guid id, string name, IPAddress source, DateTime joinedAt)
    {
        var (dhcp, set, fromDhcp) = ReadServers(id);
        var parked = Parked();
        switch (Next(dhcp, set, fromDhcp, parked, Encrypted(id), joinedAt != _triedParkedFor))
        {
            case Step.CheckOverride:
                if (!set.SequenceEqual(_deadServers)) { _deadServers = set; _dead = 0; }
                // By Windows' own routes (a VPN in use) or straight out of the adapter.
                if (await AnyAnswers(set, null) || await AnyAnswers(set, source)) { _dead = 0; return; }
                // Wi-Fi itself down, or a login page not passed yet: nothing better to offer.
                if (!await AnyAnswers(fromDhcp, source)) { _dead = 0; return; }
                if (++_dead < DeadRounds) return;
                _dead = 0;
                // Changed in the meantime (a VPN that just connected): judged afresh next round.
                if (!ReadServers(id).Set.SequenceEqual(set)) return;
                Directory.CreateDirectory(ServiceConfig.Folder);
                System.IO.File.WriteAllText(File, JsonSerializer.Serialize(set));
                _triedParkedFor = joinedAt; /* they just failed on this join */
                say(WlanIpv4.Netsh(say, ["interface", "ipv4", "set", "dnsservers", $"name={name}", "source=dhcp"])
                    ? $"Wi-Fi: the DNS servers set on \"{name}\" ({string.Join(", ", set)}) do not answer; using the ones from DHCP ({string.Join(", ", fromDhcp)})"
                    : $"Wi-Fi: the DNS servers set on \"{name}\" ({string.Join(", ", set)}) do not answer, and going back to the ones from DHCP failed");
                return;
            case Step.TryParked:
                _triedParkedFor = joinedAt;
                // Only out of the adapter: a VPN in use sets its servers itself.
                if (!await AnyAnswers(parked, source) || ReadServers(id).Set.Length > 0) return;
                if (WlanIpv4.SetDns(say, name, parked))
                {
                    Forget();
                    say($"Wi-Fi: the DNS servers set on \"{name}\" before ({string.Join(", ", parked)}) answer here; using them again");
                }
                return;
        }
    }

    /// <summary>What a round has to do, from the adapter's settings alone.</summary>
    internal static Step Next(bool dhcp, string[] set, string[] fromDhcp, string[] parked, bool encrypted, bool newJoin)
    {
        // A static address has no DHCP servers to go back to.
        if (!dhcp || fromDhcp.Length == 0) return Step.None;
        if (set.Length == 0) return parked.Length > 0 && newJoin ? Step.TryParked : Step.None;
        // A DNS program on this PC, or DNS over HTTPS (which needs no port 53), is the user's choice.
        if (encrypted || set.Any(s => IPAddress.IsLoopback(IPAddress.Parse(s)))) return Step.None;
        return set.SequenceEqual(fromDhcp) ? Step.None : Step.CheckOverride;
    }

    static (bool Dhcp, string[] Set, string[] FromDhcp) ReadServers(Guid id)
    {
        using var key = Registry.LocalMachine.OpenSubKey(WlanIpv4.KeyPath(id));
        return key is null ? (false, [], [])
            : (key.GetValue("EnableDHCP") is int d && d != 0, WlanIpv4.Multi(key, "NameServer"), WlanIpv4.Multi(key, "DhcpNameServer"));
    }

    static bool Encrypted(Guid id)
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            $@"SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters\{id:B}\DohInterfaceSettings");
        return key is { SubKeyCount: > 0 };
    }

    /// <summary>The servers taken off the adapter because they did not answer.</summary>
    public static string[] Parked()
    {
        try
        {
            return System.IO.File.Exists(File)
                ? [.. (JsonSerializer.Deserialize<string[]>(System.IO.File.ReadAllText(File)) ?? []).Where(WlanIpv4.Usable)] : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    public static void Forget()
    {
        try { System.IO.File.Delete(File); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static async Task<bool> AnyAnswers(string[] servers, IPAddress? source)
    {
        // Two tries: one lost datagram is not a dead server.
        for (int i = 0; i < 2; i++)
            if ((await Task.WhenAll(servers.Select(s => Answers(new IPEndPoint(IPAddress.Parse(s), 53), source, Timeout)))).Any(a => a))
                return true;
        return false;
    }

    /// <summary>Any DNS reply counts, an error code too: the server is there.</summary>
    internal static async Task<bool> Answers(IPEndPoint server, IPAddress? source, TimeSpan timeout)
    {
        try
        {
            using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            if (source is not null) udp.Bind(new IPEndPoint(source, 0));
            await udp.ConnectAsync(server);
            var query = Query((ushort)Random.Shared.Next(1, 65536));
            using var limit = new CancellationTokenSource(timeout);
            await udp.SendAsync(query, SocketFlags.None, limit.Token);
            var reply = new byte[1500];
            while (true)
            {
                int n = await udp.ReceiveAsync(reply, SocketFlags.None, limit.Token);
                if (n >= 12 && reply[0] == query[0] && reply[1] == query[1] && (reply[2] & 0x80) != 0) return true;
            }
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException) { return false; }
    }

    /// <summary>An A query for the name Windows' own connectivity test looks up.</summary>
    static byte[] Query(ushort id)
    {
        var q = new List<byte> { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in "www.msftconnecttest.com".Split('.'))
        {
            q.Add((byte)label.Length);
            q.AddRange(Encoding.ASCII.GetBytes(label));
        }
        q.AddRange([0, 0, 1, 0, 1]);
        return [.. q];
    }

    /// <summary>Checks the decisions, and the query against a UDP socket on this PC.</summary>
    internal static IEnumerable<string> SelfTest()
    {
        string[] vpn = ["26.26.26.53"], isp = ["202.98.192.67", "202.98.198.167"], none = [];
        (string What, Step Got, Step Want)[] cases =
        [
            ("servers set over DHCP", Next(true, vpn, isp, none, false, true), Step.CheckOverride),
            ("DHCP only", Next(true, none, isp, none, false, true), Step.None),
            ("same servers as DHCP", Next(true, isp, isp, none, false, true), Step.None),
            ("static address", Next(false, vpn, isp, vpn, false, true), Step.None),
            ("no servers from DHCP", Next(true, vpn, none, none, false, true), Step.None),
            ("DNS program on this PC", Next(true, ["127.0.0.1"], isp, none, false, true), Step.None),
            ("DNS over HTTPS", Next(true, vpn, isp, none, true, true), Step.None),
            ("kept servers, new join", Next(true, none, isp, vpn, false, true), Step.TryParked),
            ("kept servers, same join", Next(true, none, isp, vpn, false, false), Step.None),
        ];
        foreach (var c in cases)
            if (c.Got != c.Want) yield return $"station DNS: {c.What}: {c.Got}, expected {c.Want}";

        using var server = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        server.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var at = (IPEndPoint)server.LocalEndPoint!;
        if (Answers(at, null, TimeSpan.FromMilliseconds(200)).Result) yield return "station DNS: a silent server counted as answering";
        var buffer = new byte[512];
        server.ReceiveTimeout = 2000;
        server.Receive(buffer); /* the query above */
        var asked = Answers(at, IPAddress.Loopback, TimeSpan.FromSeconds(2));
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        int n = server.ReceiveFrom(buffer, ref from);
        if (n != 12 + 25 + 4) yield return $"station DNS: query is {n} bytes";
        buffer[0] ^= 1; buffer[2] |= 0x80; buffer[3] = 2; /* another id first, then SERVFAIL */
        server.SendTo(buffer, n, SocketFlags.None, from);
        buffer[0] ^= 1;
        server.SendTo(buffer, n, SocketFlags.None, from);
        if (!asked.Result) yield return "station DNS: a reply with an error code not counted as answering";
    }
}
