using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace AiroSharePlay.Core;

/// <summary>
/// Lightweight UDP 5353 mDNS responder so Apple devices can resolve &lt;host&gt;.local
/// and discover _airoshareplay._tcp.local directly on the LAN without IP changes
/// breaking iOS Shortcuts.
/// </summary>
public sealed class MdnsResponder : IDisposable
{
    static readonly IPAddress MulticastGroup = IPAddress.Parse("224.0.0.251");
    const int MdnsPort = 5353;
    const ushort TypeA = 1, TypePtr = 12, TypeTxt = 16, TypeSrv = 33, TypeAny = 255;

    readonly object _gate = new();
    Socket? _sock;
    CancellationTokenSource? _cts;
    readonly HashSet<IPAddress> _joined = [];

    string _hostLabel = "airoshareplay";
    string _serviceName = "AiroSharePlay";
    int _port = 47890;

    public string HostFqdn { get { lock (_gate) return $"{_hostLabel}.local"; } }

    public void Start(string hostLabel, string serviceName, int port)
    {
        lock (_gate)
        {
            _hostLabel = SettingsStore.SanitizeMdnsLabel(hostLabel);
            _serviceName = string.IsNullOrWhiteSpace(serviceName) ? "AiroSharePlay" : serviceName.Trim();
            _port = port is >= 1024 and <= 65535 ? port : 47890;
            if (_sock is not null)
            {
                AnnounceLocked();
                return;
            }

            try
            {
                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                sock.ExclusiveAddressUse = false;
                sock.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
                try
                {
                    sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
                    sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
                }
                catch { }
                sock.ReceiveTimeout = 500;
                _sock = sock;
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                JoinInterfacesLocked();
                AnnounceLocked();
                _ = Task.Run(() => RecvLoop(sock, token), token);
                _ = Task.Run(() => RefreshLoop(token), token);
                AppLogger.Write("mdns", $"Advertising {_hostLabel}.local and _airoshareplay._tcp.local -> port {_port}");
            }
            catch (Exception ex)
            {
                AppLogger.Write("mdns", $"mDNS listener skipped: {ex.Message}");
            }
        }
    }

    public void Stop()
    {
        Socket? sock;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _cts;
            sock = _sock;
            _cts = null;
            _sock = null;
            if (sock is not null) SendGoodbyeLocked(sock);
            _joined.Clear();
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        try { sock?.Close(); } catch { }
    }

    public void Dispose() => Stop();

