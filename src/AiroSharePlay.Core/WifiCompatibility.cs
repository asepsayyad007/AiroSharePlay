using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AiroSharePlay.Core;

public enum WifiSupportLevel
{
    Supported,
    SupportedLimited,
    Unsupported,
    NoneDetected,
}

public sealed record RawPnpDevice(
    string InstanceId,
    string FriendlyName,
    string Description = "",
    string ClassName = "Net");

public sealed record RawNicInfo(
    string PnpInstanceId,
    bool IsWireless80211,
    bool IsWwan);

public sealed record WifiDeviceReport(
    string InstanceId,
    string HardwareId,
    string ShortId,
    string Bus,
    string AdapterName,
    string Vendor,
    string ChipName,
    string Kind,
    WifiSupportLevel Level,
    string SupportedModes,
    string StatusText,
    string DetailNote)
{
    public bool IsSupported => Level is WifiSupportLevel.Supported or WifiSupportLevel.SupportedLimited;
}

public sealed record WifiCompatibilityReport(
    WifiSupportLevel OverallLevel,
    bool CanUseAirDrop,
    string Headline,
    string Detail,
    IReadOnlyList<WifiDeviceReport> Cards)
{
    public WifiDeviceReport? PrimaryCard => Cards.FirstOrDefault();
}

/// <summary>
/// Evaluates Windows Wi-Fi adapters against the built-in AWDL radio catalog
/// (ported from the upstream hardware compatibility database). Used before and
/// independently of AiroSharePlayService so incompatible cards warn cleanly
/// while AirPlay remains active.
/// </summary>
public static partial class WifiCompatibility
{
    sealed record ChipEntry(string Kind, string ChipName, WifiSupportLevel Level, string Modes, string Status, string Note);

    const string ModesConcurrentAndOnDemand = "Concurrent & On-Demand";
    const string ModesConcurrentExperimental = "Concurrent (Experimental) & On-Demand";
    const string Modes5GhzAndOnDemand = "5 GHz Concurrent & On-Demand";
    const string Modes5GhzExpAndOnDemand = "5 GHz Concurrent (Experimental) & On-Demand";
    const string ModesOnDemandOnly = "On-Demand Only";
    const string ModesUnsupported = "Not Supported";

