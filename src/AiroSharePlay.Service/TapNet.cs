// SPDX-License-Identifier: GPL-2.0-only
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace NekoDrop.Service;

/// <summary>
/// When the card goes back to Windows, the TAP adapter is disconnected but
/// kept its IPv4/IPv6 addresses and default routes. Windows then joins Wi-Fi with
/// APIPA only, because the old TAP lease still owns the router-assigned
/// address and default routes point at the disconnected TAP. Release those directly
/// through iphlpapi.dll (<1 ms, zero subprocesses) before Windows reconnects.
/// </summary>
static class TapNet
{
    const ushort AfUnspec = 0, AfInet = 2, AfInet6 = 23;

    [StructLayout(LayoutKind.Sequential)]
    internal struct SockaddrInet
    {
        public ushort Family;
        public ushort Port;
        public uint Addr0; // IPv4 sin_addr, or IPv6 sin6_flowinfo
        public uint Addr1; // IPv6 bytes 0..3
        public uint Addr2; // IPv6 bytes 4..7
        public uint Addr3; // IPv6 bytes 8..11
        public uint Addr4; // IPv6 bytes 12..15
        public uint ScopeId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IpAddressPrefix
    {
        public SockaddrInet Prefix;
        public byte PrefixLength;
        byte _pad0, _pad1, _pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MibUnicastIpAddressRow
    {
        public SockaddrInet Address;
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public int PrefixOrigin;
        public int SuffixOrigin;
        public uint ValidLifetime;
        public uint PreferredLifetime;
        public byte OnLinkPrefixLength;
        public byte SkipAsSource;
        ushort _pad0;
        public int DadState;
        public uint ScopeId;
        public long CreationTimeStamp;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MibIpForwardRow2
    {
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public IpAddressPrefix DestinationPrefix;
        public SockaddrInet NextHop;
        public byte SitePrefixLength;
        byte _pad0, _pad1, _pad2;
        public uint ValidLifetime;
        public uint PreferredLifetime;
        public uint Metric;
        public int Protocol;
        public byte Loopback;
        public byte AutoconfigureAddress;
        public byte Publish;
        public byte Immortal;
        public uint Age;
        public int Origin;
    }

    [DllImport("iphlpapi.dll")] static extern uint GetUnicastIpAddressTable(ushort family, out IntPtr table);
    [DllImport("iphlpapi.dll")] static extern uint DeleteUnicastIpAddressEntry(IntPtr row);
    [DllImport("iphlpapi.dll")] static extern uint GetIpForwardTable2(ushort family, out IntPtr table);
    [DllImport("iphlpapi.dll")] static extern uint DeleteIpForwardEntry2(IntPtr row);
    [DllImport("iphlpapi.dll")] static extern void FreeMibTable(IntPtr memory);

    internal static bool AbiValid() =>
        Marshal.SizeOf<SockaddrInet>() == 28 &&
        Marshal.SizeOf<MibUnicastIpAddressRow>() == 80 &&
        Marshal.SizeOf<MibIpForwardRow2>() == 104;

    static bool IsIpv6LinkLocal(in SockaddrInet a) =>
        a.Family == AfInet6 && (a.Addr1 & 0xC0FFu) == 0x80FEu; // fe80::/10 in network byte order on little-endian

    static bool IsIpv4Apipa(in SockaddrInet a) =>
        a.Family == AfInet && (a.Addr0 & 0x0000FFFFu) == 0x0000FEA9u; // 169.254.0.0/16

    /// <summary>Removes the TAP adapter's active IPv4/global-IPv6 addresses and default routes.
    /// Returns "" or what went wrong.</summary>
    public static string Release(Guid tapId)
    {
        var adapter = StationTap.Find(tapId);
        if (adapter is null) return "";
        uint ifIndex;
        try
        {
            var ipProps = adapter.GetIPProperties();
            ifIndex = (uint)(ipProps.GetIPv4Properties()?.Index ?? ipProps.GetIPv6Properties()?.Index ?? 0);
        }
        catch (NetworkInformationException e) { return e.Message; }
        if (ifIndex == 0) return "";

        try
        {
            if (GetIpForwardTable2(AfUnspec, out var routeTable) == 0 && routeTable != IntPtr.Zero)
            {
                try
                {
                    uint count = (uint)Marshal.ReadInt32(routeTable);
                    int stride = Marshal.SizeOf<MibIpForwardRow2>();
                    IntPtr rowPtr = routeTable + 8; // 4-byte count + 4-byte alignment padding for 8-byte NET_LUID
                    for (uint i = 0; i < count; i++, rowPtr += stride)
                    {
                        var row = Marshal.PtrToStructure<MibIpForwardRow2>(rowPtr);
                        if (row.InterfaceIndex == ifIndex && row.DestinationPrefix.PrefixLength == 0 &&
                            row.DestinationPrefix.Prefix.Family is AfInet or AfInet6)
                            _ = DeleteIpForwardEntry2(rowPtr);
                    }
                }
                finally { FreeMibTable(routeTable); }
            }

            if (GetUnicastIpAddressTable(AfUnspec, out var addrTable) == 0 && addrTable != IntPtr.Zero)
            {
                try
                {
                    uint count = (uint)Marshal.ReadInt32(addrTable);
                    int stride = Marshal.SizeOf<MibUnicastIpAddressRow>();
                    IntPtr rowPtr = addrTable + 8;
                    for (uint i = 0; i < count; i++, rowPtr += stride)
                    {
                        var row = Marshal.PtrToStructure<MibUnicastIpAddressRow>(rowPtr);
                        if (row.InterfaceIndex != ifIndex) continue;
                        if (row.Address.Family == AfInet || (row.Address.Family == AfInet6 && !IsIpv6LinkLocal(in row.Address)))
                            _ = DeleteUnicastIpAddressEntry(rowPtr);
                    }
                }
                finally { FreeMibTable(addrTable); }
            }

            if (GetUnicastIpAddressTable(AfInet, out var checkTable) == 0 && checkTable != IntPtr.Zero)
            {
                try
                {
                    uint count = (uint)Marshal.ReadInt32(checkTable);
                    int stride = Marshal.SizeOf<MibUnicastIpAddressRow>();
                    IntPtr rowPtr = checkTable + 8;
                    var left = new List<string>();
                    for (uint i = 0; i < count; i++, rowPtr += stride)
                    {
                        var row = Marshal.PtrToStructure<MibUnicastIpAddressRow>(rowPtr);
                        if (row.InterfaceIndex == ifIndex && row.Address.Family == AfInet && !IsIpv4Apipa(in row.Address))
                            left.Add(new System.Net.IPAddress(row.Address.Addr0).ToString());
                    }
                    if (left.Count > 0) return "TAP still has IPv4: " + string.Join(", ", left);
                }
                finally { FreeMibTable(checkTable); }
            }
            return "";
        }
        catch (Exception e) { return e.Message; }
    }
}