    public static IReadOnlyList<IPAddress> GetLanIpv4Addresses()
    {
        var list = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var desc = $"{nic.Name} {nic.Description}";
                if (desc.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Loopback", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var bytes = ua.Address.GetAddressBytes();
                    if (bytes[0] == 127 || (bytes[0] == 169 && bytes[1] == 254)) continue;
                    if (!list.Contains(ua.Address)) list.Add(ua.Address);
                }
            }
        }
        catch { }
        return list;
    }

    void RefreshLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                Task.Delay(10000, token).Wait(token);
                lock (_gate)
                {
                    if (_sock is null) break;
                    if (JoinInterfacesLocked()) AnnounceLocked();
                }
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    void RecvLoop(Socket sock, CancellationToken token)
    {
        var buf = new byte[4096];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        while (!token.IsCancellationRequested)
        {
            try
            {
                int n = sock.ReceiveFrom(buf, ref remote);
                if (n >= 12 && remote is IPEndPoint ep)
                    HandleQuery(buf.AsSpan(0, n), ep);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut) { }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { if (token.IsCancellationRequested) break; }
        }
    }

    bool JoinInterfacesLocked()
    {
        if (_sock is null) return false;
        bool added = false;
        foreach (var ip in GetLanIpv4Addresses())
        {
            if (_joined.Contains(ip)) continue;
            try
            {
                _sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(MulticastGroup, ip));
                _joined.Add(ip);
                added = true;
            }
            catch { }
        }
        return added;
    }

    void AnnounceLocked()
    {
        if (_sock is null) return;
        foreach (var ip in GetLanIpv4Addresses())
        {
            var pkt = BuildResponsePacket(ip, ttl: 120, includeA: true, includeSvc: true, qid: 0);
            SendOnInterface(_sock, pkt, ip, null);
        }
    }

    void SendGoodbyeLocked(Socket sock)
    {
        foreach (var ip in GetLanIpv4Addresses())
        {
            var pkt = BuildResponsePacket(ip, ttl: 0, includeA: true, includeSvc: true, qid: 0);
            SendOnInterface(sock, pkt, ip, null);
        }
    }

    void HandleQuery(ReadOnlySpan<byte> buf, IPEndPoint remote)
    {
        var questions = ParseQuestions(buf);
        if (questions.Count == 0) return;

        var ips = GetLanIpv4Addresses();
        if (ips.Count == 0) return;

        var remoteBytes = remote.Address.GetAddressBytes();
        var nearIp = ips.FirstOrDefault(ip =>
        {
            var b = ip.GetAddressBytes();
            return b[0] == remoteBytes[0] && b[1] == remoteBytes[1] && b[2] == remoteBytes[2];
        }) ?? ips[0];

        lock (_gate)
        {
            if (_sock is null) return;
            string hostName = $"{_hostLabel}.local";
            string svcType = "_airoshareplay._tcp.local";
            string svcInst = $"{SanitizeInstanceLabel(_serviceName)}.{svcType}";

            bool wantA = false, wantPtr = false, wantSrvTxt = false, unicastReply = false;
            foreach (var q in questions)
            {
                bool any = q.Type == TypeAny;
                if (q.Name == hostName && (q.Type == TypeA || any)) { wantA = true; if (q.Qu) unicastReply = true; }
                else if (q.Name == svcType && (q.Type == TypePtr || any)) { wantPtr = true; wantSrvTxt = true; wantA = true; if (q.Qu) unicastReply = true; }
                else if (q.Name == svcInst && (q.Type is TypeSrv or TypeTxt || any)) { wantSrvTxt = true; wantA = true; if (q.Qu) unicastReply = true; }
                else if (q.Name == "_services._dns-sd._udp.local" && (q.Type == TypePtr || any)) { wantPtr = true; if (q.Qu) unicastReply = true; }
            }

            if (!wantA && !wantPtr && !wantSrvTxt) return;

            ushort qid = remote.Port != MdnsPort ? BinaryPrimitives.ReadUInt16BigEndian(buf[..2]) : (ushort)0;
            var pkt = BuildResponsePacket(nearIp, ttl: 120, includeA: wantA, includeSvc: wantPtr || wantSrvTxt, qid: qid);
            if (remote.Port != MdnsPort)
            {
                SendOnInterface(_sock, pkt, null, remote);
            }
            else
            {
                if (unicastReply) SendOnInterface(_sock, pkt, null, new IPEndPoint(remote.Address, MdnsPort));
                SendOnInterface(_sock, pkt, nearIp, null);
            }
        }
    }

    byte[] BuildResponsePacket(IPAddress ip, uint ttl, bool includeA, bool includeSvc, ushort qid)
    {
        var answers = new List<byte[]>();
        string[] hostLabels = [_hostLabel, "local"];
        string[] svcTypeLabels = ["_airoshareplay", "_tcp", "local"];
        string[] svcInstLabels = [SanitizeInstanceLabel(_serviceName), "_airoshareplay", "_tcp", "local"];
        string[] metaLabels = ["_services", "_dns-sd", "_udp", "local"];

        if (includeSvc)
        {
            answers.Add(MakeRecord(svcTypeLabels, TypePtr, ttl, EncodeName(svcInstLabels), flush: false));
            answers.Add(MakeRecord(metaLabels, TypePtr, ttl, EncodeName(svcTypeLabels), flush: false));
            answers.Add(MakeRecord(svcInstLabels, TypeSrv, ttl, BuildSrvData((ushort)_port, hostLabels), flush: true));
            answers.Add(MakeRecord(svcInstLabels, TypeTxt, ttl, BuildTxtData($"path=/", $"mdns={_hostLabel}.local", $"port={_port}"), flush: true));
        }
        if (includeA)
        {
            answers.Add(MakeRecord(hostLabels, TypeA, ttl, ip.GetAddressBytes(), flush: true));
        }

        using var ms = new MemoryStream();
        Span<byte> hdr = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(hdr[..2], qid);
        BinaryPrimitives.WriteUInt16BigEndian(hdr[2..4], 0x8400);
        BinaryPrimitives.WriteUInt16BigEndian(hdr[6..8], (ushort)answers.Count);
        ms.Write(hdr);
        foreach (var rr in answers) ms.Write(rr);
        return ms.ToArray();
    }

    static byte[] BuildSrvData(ushort port, string[] target)
    {
        var hostBytes = EncodeName(target);
        var buf = new byte[6 + hostBytes.Length];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), port);
        hostBytes.CopyTo(buf, 6);
        return buf;
    }

    static byte[] BuildTxtData(params string[] entries)
    {
        using var ms = new MemoryStream();
        foreach (var e in entries)
        {
            var b = Encoding.UTF8.GetBytes(e);
            int len = Math.Min(255, b.Length);
            ms.WriteByte((byte)len);
            ms.Write(b, 0, len);
        }
        return ms.ToArray();
    }

    static byte[] MakeRecord(string[] labels, ushort type, uint ttl, byte[] rdata, bool flush)
    {
        var name = EncodeName(labels);
        var buf = new byte[name.Length + 10 + rdata.Length];
        name.CopyTo(buf, 0);
        int p = name.Length;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(p, 2), type);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(p + 2, 2), flush ? (ushort)0x8001 : (ushort)0x0001);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(p + 4, 4), ttl);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(p + 8, 2), (ushort)rdata.Length);
        rdata.CopyTo(buf, p + 10);
        return buf;
    }

    static byte[] EncodeName(string[] labels)
    {
        using var ms = new MemoryStream();
        foreach (var l in labels)
        {
            if (string.IsNullOrEmpty(l)) continue;
            var b = Encoding.UTF8.GetBytes(l);
            int len = Math.Min(63, b.Length);
            ms.WriteByte((byte)len);
            ms.Write(b, 0, len);
        }
        ms.WriteByte(0);
        return ms.ToArray();
    }

    static string SanitizeInstanceLabel(string s)
    {
        var clean = new string(s.Trim().Where(c => c >= 0x20 && c != '.').ToArray());
        return string.IsNullOrEmpty(clean) ? "AiroSharePlay" : (clean.Length > 48 ? clean[..48] : clean);
    }

    public static List<(string Name, ushort Type, bool Qu)> ParseQuestions(ReadOnlySpan<byte> buf)
    {
        var result = new List<(string, ushort, bool)>();
        if (buf.Length < 12) return result;
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(buf[2..4]);
        if ((flags & 0x8000) != 0) return result; // Ignore responses
        int qd = BinaryPrimitives.ReadUInt16BigEndian(buf[4..6]);
        int pos = 12;
        for (int q = 0; q < qd && pos < buf.Length; q++)
        {
            var (name, next) = ReadDnsName(buf, pos);
            if (name is null || next + 4 > buf.Length) break;
            ushort qtype = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(next, 2));
            ushort qcls = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(next + 2, 2));
            result.Add((name.ToLowerInvariant(), qtype, (qcls & 0x8000) != 0));
            pos = next + 4;
        }
        return result;
    }

    static (string? Name, int NextOffset) ReadDnsName(ReadOnlySpan<byte> buf, int at)
    {
        var parts = new List<string>();
        int next = -1;
        for (int hops = 0; hops < 64 && at < buf.Length; hops++)
        {
            byte len = buf[at];
            if (len == 0)
            {
                if (next < 0) next = at + 1;
                return (string.Join('.', parts), next);
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (at + 1 >= buf.Length) return (null, buf.Length);
                if (next < 0) next = at + 2;
                at = ((len & 0x3F) << 8) | buf[at + 1];
                continue;
            }
            if (at + 1 + len > buf.Length) return (null, buf.Length);
            parts.Add(Encoding.UTF8.GetString(buf.Slice(at + 1, len)));
            at += 1 + len;
        }
        return (null, buf.Length);
    }

    static void SendOnInterface(Socket sock, byte[] pkt, IPAddress? ifaceIp, IPEndPoint? unicastTo)
    {
        try
        {
            if (ifaceIp is not null)
                sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, ifaceIp.GetAddressBytes());
            sock.SendTo(pkt, unicastTo ?? new IPEndPoint(MulticastGroup, MdnsPort));
        }
        catch { }
    }
}