    static readonly HashSet<string> SupportedIntelIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "43F0", "A0F0", "02F0", "06F0", "34F0", "3DF0", "4DF0",
        "2723", "2725",
        "7A70", "7AF0", "51F0", "51F1", "54F0", "7F70",
        "7740", "A840", "7E40",
    };

    static readonly Dictionary<string, ChipEntry> KnownChips = new(StringComparer.OrdinalIgnoreCase)
    {
        // Intel supported cards
        ["8086:43F0"] = IntelFull("Intel Wi-Fi 6 AX201 / 9560 (QuZ CNVi)"),
        ["8086:A0F0"] = IntelFull("Intel Wi-Fi 6 AX201 / 9560 (Qu CNVi)"),
        ["8086:02F0"] = IntelFull("Intel Wi-Fi 6 AX201 / 9560 (Qu CNVi)"),
        ["8086:06F0"] = IntelFull("Intel Wi-Fi 6 AX201 / 9560 (Qu CNVi)"),
        ["8086:34F0"] = IntelFull("Intel Wi-Fi 6 AX201 / 9560 (Qu CNVi)"),
        ["8086:3DF0"] = IntelFull("Intel Wi-Fi 6 AX201 / 9560 (Qu CNVi)"),
        ["8086:4DF0"] = IntelFull("Intel Wi-Fi 6 AX201 / 9560 (Qu CNVi)"),
        ["8086:2723"] = IntelFull("Intel Wi-Fi 6 AX200"),
        ["8086:2725"] = IntelFull("Intel Wi-Fi 6E AX210"),
        ["8086:7A70"] = IntelFull("Intel Wi-Fi 6E AX211 / Killer AX1650i (CNVi)"),
        ["8086:7AF0"] = IntelFull("Intel Wi-Fi 6E AX211 / AX201 (CNVi)"),
        ["8086:51F0"] = IntelFull("Intel Wi-Fi 6E AX211 / AX411 (CNVi)"),
        ["8086:51F1"] = IntelFull("Intel Wi-Fi 6E AX211 / AX411 (CNVi)"),
        ["8086:54F0"] = IntelFull("Intel Wi-Fi 6E AX211 (CNVi)"),
        ["8086:7F70"] = IntelFull("Intel Wi-Fi 6E AX211 / AX411 (CNVi)"),
        ["8086:7740"] = IntelFull("Intel Wi-Fi 6 AX203 / AX211 (Arrow Lake Bz CNVi)"),
        ["8086:7E40"] = new("supported-exp", "Intel Wi-Fi 6E AX211 (Meteor Lake Ma CNVi)", WifiSupportLevel.SupportedLimited,
            ModesConcurrentAndOnDemand + " (Experimental)", "Supported (Experimental)",
            "Experimental Meteor Lake Ma CNVi support; both Concurrent Wi-Fi and On-Demand work (PC-to-iPhone throughput improves when iPhone Wi-Fi is off or on channel 149)."),
        ["8086:272B"] = new("intel-be-exp", "Intel Wi-Fi 7 BE200", WifiSupportLevel.SupportedLimited,
            ModesOnDemandOnly + " (Experimental)", "Supported (On-Demand Only, Experimental)",
            "Concurrent Wi-Fi is disabled on BE200 because MLD station mode causes firmware asserts; AirDrop runs in On-Demand mode while Windows keeps Wi-Fi. Large incoming files may stall."),
        ["8086:A840"] = new("intel-be-exp", "Intel Wi-Fi 7 BE201 (CNVi)", WifiSupportLevel.SupportedLimited,
            ModesConcurrentExperimental, "Supported (Experimental)",
            "Experimental BE201 Wi-Fi 7 support. On-Demand mode is recommended for large iPhone-to-PC transfers; Concurrent Wi-Fi pauses 13-25s during reconnects."),

        // Intel unsupported cards
        ["8086:2720"] = new("intel-fw", "Intel QnJ", WifiSupportLevel.Unsupported, ModesUnsupported,
            "Not supported for AirDrop (missing firmware)", "No user-mode firmware is shipped upstream for Intel QnJ."),
        ["8086:2726"] = new("intel-fw", "Intel SnJ", WifiSupportLevel.Unsupported, ModesUnsupported,
            "Not supported for AirDrop (missing firmware)", "No user-mode firmware is shipped upstream for Intel SnJ."),
        ["8086:2729"] = new("intel-fw", "Intel Ma (Meteor Lake CNVi)", WifiSupportLevel.Unsupported, ModesUnsupported,
            "Not supported for AirDrop (missing firmware)", "No user-mode firmware is shipped upstream for this Intel Ma device ID."),
        ["8086:E440"] = IntelWifi7Unsupported("Intel Wi-Fi 7 CNVi (Panther Lake E440)"),
        ["8086:E340"] = IntelWifi7Unsupported("Intel Wi-Fi 7 CNVi (E340)"),
        ["8086:D340"] = IntelWifi7Unsupported("Intel Wi-Fi 7 CNVi (D340)"),
        ["8086:2526"] = IntelLegacyUnsupported("Intel Wireless-AC 9260"),
        ["8086:9DF0"] = IntelLegacyUnsupported("Intel Wireless-AC 9560 (8th/9th Gen CNVi)"),
        ["8086:A370"] = IntelLegacyUnsupported("Intel Wireless-AC 9560 (CNVi)"),

        // Realtek supported (On-Demand only)
        ["10EC:C852"] = new("supported-rtl", "Realtek RTL8852CE", WifiSupportLevel.SupportedLimited,
            ModesOnDemandOnly, "Supported (On-Demand AirDrop)",
            "Windows keeps Wi-Fi normally; AiroSharePlay switches the card only during AirDrop transfers."),
        ["10EC:B852"] = new("supported-rtl", "Realtek RTL8852BE", WifiSupportLevel.SupportedLimited,
            ModesOnDemandOnly + " (Experimental)", "Supported (On-Demand AirDrop, Experimental)",
            "Windows keeps Wi-Fi normally and switches during AirDrop transfers. Note: Bluetooth on this combo card pauses while an AirDrop transfer runs."),
        ["10EC:B85B"] = new("supported-rtl", "Realtek RTL8852BE", WifiSupportLevel.SupportedLimited,
            ModesOnDemandOnly + " (Experimental)", "Supported (On-Demand AirDrop, Experimental)",
            "Windows keeps Wi-Fi normally and switches during AirDrop transfers. Note: Bluetooth on this combo card pauses while an AirDrop transfer runs."),
        ["10EC:8922"] = new("supported-rtw89", "Realtek RTL8922AE", WifiSupportLevel.SupportedLimited,
            ModesOnDemandOnly + " (Experimental)", "Supported (On-Demand AirDrop, Experimental)",
            "Windows keeps Wi-Fi normally; AiroSharePlay switches the card only during AirDrop transfers."),

        // Realtek unsupported
        ["10EC:8852"] = RealtekUnsupported("Realtek RTL8852AE"),
        ["10EC:A85A"] = RealtekUnsupported("Realtek RTL8852AE"),
        ["10EC:B851"] = RealtekUnsupported("Realtek RTL8851BE"),
        ["10EC:C822"] = RealtekUnsupported("Realtek RTL8822CE"),
        ["10EC:B822"] = RealtekUnsupported("Realtek RTL8822BE"),
        ["10EC:C821"] = RealtekUnsupported("Realtek RTL8821CE"),
        ["10EC:D723"] = RealtekUnsupported("Realtek RTL8723DE"),
        ["10EC:B723"] = RealtekUnsupported("Realtek RTL8723BE"),

        // MediaTek supported
        ["14C3:7902"] = new("supported-mtk", "MediaTek MT7902", WifiSupportLevel.SupportedLimited,
            Modes5GhzAndOnDemand, "Supported (5 GHz Concurrent or On-Demand)",
            "Concurrent mode joins 5 GHz Wi-Fi beside AirDrop; 2.4 GHz networks require On-Demand mode."),
        ["14C3:7922"] = new("supported-mtk", "MediaTek MT7922", WifiSupportLevel.SupportedLimited,
            Modes5GhzExpAndOnDemand, "Supported (5 GHz Concurrent Exp. or On-Demand)",
            "On-Demand works; Concurrent mode is experimental and requires 5 GHz Wi-Fi."),
        ["14C3:0616"] = new("supported-mtk", "MediaTek MT7922 (AMD RZ616)", WifiSupportLevel.SupportedLimited,
            Modes5GhzExpAndOnDemand, "Supported (5 GHz Concurrent Exp. or On-Demand)",
            "On-Demand works; Concurrent mode is experimental and requires 5 GHz Wi-Fi."),
        ["14C3:7925"] = new("supported-mt7925", "MediaTek MT7925", WifiSupportLevel.SupportedLimited,
            Modes5GhzAndOnDemand, "Supported (5 GHz Concurrent or On-Demand)",
            "Concurrent mode joins 5 GHz Wi-Fi beside AirDrop; 2.4 GHz networks require On-Demand mode."),
        ["14C3:0717"] = new("supported-mt7925", "MediaTek MT7925 (AMD RZ717)", WifiSupportLevel.SupportedLimited,
            Modes5GhzAndOnDemand, "Supported (5 GHz Concurrent or On-Demand)",
            "Concurrent mode joins 5 GHz Wi-Fi beside AirDrop; 2.4 GHz networks require On-Demand mode."),
        ["14C3:7961"] = new("supported-mtk", "MediaTek MT7921", WifiSupportLevel.SupportedLimited,
            ModesOnDemandOnly + " (Experimental)", "Supported (On-Demand Only, Experimental)",
            "Concurrent mode is disabled on MT7921; Windows keeps Wi-Fi and switches only during AirDrop transfers."),
        ["14C3:0608"] = new("supported-mtk", "MediaTek MT7921 (AMD RZ608)", WifiSupportLevel.SupportedLimited,
            ModesOnDemandOnly + " (Experimental)", "Supported (On-Demand Only, Experimental)",
            "Concurrent mode is disabled on MT7921/RZ608; Windows keeps Wi-Fi and switches only during AirDrop transfers."),
        ["14C3:7927"] = new("supported-mt7927", "MediaTek MT7927 (Wi-Fi 7)", WifiSupportLevel.SupportedLimited,
            ModesOnDemandOnly + " (Experimental)", "Supported (On-Demand Only, Experimental)",
            "Experimental Wi-Fi 7 support in On-Demand mode; Concurrent Wi-Fi is not yet enabled."),
        ["14C3:6639"] = new("supported-mt7927", "MediaTek MT7927 (Wi-Fi 7)", WifiSupportLevel.SupportedLimited,
            ModesOnDemandOnly + " (Experimental)", "Supported (On-Demand Only, Experimental)",
            "Experimental Wi-Fi 7 support in On-Demand mode; Concurrent Wi-Fi is not yet enabled."),
        ["14C3:0738"] = new("supported-mt7927", "MediaTek MT7927 (AMD RZ738)", WifiSupportLevel.SupportedLimited,
            ModesOnDemandOnly + " (Experimental)", "Supported (On-Demand Only, Experimental)",
            "Experimental Wi-Fi 7 support in On-Demand mode; Concurrent Wi-Fi is not yet enabled."),

        // MediaTek unsupported
        ["14C3:7663"] = MediaTekUnsupported("MediaTek MT7663"),
        ["14C3:7615"] = MediaTekUnsupported("MediaTek MT7615"),

        // Qualcomm & Qualcomm Atheros unsupported
        ["17CB:1101"] = QualcommUnsupported("Qualcomm QCA6390"),
        ["17CB:1103"] = QualcommUnsupported("Qualcomm WCN6855 (FastConnect 6800/6900)"),
        ["17CB:1107"] = QualcommUnsupported("Qualcomm WCN7850 (FastConnect 7800)"),
        ["168C:003E"] = QualcommUnsupported("Qualcomm Atheros QCA6174"),
        ["168C:0042"] = QualcommUnsupported("Qualcomm Atheros QCA9377"),
        ["168C:0036"] = QualcommUnsupported("Qualcomm Atheros QCA9565"),
        ["168C:0034"] = QualcommUnsupported("Qualcomm Atheros AR9462"),
        ["168C:0032"] = QualcommUnsupported("Qualcomm Atheros AR9485"),

        // Broadcom unsupported
        ["14E4:43A0"] = BroadcomUnsupported("Broadcom BCM4360"),
        ["14E4:43B1"] = BroadcomUnsupported("Broadcom BCM4352"),
        ["14E4:43A3"] = BroadcomUnsupported("Broadcom BCM4350"),
        ["14E4:43BA"] = BroadcomUnsupported("Broadcom BCM43602"),
        ["14E4:4464"] = BroadcomUnsupported("Broadcom BCM4364"),
        ["14E4:4331"] = BroadcomUnsupported("Broadcom BCM4331"),
        ["14E4:4353"] = BroadcomUnsupported("Broadcom BCM43224"),
        ["14E4:4357"] = BroadcomUnsupported("Broadcom BCM43225"),
    };

    static readonly Dictionary<string, string> VendorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["8086"] = "Intel",
        ["8087"] = "Intel",
        ["10EC"] = "Realtek",
        ["0BDA"] = "Realtek",
        ["14C3"] = "MediaTek",
        ["0E8D"] = "MediaTek",
        ["148F"] = "MediaTek (Ralink)",
        ["17CB"] = "Qualcomm",
        ["168C"] = "Qualcomm Atheros",
        ["0CF3"] = "Qualcomm Atheros",
        ["14E4"] = "Broadcom",
    };

    static ChipEntry IntelFull(string chip) => new("supported", chip, WifiSupportLevel.Supported,
        ModesConcurrentAndOnDemand, "Supported (Concurrent & On-Demand)",
        "Native Concurrent Wi-Fi and On-Demand AirDrop are supported on this Intel Wi-Fi card.");

    static ChipEntry IntelWifi7Unsupported(string chip) => new("intel-be", chip, WifiSupportLevel.Unsupported,
        ModesUnsupported, "Not supported for AirDrop (unported Intel Wi-Fi 7 CNVi)",
        "Only Intel BE200 and BE201 are supported among Intel Wi-Fi 7 chips; other Wi-Fi 7 CNVi radios (even if labeled AX211 in Windows) lack a ported user-mode driver.");

    static ChipEntry IntelLegacyUnsupported(string chip) => new("intel-other", chip, WifiSupportLevel.Unsupported,
        ModesUnsupported, "Not supported for AirDrop (legacy Intel iwm radio)",
        "Older Intel Wireless-AC 9260 / 8th-9th Gen 9560 cards use legacy iwm DMA and have no user-mode AWDL support.");

    static ChipEntry RealtekUnsupported(string chip) => new("rtl", chip, WifiSupportLevel.Unsupported,
        ModesUnsupported, "Not supported for AirDrop (Realtek)",
        "Among Realtek chips, only RTL8852BE (10EC:B852/B85B), RTL8852CE (10EC:C852), and RTL8922AE (10EC:8922) have an AWDL backend.");

    static ChipEntry MediaTekUnsupported(string chip) => new("mtk", chip, WifiSupportLevel.Unsupported,
        ModesUnsupported, "Not supported for AirDrop (MediaTek)",
        "Among MediaTek chips, only MT7902, MT7921 (RZ608), MT7922 (RZ616), MT7925 (RZ717), and MT7927 (RZ738) are supported.");

    static ChipEntry QualcommUnsupported(string chip) => new("qcom", chip, WifiSupportLevel.Unsupported,
        ModesUnsupported, "Not supported for AirDrop (Qualcomm)",
        "No user-mode Windows driver exists for Qualcomm Wi-Fi yet (requires MHI/QMI firmware stack and large contiguous DMA memory).");

    static ChipEntry BroadcomUnsupported(string chip) => new("bcm", chip, WifiSupportLevel.Unsupported,
        ModesUnsupported, "Not supported for AirDrop (Broadcom)",
        "No open Windows driver path exists for Broadcom Wi-Fi (Apple AWDL runs inside proprietary closed-source firmware).");

    [GeneratedRegex(@"^PCI\\VEN_([0-9A-F]{4})&DEV_([0-9A-F]{4})(?:&|\\|$)", RegexOptions.IgnoreCase)]
    private static partial Regex PciVenDevRegex();

    [GeneratedRegex(@"^USB\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})(?:&|\\|$)", RegexOptions.IgnoreCase)]
    private static partial Regex UsbVidPidRegex();

    [GeneratedRegex(@"^PCI\\VEN_8086&DEV_A840&SUBSYS_009[048C]8086(?=&|\\|$)", RegexOptions.IgnoreCase)]
    private static partial Regex LunarLakeAx211Regex();

    [GeneratedRegex(@"Wi-?Fi 7|\bBE2\d\d\b", RegexOptions.IgnoreCase)]
    private static partial Regex Wifi7NameRegex();

    [GeneratedRegex(@"\bBE211\b", RegexOptions.IgnoreCase)]
    private static partial Regex Be211NameRegex();

    // Exclude bare "Killer" so Killer E2600/E3100 Gigabit Ethernet adapters are never matched.
    [GeneratedRegex(@"Wi-?Fi|Wireless|802\.11|WLAN|RZ[67]\d\d|FastConnect|Killer.*(?:AX|BE|1[4567]\d\d)", RegexOptions.IgnoreCase)]
    private static partial Regex WifiNameRegex();

    [GeneratedRegex(@"Wireless\s*WAN|Cellular|WWAN|Mobile Broadband|5G Solution|Broadband Modem", RegexOptions.IgnoreCase)]
    private static partial Regex WwanNameRegex();

    public static WifiCompatibilityReport ScanSystem()
    {
        try
        {
            var pnp = ReadLivePnpDevices();
            var nics = ReadLiveNicInfo();
            var selected = SelectWirelessDevices(pnp, nics);
            return Evaluate(selected);
        }
        catch (Exception ex)
        {
            AppLogger.Write("compat", $"Wi-Fi compatibility scan failed: {ex.Message}");
            return Evaluate([]);
        }
    }

    public static WifiCompatibilityReport Evaluate(IEnumerable<RawPnpDevice> wirelessDevices)
    {
        var reports = wirelessDevices
            .Where(d => d is not null && !string.IsNullOrWhiteSpace(d.InstanceId))
            .Select(ClassifyCard)
            .OrderBy(c => c.Level switch
            {
                WifiSupportLevel.Supported => 0,
                WifiSupportLevel.SupportedLimited => 1,
                WifiSupportLevel.Unsupported => 2,
                _ => 3,
            })
            .ThenBy(c => c.Bus.Equals("PCI", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToArray();

        if (reports.Length == 0)
        {
            return new WifiCompatibilityReport(
                WifiSupportLevel.NoneDetected,
                CanUseAirDrop: false,
                Headline: "No compatible Wi-Fi card detected — AirDrop won't work",
                Detail: "No wireless LAN card was found on this PC (Ethernet-only desktop, or Wi-Fi disabled in BIOS / hardware switch). AirDrop requires a supported internal PCIe/CNVi Wi-Fi card; AirPlay Screen Mirroring & Audio over Wi-Fi or Ethernet will still work normally.",
                Cards: reports);
        }

        var supported = reports.FirstOrDefault(r => r.IsSupported);
        if (supported is not null)
        {
            bool limited = supported.Level == WifiSupportLevel.SupportedLimited;
            return new WifiCompatibilityReport(
                supported.Level,
                CanUseAirDrop: true,
                Headline: limited
                    ? $"{supported.ChipName} — {supported.SupportedModes}"
                    : $"{supported.ChipName} — AirDrop & AirPlay Supported",
                Detail: supported.DetailNote,
                Cards: reports);
        }

        var first = reports[0];
        var cardSummary = string.Join("; ", reports.Select(r =>
            string.IsNullOrWhiteSpace(r.AdapterName) || r.AdapterName.Equals(r.ChipName, StringComparison.OrdinalIgnoreCase)
                ? $"{r.ChipName} ({r.ShortId})"
                : $"{r.AdapterName} ({r.ShortId}, {r.ChipName})"));

        return new WifiCompatibilityReport(
            WifiSupportLevel.Unsupported,
            CanUseAirDrop: false,
            Headline: $"Incompatible Wi-Fi card ({first.ShortId}) — AirDrop won't work, AirPlay still works",
            Detail: $"Detected: {cardSummary}. {first.DetailNote} AirDrop will not work on this PC; AirPlay Screen Mirroring and Audio remain ready over Wi-Fi or Ethernet.",
            Cards: reports);
    }

    public static bool IsKnownWifiId(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return false;
        var m = PciVenDevRegex().Match(instanceId);
        if (!m.Success) return false;
        var key = $"{m.Groups[1].Value.ToUpperInvariant()}:{m.Groups[2].Value.ToUpperInvariant()}";
        return KnownChips.ContainsKey(key);
    }

    public static WifiDeviceReport ClassifyCard(RawPnpDevice device)
    {
        var id = (device.InstanceId ?? "").Trim();
        var friendly = !string.IsNullOrWhiteSpace(device.FriendlyName) ? device.FriendlyName.Trim() : (device.Description ?? "").Trim();
        var slash = id.IndexOf('\\');
        var bus = slash > 0 ? id[..slash].ToUpperInvariant() : "UNKNOWN";
        var secondSlash = slash > 0 ? id.IndexOf('\\', slash + 1) : -1;
        var hardwareId = secondSlash > 0 ? id[..secondSlash] : id;

        string vendorId = "", deviceId = "";
        if (PciVenDevRegex().Match(id) is { Success: true } pci)
        {
            vendorId = pci.Groups[1].Value.ToUpperInvariant();
            deviceId = pci.Groups[2].Value.ToUpperInvariant();
        }
        else if (UsbVidPidRegex().Match(id) is { Success: true } usb)
        {
            vendorId = usb.Groups[1].Value.ToUpperInvariant();
            deviceId = usb.Groups[2].Value.ToUpperInvariant();
        }

        var vendorName = VendorNames.TryGetValue(vendorId, out var vn) ? vn : (string.IsNullOrEmpty(vendorId) ? "Unknown Vendor" : $"Vendor {vendorId}");
        var shortId = string.IsNullOrEmpty(vendorId) ? bus : $"{vendorId}:{deviceId}";

        ChipEntry entry;
        if (bus == "USB")
        {
            var label = string.IsNullOrWhiteSpace(friendly) ? $"USB Wi-Fi Adapter ({shortId})" : friendly;
            entry = new("usb", label, WifiSupportLevel.Unsupported, ModesUnsupported,
                "Not supported for AirDrop (USB Wi-Fi adapter)",
                "USB wireless adapters are not supported for AirDrop; only supported internal PCIe/CNVi cards can run the user-mode AWDL radio.");
        }
        else if (bus == "PCI" && !string.IsNullOrEmpty(vendorId))
        {
            var key = $"{vendorId}:{deviceId}";
            if (vendorId == "8086" && deviceId == "7740" && Wifi7NameRegex().IsMatch(friendly))
            {
                entry = new("intel-be", "Intel Wi-Fi 7 (CNVi, 8086:7740)", WifiSupportLevel.Unsupported, ModesUnsupported,
                    "Not supported for AirDrop (Wi-Fi 7 radio on 8086:7740)",
                    "On PCI\\VEN_8086&DEV_7740 only AX203/AX211 radios are supported; this card carries an unported Wi-Fi 7 radio.");
            }
            else if (LunarLakeAx211Regex().IsMatch(id))
            {
                entry = new("supported-exp", "Intel Wi-Fi 6E AX211 (Lunar Lake CNVi)", WifiSupportLevel.SupportedLimited,
                    ModesConcurrentAndOnDemand + " (Experimental)", "Supported (Experimental)",
                    "Experimental Lunar Lake CNVi support (sharing PCI ID 8086:A840 on subsystem 009x). Concurrent Wi-Fi and On-Demand work.");
            }
            else if (vendorId == "8086" && deviceId == "A840" && Be211NameRegex().IsMatch(friendly))
            {
                entry = new("intel-be211", "Intel Wi-Fi 7 BE211 (CNVi)", WifiSupportLevel.Unsupported, ModesUnsupported,
                    "Not supported for AirDrop (Intel BE211 WH radio)",
                    "Intel BE211 uses a WH radio and different firmware from BE201 despite sharing PCI ID 8086:A840.");
            }
            else if (KnownChips.TryGetValue(key, out var known))
            {
                entry = known;
            }
            else if (vendorId == "8086" && SupportedIntelIds.Contains(deviceId))
            {
                entry = IntelFull("Intel Wi-Fi 6/6E");
            }
            else
            {
                entry = vendorId switch
                {
                    "8086" => new("intel-other", $"Intel Wi-Fi ({key})", WifiSupportLevel.Unsupported, ModesUnsupported,
                        "Not supported for AirDrop (unported Intel Wi-Fi ID)",
                        "This Intel Wi-Fi device ID has no user-mode firmware or AWDL backend (e.g. legacy 8086:2526/9DF0 or newer unported Intel Wi-Fi)."),
                    "10EC" or "0BDA" => RealtekUnsupported($"Realtek Wi-Fi ({key})"),
                    "14C3" or "0E8D" or "148F" => MediaTekUnsupported($"MediaTek Wi-Fi ({key})"),
                    "17CB" or "168C" or "0CF3" => QualcommUnsupported($"Qualcomm Wi-Fi ({key})"),
                    "14E4" => BroadcomUnsupported($"Broadcom Wi-Fi ({key})"),
                    _ => new("other", string.IsNullOrWhiteSpace(friendly) ? $"{vendorName} {deviceId}" : friendly,
                        WifiSupportLevel.Unsupported, ModesUnsupported,
                        "Not supported for AirDrop (unrecognized wireless adapter)",
                        "Only specific Intel, Realtek RTL8852BE/CE/RTL8922AE, and MediaTek MT79xx PCIe Wi-Fi chips have a user-mode AWDL backend."),
                };
            }
        }
        else
        {
            entry = new("other", string.IsNullOrWhiteSpace(friendly) ? shortId : friendly,
                WifiSupportLevel.Unsupported, ModesUnsupported,
                "Not supported for AirDrop (unrecognized wireless adapter)",
                "AirDrop requires a supported internal PCIe/CNVi Wi-Fi adapter.");
        }

        var displayName = friendly;
        if (device.ClassName.Equals("WinAwdlRadio", StringComparison.OrdinalIgnoreCase) ||
            displayName.Contains("register proxy", StringComparison.OrdinalIgnoreCase) ||
            displayName.Contains("nekodrop", StringComparison.OrdinalIgnoreCase))
        {
            displayName = $"{entry.ChipName} (Active AWDL Radio)";
        }

        return new WifiDeviceReport(
            InstanceId: id,
            HardwareId: hardwareId,
            ShortId: shortId,
            Bus: bus,
            AdapterName: displayName,
            Vendor: vendorName,
            ChipName: entry.ChipName,
            Kind: entry.Kind,
            Level: entry.Level,
            SupportedModes: entry.Modes,
            StatusText: entry.Status,
            DetailNote: entry.Note);
    }

    public static IReadOnlyList<RawPnpDevice> SelectWirelessDevices(IEnumerable<RawPnpDevice> pnpDevices, IEnumerable<RawNicInfo> nics)
    {
        var pnpList = pnpDevices.Where(d => d is not null && !string.IsNullOrWhiteSpace(d.InstanceId)).ToList();
        var nicList = nics.Where(n => n is not null && !string.IsNullOrWhiteSpace(n.PnpInstanceId)).ToList();

        var skipIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wwanIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wifiNicIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var nic in nicList)
        {
            if (nic.IsWwan) wwanIds.Add(nic.PnpInstanceId);
            else if (nic.IsWireless80211) wifiNicIds.Add(nic.PnpInstanceId);
        }

        var selected = new List<RawPnpDevice>();
        void TryAdd(RawPnpDevice d)
        {
            var id = d.InstanceId;
            if (!id.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase) &&
                !id.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase))
                return;
            if (wwanIds.Contains(id) || WwanNameRegex().IsMatch(d.FriendlyName) || WwanNameRegex().IsMatch(d.Description))
                return;
            if (skipIds.Add(id))
                selected.Add(d);
        }

        foreach (var d in pnpList)
        {
            if (wifiNicIds.Contains(d.InstanceId))
                TryAdd(d);
        }
        foreach (var d in pnpList)
        {
            if (IsKnownWifiId(d.InstanceId))
                TryAdd(d);
        }
        foreach (var d in pnpList)
        {
            bool isNetLike = d.ClassName.Equals("Net", StringComparison.OrdinalIgnoreCase) ||
                             d.ClassName.Equals("WinAwdlRadio", StringComparison.OrdinalIgnoreCase);
            if (isNetLike && (WifiNameRegex().IsMatch(d.FriendlyName) || WifiNameRegex().IsMatch(d.Description)))
                TryAdd(d);
        }

        return selected
            .OrderBy(d => d.InstanceId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .Take(5)
            .ToArray();
    }

    static List<RawPnpDevice> ReadLivePnpDevices()
    {
        var devices = new List<RawPnpDevice>();
        foreach (var enumerator in new[] { "PCI", "USB" })
        {
            var set = SetupDiGetClassDevsW(IntPtr.Zero, enumerator, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (set == new IntPtr(-1)) continue;
            try
            {
                var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
                {
                    var id = GetInstanceId(set, ref data);
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    var friendly = GetDeviceProperty(set, ref data, SPDRP_FRIENDLYNAME);
                    var desc = GetDeviceProperty(set, ref data, SPDRP_DEVICEDESC);
                    var cls = GetDeviceProperty(set, ref data, SPDRP_CLASS);
                    devices.Add(new RawPnpDevice(id, string.IsNullOrWhiteSpace(friendly) ? desc : friendly, desc, cls));
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
        }
        return devices;
    }

    static List<RawNicInfo> ReadLiveNicInfo()
    {
        var list = new List<RawNicInfo>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!Guid.TryParse(nic.Id, out var guid)) continue;
                using var conn = Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Control\Network\{{4D36E972-E325-11CE-BFC1-08002BE10318}}\{guid:B}\Connection");
                if (conn?.GetValue("PnpInstanceID") is not string pnpId || string.IsNullOrWhiteSpace(pnpId)) continue;
                bool isWwan = nic.NetworkInterfaceType is NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2
                    || WwanNameRegex().IsMatch(nic.Description);
                bool isWifi = !isWwan && nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                list.Add(new RawNicInfo(pnpId, isWifi, isWwan));
            }
        }
        catch { }
        return list;
    }

    static string GetInstanceId(IntPtr set, ref SP_DEVINFO_DATA data)
    {
        var sb = new StringBuilder(512);
        return SetupDiGetDeviceInstanceIdW(set, ref data, sb, sb.Capacity, out _) ? sb.ToString() : "";
    }

    static string GetDeviceProperty(IntPtr set, ref SP_DEVINFO_DATA data, uint property)
    {
        var buf = new byte[1024];
        return SetupDiGetDeviceRegistryPropertyW(set, ref data, property, out _, buf, (uint)buf.Length, out var size) && size >= 2
            ? Encoding.Unicode.GetString(buf, 0, (int)size - 2).TrimEnd('\0')
            : "";
    }

    const uint DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4, SPDRP_DEVICEDESC = 0x0, SPDRP_CLASS = 0x7, SPDRP_FRIENDLYNAME = 0xC;

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string enumerator, IntPtr parent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SP_DEVINFO_DATA data, StringBuilder id, int size, out int required);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA data, uint property,
        out uint type, byte[] buffer, uint size, out uint required);

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
}
