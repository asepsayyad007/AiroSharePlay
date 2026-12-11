using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiroSharePlay.Core;

public sealed record ClipboardOutgoingPayload(
    byte[] Data,
    string ContentType,
    string? FileName = null);

public sealed record ClipboardIncomingPayload(
    string Kind,
    string ContentType,
    string Text,
    byte[] Data,
    string? FileName);

public sealed record ClipboardIncomingResult(
    bool Ok,
    string Message);

public sealed record ClipboardServerStatus(
    bool Running,
    int Port,
    string MdnsHost,
    string Token,
    string DeviceName,
    string SendShortcutUrl,
    string CopyShortcutUrl);

/// <summary>
/// Pure-TCP HTTP/1.1 LAN server for Wi-Fi Clipboard sharing &amp; iOS Shortcuts
/// (zero URLACL/admin requirement). Works over mDNS (&lt;host&gt;.local) and LAN IP.
/// </summary>
public sealed class ClipboardServer : IDisposable
{
    public const int MaxPayloadBytes = 25 * 1024 * 1024;
    const int MaxHeaderBytes = 64 * 1024;

    readonly object _gate = new();
    TcpListener? _listener;
    CancellationTokenSource? _cts;

    string _token = "";
    string _mdnsHost = "airoshareplay";
    string _deviceName = "AiroSharePlay";
    string _sendShortcutUrl = "";
    string _copyShortcutUrl = "";

    public Func<ClipboardIncomingPayload, Task<ClipboardIncomingResult>>? OnIncomingClipboardAsync { get; set; }
    public Func<Task<ClipboardOutgoingPayload?>>? OnProvideOutgoingAsync { get; set; }
    public Func<IReadOnlyList<ClipboardItem>>? OnGetHistory { get; set; }
    public Func<string, ClipboardOutgoingPayload?>? OnGetHistoryItemPayload { get; set; }
    public event Action<string>? Log;

    public int Port { get; private set; }
    public bool IsRunning => _listener is not null;

    public string BuildMdnsBaseUrl()
    {
        lock (_gate)
            return $"http://{_mdnsHost}.local:{Port}";
    }

    public string BuildClipEndpointUrl()
    {
        lock (_gate)
            return $"http://{_mdnsHost}.local:{Port}/clip?t={Uri.EscapeDataString(_token)}";
    }

    public string BuildPortalUrl()
    {
        lock (_gate)
            return $"http://{_mdnsHost}.local:{Port}/?t={Uri.EscapeDataString(_token)}";
    }

    public ClipboardServerStatus Status()
    {
        lock (_gate)
            return new ClipboardServerStatus(IsRunning, Port, _mdnsHost, _token, _deviceName, _sendShortcutUrl, _copyShortcutUrl);
    }

    public void UpdateMetadata(AppSettings settings)
    {
        lock (_gate)
        {
            _token = settings.ClipboardToken;
            _mdnsHost = SettingsStore.SanitizeMdnsLabel(settings.ClipboardMdnsHost);
            _deviceName = string.IsNullOrWhiteSpace(settings.DeviceName) ? Environment.MachineName : settings.DeviceName.Trim();
            _sendShortcutUrl = settings.SendToPcShortcutUrl ?? "";
            _copyShortcutUrl = settings.CopyFromPcShortcutUrl ?? "";
        }
    }

