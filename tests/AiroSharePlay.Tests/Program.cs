using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AiroSharePlay.Core;
using NekoDrop.Service;

int failures = 0;
void Check(bool ok, string name)
{
    if (!ok) { Console.Error.WriteLine($"FAIL: {name}"); failures++; }
    else Console.WriteLine($"PASS: {name}");
}

// 1. Settings roundtrip & normalization
var tmpDir = Path.Combine(Path.GetTempPath(), "airoshareplay-tests-" + Environment.ProcessId);
Directory.CreateDirectory(tmpDir);
try
{
    var sPath = Path.Combine(tmpDir, "settings.json");
    var s1 = SettingsStore.Load(sPath);
    Check(s1.ServiceId.Length == 12 && s1.AirPlayPort == 7000 && s1.AirDropMode == "concurrent", "SettingsStore defaults");
    s1.DeviceName = "Desk-PC";
    s1.AirPlayPort = 99999; // out of range -> clamped on normalize
    s1.AirDropMode = "bad";
    SettingsStore.Save(s1, sPath);
    var s2 = SettingsStore.Load(sPath);
    Check(s2.DeviceName == "Desk-PC" && s2.AirPlayPort == 7000 && s2.AirDropMode == "concurrent" && s2.ServiceId == s1.ServiceId,
        "SettingsStore roundtrip & bounds normalization");
}
finally
{
    try { Directory.Delete(tmpDir, true); } catch (Exception) { }
}

// 2. PeerRosterLogic upsert & stale sweep
var peers = new List<PeerDevice>();
var p1 = PeerRosterLogic.Upsert(peers, "p1", "Asep iPhone", "iPhone15,4");
PeerRosterLogic.Upsert(peers, "p1", "Asep iPhone", "iPhone15,4");
Check(peers.Count == 1 && p1.Subtitle == "iPhone15,4", "PeerRosterLogic deduplication");
p1.SetStickyStatus("Sent 2 files!", TimeSpan.FromSeconds(5));
PeerRosterLogic.Upsert(peers, "p1", "Asep iPhone", "iPhone15,4");
Check(p1.Status == "Sent 2 files!", "PeerRosterLogic preserves sticky Sent status across mDNS heartbeats");
p1.SetStickyStatus("Sent!", TimeSpan.FromMilliseconds(-1));
PeerRosterLogic.SweepStale(peers, TimeSpan.FromMinutes(1));
Check(p1.Status == "Click or drop files to send", "PeerRosterLogic SweepStale restores idle status after sticky hold expires");
p1.MarkStale();
PeerRosterLogic.SweepStale(peers, TimeSpan.FromMinutes(1));
Check(peers.Count == 1, "PeerRosterLogic keeps fresh stale peer inside grace window");
PeerRosterLogic.SweepStale(peers, TimeSpan.Zero);
Check(peers.Count == 0, "PeerRosterLogic sweeps expired stale peer");

// 3. Runtime discovery & AirPlayEngine RTSP lifecycle
Check(RuntimeLocator.FindPython() is not null, "RuntimeLocator finds Python");
Check(RuntimeLocator.FindAirPlayBridge() is not null, "RuntimeLocator finds airplay-bridge.py");