    public bool Start(AppSettings settings)
    {
        UpdateMetadata(settings);
        int wantPort = settings.ClipboardPort;

        lock (_gate)
        {
            if (_listener is not null && Port == wantPort)
                return true;
        }
        Stop();

        lock (_gate)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Any, wantPort);
                listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                _listener = listener;
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                _ = Task.Run(() => AcceptLoop(listener, token), token);
                Log?.Invoke($"Clipboard LAN server listening on http://{_mdnsHost}.local:{Port}/");
                return true;
            }
            catch (Exception ex)
            {
                Log?.Invoke($"Clipboard server failed to bind port {wantPort}: {ex.Message}");
                _listener = null;
                Port = 0;
                return false;
            }
        }
    }

    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            listener = _listener;
            cts = _cts;
            _listener = null;
            _cts = null;
            Port = 0;
        }
        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    public void Dispose() => Stop();

    async Task AcceptLoop(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(token);
                _ = Task.Run(() => HandleClientAsync(client, token), token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { if (token.IsCancellationRequested) break; }
            catch (Exception ex) { Log?.Invoke($"Accept error: {ex.Message}"); }
        }
    }

    async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            client.ReceiveTimeout = 20000;
            client.SendTimeout = 20000;
            try
            {
                await using var stream = client.GetStream();
                var (method, rawTarget, headers, leftover) = await ReadHeadersAsync(stream, token);
                if (method is null) return;

                var (path, query) = ParseTarget(rawTarget);
                headers.TryGetValue("x-airoshareplay-token", out var hdrToken);
                query.TryGetValue("t", out var qToken);
                if (!VerifyToken(qToken ?? hdrToken))
                {
                    await WriteTextResponseAsync(stream, 401, "Unauthorized",
                        "Invalid or missing token. Scan the QR code inside AiroSharePlay -> Clipboard.", "text/plain; charset=utf-8");
                    return;
                }

                if (method is "OPTIONS")
                {
                    await WriteResponseAsync(stream, 204, "No Content", [], "text/plain");
                    return;
                }

                if (path == "/clip" || path == "/clip/send" || path == "/api/clip")
                {
                    if (method is "GET" or "HEAD")
                    {
                        var payload = OnProvideOutgoingAsync is not null ? await OnProvideOutgoingAsync() : null;
                        if (payload is null || payload.Data.Length == 0)
                        {
                            await WriteResponseAsync(stream, 204, "No Content", [], "text/plain");
                            return;
                        }
                        var extraHeaders = new List<(string, string)> { ("Cache-Control", "no-store") };
                        if (!string.IsNullOrWhiteSpace(payload.FileName) &&
                            !payload.ContentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
                        {
                            var safe = ClipboardHistoryStore.SanitizeFileName(payload.FileName, "clipboard.bin").Replace("\"", "");
                            extraHeaders.Add(("Content-Disposition", $"inline; filename=\"{safe}\""));
                        }
                        await WriteResponseAsync(stream, 200, "OK", payload.Data, payload.ContentType,
                            extraHeaders: extraHeaders, headOnly: method == "HEAD");
                        return;
                    }

                    if (method != "POST" && method != "PUT")
                    {
                        await WriteTextResponseAsync(stream, 405, "Method Not Allowed", "Use GET or POST");
                        return;
                    }

                    var bodyBytes = await ReadBodyAsync(stream, headers, leftover, token);
                    if (bodyBytes is null)
                    {
                        await WriteTextResponseAsync(stream, 413, "Payload Too Large", "Max 25 MB per clipboard item");
                        return;
                    }

                    var incoming = ParseIncomingBody(headers, bodyBytes);
                    if (incoming is null)
                    {
                        await WriteTextResponseAsync(stream, 400, "Bad Request", "Clipboard payload was empty");
                        return;
                    }

                    var result = OnIncomingClipboardAsync is not null
                        ? await OnIncomingClipboardAsync(incoming)
                        : new ClipboardIncomingResult(true, "Received");
                    await WriteTextResponseAsync(stream, result.Ok ? 200 : 400, result.Ok ? "OK" : "Bad Request", result.Message);
                    return;
                }

                if (path == "/" || path == "/index.html")
                {
                    var html = BuildCompanionHtml();
                    await WriteTextResponseAsync(stream, 200, "OK", html, "text/html; charset=utf-8");
                    return;
                }

                if (path == "/api/state" && method == "GET")
                {
                    var st = Status();
                    var history = OnGetHistory?.Invoke() ?? [];
                    var json = JsonSerializer.Serialize(new
                    {
                        deviceName = st.DeviceName,
                        mdnsUrl = $"http://{st.MdnsHost}.local:{st.Port}",
                        clipEndpoint = BuildClipEndpointUrl(),
                        sendShortcutUrl = st.SendShortcutUrl,
                        copyShortcutUrl = st.CopyShortcutUrl,
                        history = history.Select(h => new
                        {
                            id = h.Id,
                            kind = h.Kind,
                            source = h.Source,
                            time = h.DisplayTime,
                            title = h.Title,
                            text = h.Kind is "Image" or "File" ? "" : h.TextContent,
                            isLink = h.IsLink,
                            isImage = h.IsImage,
                            isFile = h.IsFile,
                            fileName = h.FileName ?? "",
                            size = ClipboardItem.FormatSize(h.ByteSize),
                        }),
                    });
                    await WriteTextResponseAsync(stream, 200, "OK", json, "application/json; charset=utf-8");
                    return;
                }

                if (path.StartsWith("/api/item/", StringComparison.Ordinal) && method == "GET")
                {
                    var id = path["/api/item/".Length..].Trim();
                    var itemPayload = id.Length is >= 4 and <= 32 && id.All(char.IsAsciiHexDigit)
                        ? OnGetHistoryItemPayload?.Invoke(id)
                        : null;
                    if (itemPayload is null)
                    {
                        await WriteTextResponseAsync(stream, 404, "Not Found", "Item not found");
                        return;
                    }
                    var extra = new List<(string, string)>();
                    if (!string.IsNullOrWhiteSpace(itemPayload.FileName))
                        extra.Add(("Content-Disposition", $"inline; filename=\"{ClipboardHistoryStore.SanitizeFileName(itemPayload.FileName, "item.bin")}\""));
                    await WriteResponseAsync(stream, 200, "OK", itemPayload.Data, itemPayload.ContentType, extra);
                    return;
                }

                await WriteTextResponseAsync(stream, 404, "Not Found", "Not found");
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (Exception ex) { Log?.Invoke($"HTTP client error: {ex.Message}"); }
        }
    }

    bool VerifyToken(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate)) return false;
        string expected;
        lock (_gate) expected = _token;
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(candidate.Trim());
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    static async Task<(string? Method, string Target, Dictionary<string, string> Headers, byte[] Leftover)> ReadHeadersAsync(
        NetworkStream stream, CancellationToken token)
    {
        var ms = new MemoryStream();
        var buf = new byte[4096];
        int headerEnd = -1;
        while (ms.Length < MaxHeaderBytes)
        {
            int n = await stream.ReadAsync(buf, token);
            if (n <= 0) return (null, "", [], []);
            ms.Write(buf, 0, n);
            headerEnd = FindHeaderEnd(ms.GetBuffer(), (int)ms.Length);
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0) return (null, "", [], []);

        var all = ms.ToArray();
        var headText = Encoding.ASCII.GetString(all, 0, headerEnd);
        var lines = headText.Split("\r\n");
        if (lines.Length == 0) return (null, "", [], []);

        var reqParts = lines[0].Split(' ', 3);
        if (reqParts.Length < 2) return (null, "", [], []);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            var k = lines[i][..colon].Trim();
            var v = lines[i][(colon + 1)..].Trim();
            headers[k] = v;
        }

        int bodyStart = headerEnd + 4;
        var leftover = bodyStart < all.Length ? all[bodyStart..] : [];
        return (reqParts[0].ToUpperInvariant(), reqParts[1], headers, leftover);
    }

    static int FindHeaderEnd(byte[] buf, int length) => FindHeaderEnd(buf.AsSpan(0, length));

    static int FindHeaderEnd(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    static async Task<byte[]?> ReadBodyAsync(NetworkStream stream, Dictionary<string, string> headers, byte[] leftover, CancellationToken token)
    {
        long contentLength = 0;
        if (headers.TryGetValue("content-length", out var clRaw) && long.TryParse(clRaw, out var parsedLen))
            contentLength = parsedLen;

        if (contentLength > MaxPayloadBytes) return null;

        if (headers.TryGetValue("expect", out var exp) && exp.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
        {
            await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), token);
            await stream.FlushAsync(token);
        }

        if (contentLength <= 0)
            return leftover;

        int target = (int)contentLength;
        var result = new byte[target];
        int copied = Math.Min(leftover.Length, target);
        Array.Copy(leftover, 0, result, 0, copied);
        while (copied < target)
        {
            int n = await stream.ReadAsync(result.AsMemory(copied, target - copied), token);
            if (n <= 0) break;
            copied += n;
        }
        return copied == target ? result : result[..copied];
    }

    public static ClipboardIncomingPayload? ParseIncomingBody(Dictionary<string, string> headers, byte[] rawBody)
    {
        if (rawBody.Length == 0) return null;
        headers.TryGetValue("content-type", out var ct);
        headers.TryGetValue("x-filename", out var xFile);
        var mime = (ct ?? "").Trim();

        if (mime.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            var part = TryExtractMultipart(mime, rawBody);
            if (part is not null)
                return BuildPayloadFromBytes(part.Value.Data, part.Value.ContentType, part.Value.FileName ?? xFile);
        }

        if (mime.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (JsonNode.Parse(rawBody) is JsonObject obj)
                {
                    var b64 = (string?)obj["dataBase64"];
                    var fileName = (string?)obj["fileName"] ?? (string?)obj["name"] ?? xFile;
                    var jMime = (string?)obj["mime"] ?? (string?)obj["contentType"];
                    if (!string.IsNullOrWhiteSpace(b64))
                        return BuildPayloadFromBytes(Convert.FromBase64String(b64), jMime, fileName);

                    var textVal = (string?)obj["text"] ?? (string?)obj["url"];
                    if (!string.IsNullOrWhiteSpace(textVal))
                    {
                        var (kind, norm) = ClipboardHistoryStore.ClassifyText(textVal);
                        return new ClipboardIncomingPayload(kind, "text/plain; charset=utf-8", norm, Encoding.UTF8.GetBytes(norm), null);
                    }
                }
            }
            catch { }
        }

        return BuildPayloadFromBytes(rawBody, mime, xFile);
    }

    static ClipboardIncomingPayload? BuildPayloadFromBytes(byte[] data, string? contentType, string? fileName)
    {
        if (data.Length == 0) return null;
        var (kind, mime, ext) = ClipboardHistoryStore.SniffPayload(data, contentType, fileName);
        if (kind is "Image" or "File")
        {
            var finalName = ClipboardHistoryStore.SanitizeFileName(fileName,
                kind == "Image" ? $"clipboard-{DateTime.Now:yyyyMMdd-HHmmss}{ext}" : $"clipboard-{DateTime.Now:yyyyMMdd-HHmmss}{ext}");
            return new ClipboardIncomingPayload(kind, mime, finalName, data, finalName);
        }

        var text = Encoding.UTF8.GetString(data).Trim('\0');
        if (string.IsNullOrWhiteSpace(text)) return null;
        var (textKind, normalized) = ClipboardHistoryStore.ClassifyText(text, kind == "RichText");
        return new ClipboardIncomingPayload(textKind, mime, normalized, data, fileName);
    }

    static (byte[] Data, string? ContentType, string? FileName)? TryExtractMultipart(string contentTypeHeader, byte[] body)
    {
        var idx = contentTypeHeader.IndexOf("boundary=", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var bnd = contentTypeHeader[(idx + 9)..].Split(';')[0].Trim().Trim('"');
        if (string.IsNullOrEmpty(bnd)) return null;

        var delim = Encoding.ASCII.GetBytes("--" + bnd);
        int pos = IndexOfBytes(body, delim, 0);
        if (pos < 0) return null;

        while (pos >= 0)
        {
            pos += delim.Length;
            if (pos + 2 <= body.Length && body[pos] == (byte)'-' && body[pos + 1] == (byte)'-') break;
            if (pos + 2 <= body.Length && body[pos] == (byte)'\r' && body[pos + 1] == (byte)'\n') pos += 2;

            int headEnd = FindHeaderEnd(body.AsSpan(pos));
            if (headEnd < 0) break;
            var partHeaders = Encoding.UTF8.GetString(body, pos, headEnd);
            int dataStart = pos + headEnd + 4;
            int nextDelim = IndexOfBytes(body, delim, dataStart);
            if (nextDelim < 0) break;

            int dataEnd = nextDelim;
            if (dataEnd >= 2 && body[dataEnd - 2] == (byte)'\r' && body[dataEnd - 1] == (byte)'\n')
                dataEnd -= 2;

            string? partFile = null, partMime = null;
            foreach (var line in partHeaders.Split("\r\n"))
            {
                if (line.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase))
                    partMime = line["Content-Type:".Length..].Trim();
                else if (line.StartsWith("Content-Disposition:", StringComparison.OrdinalIgnoreCase))
                {
                    var fnIdx = line.IndexOf("filename=\"", StringComparison.OrdinalIgnoreCase);
                    if (fnIdx >= 0)
                    {
                        var endQ = line.IndexOf('"', fnIdx + 10);
                        if (endQ > fnIdx + 10) partFile = line[(fnIdx + 10)..endQ];
                    }
                }
            }

            if (dataEnd > dataStart)
                return (body[dataStart..dataEnd], partMime, partFile);
            pos = nextDelim;
        }
        return null;
    }

    static int IndexOfBytes(byte[] haystack, byte[] needle, int start)
    {
        for (int i = start; i <= haystack.Length - needle.Length; i++)
        {
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle))
                return i;
        }
        return -1;
    }

    static (string Path, Dictionary<string, string> Query) ParseTarget(string target)
    {
        int q = target.IndexOf('?');
        var path = (q >= 0 ? target[..q] : target).Trim();
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (q >= 0 && q + 1 < target.Length)
        {
            foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq > 0)
                    dict[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }
        return (path, dict);
    }

    static async Task WriteTextResponseAsync(NetworkStream stream, int code, string reason, string text, string contentType = "text/plain; charset=utf-8") =>
        await WriteResponseAsync(stream, code, reason, Encoding.UTF8.GetBytes(text), contentType);

    static async Task WriteResponseAsync(
        NetworkStream stream, int code, string reason, byte[] body, string contentType,
        List<(string Name, string Value)>? extraHeaders = null, bool headOnly = false)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {code} {reason}\r\n");
        sb.Append($"Content-Type: {contentType}\r\n");
        sb.Append($"Content-Length: {body.Length}\r\n");
        sb.Append("Access-Control-Allow-Origin: *\r\n");
        sb.Append("Connection: close\r\n");
        if (extraHeaders is not null)
            foreach (var (name, value) in extraHeaders)
                sb.Append($"{name}: {value}\r\n");
        sb.Append("\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
        if (!headOnly && body.Length > 0)
            await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    string BuildCompanionHtml()
    {
        var st = Status();
        var clipUrl = $"http://{st.MdnsHost}.local:{st.Port}/clip?t={Uri.EscapeDataString(st.Token)}";
        var tokJs = JsonSerializer.Serialize(st.Token);
        var hostUrlJs = JsonSerializer.Serialize(clipUrl);
        var sendScHtml = string.IsNullOrEmpty(st.SendShortcutUrl)
            ? ""
            : $"<a class='btn primary' href='{WebUtility.HtmlEncode(st.SendShortcutUrl)}'>Add Send to PC Shortcut (iCloud)</a>";
        var copyScHtml = string.IsNullOrEmpty(st.CopyShortcutUrl)
            ? ""
            : $"<a class='btn primary' href='{WebUtility.HtmlEncode(st.CopyShortcutUrl)}'>Add Copy from PC Shortcut (iCloud)</a>";

        return $$$"""
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>AiroSharePlay Clipboard · {{{WebUtility.HtmlEncode(st.DeviceName)}}}</title>
<style>
  :root{color-scheme:dark light;--bg:#0e1117;--card:#171c28;--border:#262d40;--txt:#f1f5f9;--muted:#94a3b8;--accent:#4f8bff;}
  @media(prefers-color-scheme:light){:root{--bg:#f5f7fb;--card:#fff;--border:#e2e8f0;--txt:#0f172a;--muted:#475569;--accent:#2563eb;}}
  body{margin:0;padding:16px;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',sans-serif;background:var(--bg);color:var(--txt);}
  .wrap{max-width:640px;margin:0 auto;display:grid;gap:14px;}
  .card{background:var(--card);border:1px solid var(--border);border-radius:14px;padding:16px;}
  h1,h2{margin:0 0 8px;font-size:18px;} h2{font-size:15px;}
  p,li{color:var(--muted);font-size:13.5px;line-height:1.45;}
  textarea,input[type=file]{width:100%;box-sizing:border-box;border-radius:10px;border:1px solid var(--border);padding:10px;background:var(--bg);color:var(--txt);font:inherit;}
  .row{display:flex;gap:8px;flex-wrap:wrap;margin-top:10px;}
  .btn{border:1px solid var(--border);border-radius:10px;padding:10px 14px;background:transparent;color:var(--txt);font-weight:600;text-decoration:none;cursor:pointer;font-size:13.5px;}
  .btn.primary{background:var(--accent);border-color:var(--accent);color:#fff;}
  code{word-break:break-all;font-size:12px;background:var(--bg);padding:4px 8px;border-radius:6px;display:block;margin:8px 0;}
  .item{padding:10px 0;border-top:1px solid var(--border);}
  .item:first-child{border-top:none;padding-top:0;}
  .meta{font-size:12px;color:var(--muted);margin-bottom:4px;}
  .toast{font-size:13px;color:var(--accent);margin-top:8px;min-height:18px;}
</style>
</head>
<body>
<div class="wrap">
  <div class="card">
    <h1>AiroSharePlay Wi-Fi Clipboard</h1>
    <p>Connected to <b>{{{WebUtility.HtmlEncode(st.DeviceName)}}}</b> via mDNS (<code>{{{WebUtility.HtmlEncode(st.MdnsHost)}}}.local:{{{st.Port}}}</code>)</p>
    <textarea id="txt" rows="3" placeholder="Paste text or a link here to send to {{{WebUtility.HtmlEncode(st.DeviceName)}}}..."></textarea>
    <div class="row">
      <button class="btn primary" onclick="sendText()">Send Text / Link to PC</button>
      <button class="btn" onclick="copyFromPc()">Copy from PC</button>
    </div>
    <div class="row">
      <input id="file" type="file" onchange="sendFile(this.files[0])">
    </div>
    <div id="status" class="toast"></div>
  </div>

  <div class="card">
    <h2>iOS Shortcuts Setup (2 Shortcuts)</h2>
    <p>Shortcut Endpoint URL (uses mDNS so IP changes never break it):</p>
    <code id="ep">{{{WebUtility.HtmlEncode(clipUrl)}}}</code>
    <div class="row">
      <button class="btn primary" onclick="copyEndpoint()">Copy Shortcut URL</button>
      {{{sendScHtml}}}
      {{{copyScHtml}}}
    </div>
    <ol>
      <li><b>Send to PC</b>: <i>Get Clipboard</i> → <i>URL</i> (paste above) → <i>Get Contents of URL</i> (Method: <b>POST</b>, Request Body: <b>File = Clipboard</b>) → <i>Show Notification</i>.</li>
      <li><b>Copy from PC</b>: <i>URL</i> (paste above) → <i>Get Contents of URL</i> (Method: <b>GET</b>) → <i>Set Clipboard</i>.</li>
    </ol>
  </div>

  <div class="card">
    <h2>Recent 5 Items</h2>
    <div id="hist"><p>Loading...</p></div>
  </div>
</div>
<script>
const TOK = {{{tokJs}}};
const EP = {{{hostUrlJs}}};
const esc = s => String(s || '').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/"/g,'&quot;');
const msg = s => document.getElementById('status').textContent = s;
async function copyEndpoint(){
  try { await navigator.clipboard.writeText(EP); msg('Shortcut URL copied — paste into iOS Shortcuts.'); }
  catch { msg('Select and copy the endpoint URL above.'); }
}
async function sendText(){
  const v = document.getElementById('txt').value;
  if(!v.trim()) return msg('Enter text or a link first.');
  const r = await fetch('/clip?t='+encodeURIComponent(TOK), {method:'POST', headers:{'Content-Type':'text/plain; charset=utf-8'}, body:v});
  msg(await r.text()); loadHist();
}
async function sendFile(f){
  if(!f) return;
  const fd = new FormData(); fd.append('file', f, f.name);
  const r = await fetch('/clip?t='+encodeURIComponent(TOK), {method:'POST', body:fd});
  msg(await r.text()); loadHist();
}
async function copyFromPc(){
  const r = await fetch('/clip?t='+encodeURIComponent(TOK));
  if(r.status === 204) return msg('PC clipboard is empty.');
  const ct = r.headers.get('content-type') || '';
  if(ct.startsWith('text/')){
    const t = await r.text();
    document.getElementById('txt').value = t;
    try { await navigator.clipboard.writeText(t); msg('Copied PC clipboard to iPhone.'); }
    catch { msg('Loaded PC clipboard into text box — tap Copy.'); }
  } else {
    const b = await r.blob();
    const u = URL.createObjectURL(b);
    window.open(u, '_blank');
    msg('Opened PC clipboard media.');
  }
}
async function loadHist(){
  const r = await fetch('/api/state?t='+encodeURIComponent(TOK));
  const d = await r.json();
  const box = document.getElementById('hist');
  if(!d.history.length){ box.innerHTML = '<p>No clipboard items yet.</p>'; return; }
  box.innerHTML = d.history.map(it => {
    const t = esc(it.title);
    const val = it.isLink ? `<a href="${esc(it.text)}" target="_blank" rel="noopener">${t}</a>` : (it.isImage || it.isFile ? `<a href="/api/item/${encodeURIComponent(it.id)}?t=${encodeURIComponent(TOK)}" target="_blank">${t}</a>` : t);
    return `<div class="item"><div class="meta">${esc(it.source)} · ${esc(it.kind)} · ${esc(it.time)} · ${esc(it.size)}</div><div>${val}</div></div>`;
  }).join('');
}
loadHist();
</script>
</body>
</html>
""";
    }
}