using (var ap = new AirPlayEngine())
{
    var logs = new List<string>();
    var readyTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var openTcs = new TaskCompletionSource<(string url, string name, bool mirroring)>(TaskCreationOptions.RunContinuationsAsynchronously);
    var endTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    ap.Log += msg => { lock (logs) logs.Add(msg); };
    ap.ReceiverError += msg => readyTcs.TrySetException(new InvalidOperationException($"AirPlayReceiverError: {msg}"));
    ap.Ready += u => readyTcs.TrySetResult(u);
    ap.SessionOpened += (u, n, m) => openTcs.TrySetResult((u, n, m));
    ap.SessionEnded += () => endTcs.TrySetResult(true);

    ap.Apply(new AppSettings
    {
        DeviceName = "AiroTestPC",
        SaveFolder = Path.GetTempPath(),
        AirPlayEnabled = true,
        AirPlayPort = 17500,
    });

    string readyUrl;
    try
    {
        readyUrl = await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
    catch (Exception ex)
    {
        string dump;
        lock (logs) dump = string.Join(Environment.NewLine, logs);
        Console.Error.WriteLine($"FAIL: AirPlayEngine did not become ready: {ex.Message}\nLogs:\n{dump}");
        throw;
    }
    Check(readyUrl.Contains("127.0.0.1:") && readyUrl.Contains("standalone=1"), $"AirPlayEngine Ready ({readyUrl})");

    // Drive RTSP handshake + TEARDOWN using bundled Python
    var pyExe = RuntimeLocator.FindPython()!;
    var script = """
import socket, time, plistlib
s = socket.create_connection(('127.0.0.1', 17500), timeout=5)
def req(method, path, body=b'', cseq=1, ct='application/octet-stream'):
    hdr = f'{method} {path} RTSP/1.0\r\nCSeq: {cseq}\r\nUser-Agent: AirPlay/745.84\r\n'
    if body:
        hdr += f'Content-Type: {ct}\r\nContent-Length: {len(body)}\r\n'
    hdr += '\r\n'
    s.sendall(hdr.encode() + body)
    buf = b''
    while b'\r\n\r\n' not in buf:
        buf += s.recv(4096)
    head, rest = buf.split(b'\r\n\r\n', 1)
    cl = 0
    for line in head.decode(errors='ignore').split('\r\n'):
        if line.lower().startswith('content-length:'):
            cl = int(line.split(':', 1)[1].strip())
    while len(rest) < cl:
        rest += s.recv(4096)
    return head.decode(errors='ignore'), rest[:cl]

h1, _ = req('POST', '/fp-setup', b'FPLY\x03\x01\x00\x00\x00\x00\x00\x04\x02\x00\x00\xbb', 1)
assert '200 OK' in h1
h2, _ = req('POST', '/fp-setup', b'FPLY\x03\x01\x00\x00\x00\x00\x00\x98' + b'\x00'*152, 2)
assert '200 OK' in h2
setup = plistlib.dumps({'deviceID': '11:22:33:44:55:66', 'name': 'UnitTest iPhone', 'model': 'iPhone15,4', 'isScreenMirroringSession': True, 'eiv': b'\x00'*16, 'ekey': b'\x00'*72}, fmt=plistlib.FMT_BINARY)
h3, _ = req('SETUP', 'rtsp://127.0.0.1/1', setup, 3, 'application/x-apple-binary-plist')
assert '200 OK' in h3
time.sleep(0.3)
h4, _ = req('TEARDOWN', 'rtsp://127.0.0.1/1', b'', 4)
assert '200 OK' in h4
s.close()
""";
    var pyFile = Path.Combine(Path.GetTempPath(), $"asp_rtsp_{Environment.ProcessId}.py");
    File.WriteAllText(pyFile, script);
    try
    {
        var psi = new ProcessStartInfo(pyExe, $"-I -X utf8 -u \"{pyFile}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var p = Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        var pOut = await outTask;
        var pErr = await errTask;
        if (p.ExitCode != 0)
            Console.Error.WriteLine($"[RTSP test exit={p.ExitCode}] stdout={pOut} stderr={pErr}");
        Check(p.ExitCode == 0, "RTSP fp-setup / SETUP / TEARDOWN protocol handshake");
    }
    finally
    {
        try { File.Delete(pyFile); } catch (Exception) { }
    }

    var opened = await openTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
    Check(opened.name == "UnitTest iPhone" && opened.mirroring, "AirPlayEngine SessionOpened");
    var ended = await endTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
    Check(ended, "AirPlayEngine SessionEnded on TEARDOWN");
}

static string? FindSiblingDir(string name)
{
    var cur = new DirectoryInfo(AppContext.BaseDirectory);
    for (int i = 0; i < 8 && cur is not null; i++, cur = cur.Parent)
    {
        var distDir = Path.Combine(cur.FullName, "dist", name);
        if (Directory.Exists(distDir)) return distDir;
        var rtDir = Path.Combine(cur.FullName, "runtime", name);
        if (Directory.Exists(rtDir)) return rtDir;
    }
    return null;
}
Check(ServiceSetup.ExtractOption(["--install-service", "--app-dir", @"C:\Program Files\AiroSharePlay\"], "--app-dir") == @"C:\Program Files\AiroSharePlay",
    "ServiceSetup.ExtractOption parses and normalizes --app-dir");
Check(!ServiceSetup.VerifySignedFileThumbprint(Path.Combine(Path.GetTempPath(), "nonexistent-file.cat"), "0000"),
    "ServiceSetup.VerifySignedFileThumbprint safely rejects missing file");

var driverDir = FindSiblingDir("driver");
if (driverDir is not null)
{
    var cerPath = Path.Combine(driverDir, "nekodrop-signing.cer");
    var catPath = Path.Combine(driverDir, "winawdl_regproxy.cat");
    var dllPath = Path.Combine(driverDir, "winawdl_regproxy.dll");
    var infPath = Path.Combine(driverDir, "winawdl_regproxy.inf");
    Check(File.Exists(cerPath) && File.Exists(catPath) && File.Exists(dllPath) && File.Exists(infPath),
        "Bundled winawdl_regproxy driver files present");
    using var cer = new X509Certificate2(cerPath);
    Check(!cer.HasPrivateKey, "Bundled nekodrop-signing.cer has public key only");
    Check(ServiceSetup.VerifySignedFileThumbprint(catPath, cer.Thumbprint) &&
          ServiceSetup.VerifySignedFileThumbprint(dllPath, cer.Thumbprint),
        "Bundled winawdl_regproxy.cat & .dll match nekodrop-signing.cer thumbprint");
}

var tapDir = FindSiblingDir("tap");
if (tapDir is not null)
{
    Check(File.Exists(Path.Combine(tapDir, "tapinstall.exe")) &&
          File.Exists(Path.Combine(tapDir, "OemVista.inf")) &&
          File.Exists(Path.Combine(tapDir, "tap0901.cat")) &&
          File.Exists(Path.Combine(tapDir, "tap0901.sys")),
        "Bundled TAP-Windows runtime files present");
}

// 5. AirDropTransferHelper progress, decline warning & incoming notification formatting
Check(Math.Abs((AirDropTransferHelper.ComputeProgressPercent(500, 1000, null) ?? 0) - 50.0) < 0.01,
    "ComputeProgressPercent computes done/total percentage");
var declined = AirDropTransferHelper.DescribeSendFailure("declined", "", "Asep's iPhone");
Check(declined.CanRetry && declined.Message.Contains("declined") && declined.Message.Contains("retry"),
    "DescribeSendFailure formats mobile decline retry prompt");
var incomingNote = AirDropTransferHelper.FormatIncomingNotification("Asep's iPhone", "IMG_1234.HEIC", 2097152, false);
Check(incomingNote.Title.Contains("Asep's iPhone") && incomingNote.Body.Contains("IMG_1234.HEIC") && incomingNote.Body.Contains("2 MB"),
    "FormatIncomingNotification formats sender, item & size");
var singleSentNote = AirDropTransferHelper.FormatSendCompletedNotification("Asep's iPhone", [@"C:\temp\photo.jpg"]);
var multiSentNote = AirDropTransferHelper.FormatSendCompletedNotification("Asep's iPhone", [@"C:\a\1.shortcut", @"C:\a\2.shortcut", @"C:\a\3.png"]);
Check(singleSentNote.Title == "Sent to Asep's iPhone" && singleSentNote.Body.Contains("photo.jpg") &&
      multiSentNote.Title == "Sent 3 files to Asep's iPhone" && multiSentNote.Body.Contains("+1 more"),
    "FormatSendCompletedNotification formats single and multi-file acknowledgments");

// 6. WifiCompatibility rules (supported, limited/on-demand, shared-ID overrides, incompatible, Ethernet/WWAN filtering)
Check(WifiCompatibility.ClassifyCard(new RawPnpDevice(@"PCI\VEN_8086&DEV_7A70\3&1", "Killer(R) Wi-Fi 6E AX1650i")).Level == WifiSupportLevel.Supported,
    "WifiCompatibility classifies Intel AX211/AX1650i as Supported");
Check(WifiCompatibility.ClassifyCard(new RawPnpDevice(@"PCI\VEN_10EC&DEV_C852\4&1", "Realtek 8852CE")).Level == WifiSupportLevel.SupportedLimited,
    "WifiCompatibility classifies RTL8852CE as SupportedLimited (On-Demand)");
Check(WifiCompatibility.ClassifyCard(new RawPnpDevice(@"PCI\VEN_14C3&DEV_7925\4&1", "MediaTek MT7925")).SupportedModes.Contains("5 GHz"),
    "WifiCompatibility notes 5 GHz Concurrent mode for MT7925");
Check(WifiCompatibility.ClassifyCard(new RawPnpDevice(@"PCI\VEN_8086&DEV_7740\3&1", "Intel(R) Wi-Fi 6 AX203")).Level == WifiSupportLevel.Supported,
    "WifiCompatibility classifies 8086:7740 AX203 as Supported");
Check(WifiCompatibility.ClassifyCard(new RawPnpDevice(@"PCI\VEN_8086&DEV_7740\3&1", "Intel(R) Wi-Fi 7 BE201")).Level == WifiSupportLevel.Unsupported,
    "WifiCompatibility rejects Wi-Fi 7 radio on shared 8086:7740 slot");
Check(WifiCompatibility.ClassifyCard(new RawPnpDevice(@"PCI\VEN_8086&DEV_A840&SUBSYS_00948086\3&1", "Intel(R) Wi-Fi 6E AX211")).IsSupported,
    "WifiCompatibility accepts Lunar Lake AX211 on 8086:A840 subsystem 0094");
Check(WifiCompatibility.ClassifyCard(new RawPnpDevice(@"PCI\VEN_8086&DEV_A840\3&1", "Intel(R) Wi-Fi 7 BE211 320MHz")).Level == WifiSupportLevel.Unsupported,
    "WifiCompatibility rejects Intel BE211 WH radio on 8086:A840");
Check(WifiCompatibility.ClassifyCard(new RawPnpDevice(@"PCI\VEN_8086&DEV_A840\3&1", "Intel(R) Wi-Fi 7 BE201")).IsSupported,
    "WifiCompatibility accepts Intel BE201 on 8086:A840");
Check(WifiCompatibility.ClassifyCard(new RawPnpDevice(@"PCI\VEN_8086&DEV_E440\3&1", "Intel(R) Wi-Fi 6E AX211")).Level == WifiSupportLevel.Unsupported,
    "WifiCompatibility rejects unported Intel 8086:E440 Wi-Fi 7 CNVi");
Check(WifiCompatibility.ClassifyCard(new RawPnpDevice(@"PCI\VEN_8086&DEV_9DF0\3&1", "Intel(R) Wireless-AC 9560")).Level == WifiSupportLevel.Unsupported,
    "WifiCompatibility rejects legacy 8th/9th Gen Intel 9560 (9DF0)");
Check(WifiCompatibility.ClassifyCard(new RawPnpDevice(@"PCI\VEN_10EC&DEV_8852\4&1", "Realtek RTL8852AE")).Level == WifiSupportLevel.Unsupported,
    "WifiCompatibility rejects Realtek RTL8852AE");
Check(WifiCompatibility.ClassifyCard(new RawPnpDevice(@"PCI\VEN_17CB&DEV_1107\4&1", "Qualcomm FastConnect 7800")).Level == WifiSupportLevel.Unsupported,
    "WifiCompatibility rejects Qualcomm WCN7850");
Check(WifiCompatibility.ClassifyCard(new RawPnpDevice(@"PCI\VEN_14E4&DEV_43BA\4&1", "Broadcom BCM43602")).Level == WifiSupportLevel.Unsupported,
    "WifiCompatibility rejects Broadcom BCM43602");
Check(WifiCompatibility.ClassifyCard(new RawPnpDevice(@"USB\VID_0BDA&PID_8812\00E04C000001", "Realtek USB 802.11ac NIC")).Level == WifiSupportLevel.Unsupported,
    "WifiCompatibility rejects USB Wi-Fi adapters");
Check(!WifiCompatibility.IsKnownWifiId(@"PCI\VEN_8086&DEV_43F01\3&1") && !WifiCompatibility.IsKnownWifiId(@"PCI\VEN_10EC&DEV_C8520\4&1"),
    "WifiCompatibility enforces 4-hex PCI device ID boundary");

var mixedLaptop = new[]
{
    new RawPnpDevice(@"PCI\VEN_10EC&DEV_8168\4&2", "Killer E2600 Gigabit Ethernet Controller", "Realtek PCIe GbE Family Controller", "Net"),
    new RawPnpDevice(@"PCI\VEN_14C3&DEV_4D75\4&1", "Intel(R) 5G Solution 5000", "Wireless broadband modem", "Net"),
    new RawPnpDevice(@"PCI\VEN_10EC&DEV_8852\4&1", "", "", ""),
    new RawPnpDevice(@"ROOT\NET\0000", "Microsoft Wi-Fi Direct Virtual Adapter", "", "Net"),
};
var filtered = WifiCompatibility.SelectWirelessDevices(mixedLaptop, [new RawNicInfo(@"PCI\VEN_14C3&DEV_4D75\4&1", false, true)]);
Check(filtered.Count == 1 && filtered[0].InstanceId.Contains("DEV_8852"),
    "WifiCompatibility SelectWirelessDevices isolates wireless PCI card from Ethernet, WWAN & virtual adapters");
var incompatReport = WifiCompatibility.Evaluate(filtered);
Check(!incompatReport.CanUseAirDrop && incompatReport.OverallLevel == WifiSupportLevel.Unsupported && incompatReport.Detail.Contains("AirPlay"),
    "WifiCompatibility incompatible report disables AirDrop and highlights AirPlay availability");
var noWifiReport = WifiCompatibility.Evaluate([]);
Check(!noWifiReport.CanUseAirDrop && noWifiReport.OverallLevel == WifiSupportLevel.NoneDetected && noWifiReport.Detail.Contains("AirPlay"),
    "WifiCompatibility empty scan reports NoneDetected with AirPlay availability");

var activeProxy = WifiCompatibility.ClassifyCard(new RawPnpDevice(@"PCI\VEN_8086&DEV_7A70\3&1", "Intel Wi-Fi user-space register proxy (nekodrop)", "", "WinAwdlRadio"));
Check(activeProxy.IsSupported && !activeProxy.AdapterName.Contains("nekodrop", StringComparison.OrdinalIgnoreCase),
    "WifiCompatibility normalizes active register-proxy adapter name without exposing legacy brand");

// 7. Wi-Fi Clipboard settings, 5-item history, QR generator, mDNS & LAN HTTP Server
var clipTmp = Path.Combine(Path.GetTempPath(), $"airoshareplay-clip-tests-{Environment.ProcessId}");
Directory.CreateDirectory(clipTmp);
try
{
    var cs = new AppSettings
    {
        DeviceName = "Asep Studio PC!",
        ClipboardPort = 70000,
        ClipboardMdnsHost = "",
        ClipboardToken = "",
        SendToPcShortcutUrl = "https://www.icloud.com/shortcuts/send123",
        CopyFromPcShortcutUrl = "javascript:alert(1)",
    };
    SettingsStore.Normalize(cs);
    Check(cs.ClipboardEnabled && cs.ClipboardAutoCopy && cs.ClipboardAutoOpenLinks && cs.ClipboardAutoCapturePc &&
          !cs.ClipboardRequireToken &&
          cs.ClipboardPort == 47890 && cs.ClipboardToken == SettingsStore.GetDefaultDeterministicToken() &&
          cs.ClipboardMdnsHost == "asep-studio-pc-airo" &&
          ClipboardServer.FormatClipUrl(cs) == "http://asep-studio-pc-airo.local:47890/clip" &&
          cs.SendToPcShortcutUrl == "https://www.icloud.com/shortcuts/send123" &&
          cs.CopyFromPcShortcutUrl == "",
        "SettingsStore deterministic token, tokenless default URL & iCloud Shortcut URL normalization");

    var hist = new ClipboardHistoryStore(Path.Combine(clipTmp, "history.json"), Path.Combine(clipTmp, "cache"));
    var fakePng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 };
    var imgItem = hist.AddBinary("iPhone", "Image", "shot.png", "image/png", fakePng);
    string evictedPath = imgItem.SavedFilePath!;
    for (int idx = 1; idx <= 5; idx++)
        hist.AddText("iPhone", idx == 5 ? "https://github.com/asepsayyad007/AiroSharePlay" : $"item-{idx}");
    var snap = hist.Snapshot();
    Check(snap.Count == 5 && snap[0].Kind == "Link" && !File.Exists(evictedPath),
        "ClipboardHistoryStore keeps last 5 items, classifies links & prunes evicted cache blobs");

    var qr = QrCodeGenerator.Encode(ClipboardServer.FormatPortalUrl(cs));
    int qn = qr.GetLength(0);
    Check(qn >= 29 && qn == qr.GetLength(1) && qr[0, 0] && !qr[1, 1] && qr[3, 3],
        "QrCodeGenerator produces square ISO QR matrix with finder patterns");

    // Minimal DNS query packet asking A record for "asep-studio-pc-airo.local"
    var dnsPkt = new List<byte> { 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
    foreach (var lbl in new[] { "asep-studio-pc-airo", "local" })
    {
        dnsPkt.Add((byte)lbl.Length);
        dnsPkt.AddRange(Encoding.ASCII.GetBytes(lbl));
    }
    dnsPkt.AddRange(new byte[] { 0x00, 0x00, 0x01, 0x00, 0x01 });
    var parsedQ = MdnsResponder.ParseQuestions(dnsPkt.ToArray());
    Check(parsedQ.Count == 1 && parsedQ[0].Name == "asep-studio-pc-airo.local" && parsedQ[0].Type == 1,
        "MdnsResponder.ParseQuestions parses .local A queries");

    using var srv = new ClipboardServer();
    ClipboardIncomingPayload? received = null;
    ClipboardOutgoingPayload? outgoing = null;
    srv.OnIncomingClipboardAsync = p => { received = p; return Task.FromResult(new ClipboardIncomingResult(true, "Copied to TestPC")); };
    srv.OnProvideOutgoingAsync = () => Task.FromResult(outgoing);
    srv.OnGetHistory = () => hist.Snapshot();
    cs.ClipboardPort = 0; // ephemeral loopback port
    bool started = srv.Start(cs);
    Check(started && srv.Port > 0, "ClipboardServer binds ephemeral TCP port cleanly");

    using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
    var baseUri = $"http://127.0.0.1:{srv.Port}";

    // Default permanent mode allows /clip without ?t=
    using (var emptyReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUri}/clip"))
    {
        var emptyRes = await http.SendAsync(emptyReq);
        Check(emptyRes.StatusCode == HttpStatusCode.NoContent, "ClipboardServer GET /clip works tokenless by default (204 when empty)");
    }

    // Form-urlencoded payload sent by iOS Shortcuts Request Body = Form
    var postForm = await http.PostAsync($"{baseUri}/clip",
        new StringContent("content=Machindra+%0D%0A%2B919325586806", Encoding.UTF8, "application/x-www-form-urlencoded"));
    Check(postForm.StatusCode == HttpStatusCode.OK && received?.Kind == "Text" &&
          received.Text.Replace("\r\n", "\n") == "Machindra \n+919325586806",
        "ClipboardServer decodes iOS Shortcuts Form URL-encoded text (content=..., +, %0D%0A, %2B) verbatim");

    var postRtf = await http.PostAsync($"{baseUri}/clip",
        new StringContent(@"{\rtf1\ansi\deff0 {\fonttbl{\f0 Arial;}}\f0\fs24 Hello\par +91 93255}", Encoding.UTF8, "text/rtf"));
    Check(postRtf.StatusCode == HttpStatusCode.OK && received?.Kind == "RichText" &&
          received.Text.Contains("Hello") && received.Text.Contains("+91 93255") && !received.Text.Contains(@"\rtf1"),
        "ClipboardServer extracts clean plain text from RTF clipboard payloads");

    // Token enforcement mode rejects missing ?t= and accepts matching token
    cs.ClipboardRequireToken = true;
    srv.UpdateMetadata(cs);
    var unauth = await http.GetAsync($"{baseUri}/clip");
    Check(unauth.StatusCode == HttpStatusCode.Unauthorized, "ClipboardServer enforces token (401) when RequireToken is enabled");

    var postText = await http.PostAsync($"{baseUri}/clip?t={cs.ClipboardToken}",
        new StringContent("https://github.com/asepsayyad007/AiroSharePlay", Encoding.UTF8, "text/plain"));
    Check(postText.StatusCode == HttpStatusCode.OK && received?.Kind == "Link" &&
          received.Text == "https://github.com/asepsayyad007/AiroSharePlay",
        "ClipboardServer POST /clip receives UTF-8 link from Send to PC");

    using (var binContent = new ByteArrayContent(fakePng))
    {
        binContent.Headers.TryAddWithoutValidation("Content-Type", "application/octet-stream");
        var postPng = await http.PostAsync($"{baseUri}/clip?t={cs.ClipboardToken}", binContent);
        Check(postPng.StatusCode == HttpStatusCode.OK && received?.Kind == "Image" && received.ContentType == "image/png",
            "ClipboardServer POST /clip sniffs binary PNG image from Send to PC");
    }

    // Raw HTTP/1.1 Transfer-Encoding: chunked upload
    using (var tcp = new TcpClient())
    {
        await tcp.ConnectAsync("127.0.0.1", srv.Port);
        await using var ns = tcp.GetStream();
        var chunkReq = $"POST /clip?t={cs.ClipboardToken} HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: text/plain\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\nC\r\nChunkedHello\r\n0\r\n\r\n";
        await ns.WriteAsync(Encoding.ASCII.GetBytes(chunkReq));
        await ns.FlushAsync();
        var respBuf = new byte[1024];
        int rn = await ns.ReadAsync(respBuf);
        var respStr = Encoding.ASCII.GetString(respBuf, 0, rn);
        Check(respStr.Contains("200 OK") && received?.Text == "ChunkedHello",
            "ClipboardServer decodes HTTP Transfer-Encoding: chunked uploads");
    }

    // URL-coerced webpage HTML with canonical link unwraps back to Link (both raw and Form-encoded)
    const string canonicalHtml = "<!doctype html><html><head><link rel=\"canonical\" href=\"https://example.com/post?a=1\"><title>Post</title></head><body><p>Hello</p></body></html>";
    var postCanonRaw = await http.PostAsync($"{baseUri}/clip?t={cs.ClipboardToken}",
        new StringContent(canonicalHtml, Encoding.UTF8, "text/html"));
    Check(postCanonRaw.StatusCode == HttpStatusCode.OK && received?.Kind == "Link" &&
          received.Text == "https://example.com/post?a=1",
        "ClipboardServer unwraps canonical URL from raw fetched webpage HTML");

    var postCanonForm = await http.PostAsync($"{baseUri}/clip?t={cs.ClipboardToken}",
        new StringContent("content=" + Uri.EscapeDataString(canonicalHtml), Encoding.UTF8, "application/x-www-form-urlencoded"));
    Check(postCanonForm.StatusCode == HttpStatusCode.OK && received?.Kind == "Link" &&
          received.Text == "https://example.com/post?a=1",
        "ClipboardServer unwraps canonical URL from form-encoded fetched webpage HTML");

    const string noCanonHtml = "<!doctype html><html xmlns=\"http://www.w3.org/1999/xhtml\"><head><title>Google</title></head><body><form action=\"/search\"></form></body></html>";
    Check(ClipboardServer.TryExtractCanonicalUrlFromHtml(noCanonHtml) is null,
        "ClipboardServer.TryExtractCanonicalUrlFromHtml returns null when HTML has no canonical or og:url tag");

    // Apple Messages flat-rtfd binary blob + UTF-8-coerced rtfdTXT.rtf... payload
    const string cocoaRtf = @"{\rtf1\ansi\ansicpg1252\cocoartf2908\cocoatextscaling0\cocoaplatform0{\fonttbl\f0\fnil\fcharset0 SFUI-Regular;}{\colortbl;\red255\green255\blue255;\red0\green0\blue0;}{\*\expandedcolortbl;;\cssrgb\c0\c0\c0;}\pard\f0\fs34 \cf2 OTP is 482910\uc0\u8232 Don\'92t share \uc1\u-10179?\u-8694?}";
    var binaryRtfd = Encoding.ASCII.GetBytes("rtfd\x04\x00\x00\x00TXT.rtf\x01\x00")
        .Concat(new byte[] { 0xFF, 0xFE })
        .Concat(Encoding.UTF8.GetBytes(cocoaRtf))
        .Concat(Encoding.ASCII.GetBytes("\x00\x00{trailing_meta}"))
        .ToArray();
    using (var rtfdBinContent = new ByteArrayContent(binaryRtfd))
    {
        rtfdBinContent.Headers.TryAddWithoutValidation("Content-Type", "application/octet-stream");
        var postRtfdBin = await http.PostAsync($"{baseUri}/clip?t={cs.ClipboardToken}", rtfdBinContent);
        Check(postRtfdBin.StatusCode == HttpStatusCode.OK && received?.Kind == "RichText" &&
              received.Text.Replace("\r\n", "\n") == "OTP is 482910\nDon\u2019t share \U0001F60A" &&
              !received.Text.Contains("rtfd") && !received.Text.Contains("cocoartf") && !received.Text.Contains("trailing_meta"),
            "ClipboardServer extracts clean SMS text from raw binary Apple flat-rtfd payloads");
    }

    var textRtfdPost = await http.PostAsync($"{baseUri}/clip?t={cs.ClipboardToken}",
        new StringContent("rtfdTXT.rtf\uFFFDH @" + cocoaRtf, Encoding.UTF8, "text/plain"));
    Check(textRtfdPost.StatusCode == HttpStatusCode.OK && received?.Kind == "RichText" &&
          received.Text.Replace("\r\n", "\n") == "OTP is 482910\nDon\u2019t share \U0001F60A",
        "ClipboardServer unwraps text/plain rtfdTXT.rtf... payloads from iOS Messages");

    var formRtfdPost = await http.PostAsync($"{baseUri}/clip?t={cs.ClipboardToken}",
        new StringContent("content=" + Uri.EscapeDataString("rtfdTXT.rtf.H @" + @"{\rtf1\ansi\cocoartf2908 {\fonttbl\f0\fnil;}https://example.org/sms}"), Encoding.UTF8, "application/x-www-form-urlencoded"));
    Check(formRtfdPost.StatusCode == HttpStatusCode.OK && received?.Kind == "Link" &&
          received.Text == "https://example.org/sms",
        "ClipboardServer classifies pure URL inside Form rtfd payload as Link");

    outgoing = new ClipboardOutgoingPayload(Encoding.UTF8.GetBytes("From Windows PC"), "text/plain; charset=utf-8");
    var getOut = await http.GetStringAsync($"{baseUri}/clip?t={cs.ClipboardToken}");
    Check(getOut == "From Windows PC", "ClipboardServer GET /clip serves PC clipboard to Copy from PC");

    var stateJson = await http.GetStringAsync($"{baseUri}/api/state?t={cs.ClipboardToken}");
    var portalHtml = await http.GetStringAsync($"{baseUri}/?t={cs.ClipboardToken}");
    var trav = await http.GetAsync($"{baseUri}/api/item/nothex?t={cs.ClipboardToken}");
    Check(stateJson.Contains("asep-studio-pc-airo.local") &&
          portalHtml.Contains("1-Minute iPhone Shortcuts Setup") &&
          portalHtml.Contains("Copy My PC URL") &&
          portalHtml.Contains("Send to PC") &&
          portalHtml.Contains("Copy from PC") &&
          trav.StatusCode == HttpStatusCode.NotFound,
        "ClipboardServer serves beginner companion portal, /api/state & blocks non-hex item IDs");

    var sendScFile = RuntimeLocator.FindShortcutFile(ClipboardServer.SendShortcutFileName);
    var copyScFile = RuntimeLocator.FindShortcutFile(ClipboardServer.CopyShortcutFileName);
    Check(RuntimeLocator.FindShortcutsDir() is not null && sendScFile is not null && copyScFile is not null,
        "RuntimeLocator finds bundled Apple-signed .shortcut files");

    var dlSendRes = await http.GetAsync($"{baseUri}/shortcuts/send-to-pc.shortcut?t={cs.ClipboardToken}");
    var dlCopyRes = await http.GetAsync($"{baseUri}/shortcuts/copy-from-pc.shortcut?t={cs.ClipboardToken}");
    var dlSendBytes = await dlSendRes.Content.ReadAsByteArrayAsync();
    var dlCopyBytes = await dlCopyRes.Content.ReadAsByteArrayAsync();
    Check(dlSendRes.StatusCode == HttpStatusCode.OK &&
          dlCopyRes.StatusCode == HttpStatusCode.OK &&
          dlSendBytes.Length > 1000 && dlSendBytes.AsSpan(0, 4).SequenceEqual("AEA1"u8) &&
          dlCopyBytes.Length > 1000 && dlCopyBytes.AsSpan(0, 4).SequenceEqual("AEA1"u8),
        "ClipboardServer serves Apple-signed AEA1 .shortcut downloads at /shortcuts/*.shortcut");
}
finally
{
    try { Directory.Delete(clipTmp, true); } catch { }
}

Console.WriteLine(failures == 0 ? "ALL_CORE_TESTS_PASSED" : $"{failures} TEST(S) FAILED");
return failures == 0 ? 0 : 1;
