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
    bool RequireToken,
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
    public const string SendShortcutFileName = "Send to PC.shortcut";
    public const string CopyShortcutFileName = "Copy from PC.shortcut";
    const int MaxHeaderBytes = 64 * 1024;

    readonly object _gate = new();
    TcpListener? _listener;
    CancellationTokenSource? _cts;

    string _token = "";
    bool _requireToken;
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

    public static string FormatClipUrl(AppSettings s, int? portOverride = null)
    {
        var host = SettingsStore.SanitizeMdnsLabel(s.ClipboardMdnsHost);
        var port = portOverride is > 0 ? portOverride.Value : s.ClipboardPort;
        return s.ClipboardRequireToken
            ? $"http://{host}.local:{port}/clip?t={Uri.EscapeDataString(s.ClipboardToken)}"
            : $"http://{host}.local:{port}/clip";
    }

    public static string FormatPortalUrl(AppSettings s, int? portOverride = null, string? hostOverride = null)
    {
        var host = !string.IsNullOrWhiteSpace(hostOverride)
            ? hostOverride
            : $"{SettingsStore.SanitizeMdnsLabel(s.ClipboardMdnsHost)}.local";
        var port = portOverride is > 0 ? portOverride.Value : s.ClipboardPort;
        return s.ClipboardRequireToken
            ? $"http://{host}:{port}/?t={Uri.EscapeDataString(s.ClipboardToken)}"
            : $"http://{host}:{port}/";
    }

    public string BuildMdnsBaseUrl()
    {
        lock (_gate)
            return $"http://{_mdnsHost}.local:{Port}";
    }

    public string BuildClipEndpointUrl()
    {
        lock (_gate)
            return _requireToken
                ? $"http://{_mdnsHost}.local:{Port}/clip?t={Uri.EscapeDataString(_token)}"
                : $"http://{_mdnsHost}.local:{Port}/clip";
    }

    public string BuildPortalUrl()
    {
        lock (_gate)
            return _requireToken
                ? $"http://{_mdnsHost}.local:{Port}/?t={Uri.EscapeDataString(_token)}"
                : $"http://{_mdnsHost}.local:{Port}/";
    }

    public ClipboardServerStatus Status()
    {
        lock (_gate)
            return new ClipboardServerStatus(IsRunning, Port, _mdnsHost, _requireToken, _token, _deviceName, _sendShortcutUrl, _copyShortcutUrl);
    }

    public void UpdateMetadata(AppSettings settings)
    {
        lock (_gate)
        {
            _requireToken = settings.ClipboardRequireToken;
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

                if ((method is "GET" or "HEAD") && TryResolveBundledShortcut(path) is { } shortcutAsset)
                {
                    var bytes = await File.ReadAllBytesAsync(shortcutAsset.FullPath, token);
                    var extra = new List<(string, string)>
                    {
                        ("Cache-Control", "no-store"),
                        ("Content-Disposition", $"attachment; filename=\"{shortcutAsset.FileName}\""),
                    };
                    await WriteResponseAsync(stream, 200, "OK", bytes, "application/octet-stream",
                        extraHeaders: extra, headOnly: method == "HEAD");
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
        bool require;
        string expected;
        lock (_gate)
        {
            require = _requireToken;
            expected = _token;
        }
        if (!require) return true;
        if (string.IsNullOrEmpty(candidate)) return false;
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

        if (headers.TryGetValue("transfer-encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            return await ReadChunkedBodyAsync(stream, leftover, token);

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

    static async Task<byte[]?> ReadChunkedBodyAsync(NetworkStream stream, byte[] leftover, CancellationToken token)
    {
        var raw = new MemoryStream();
        if (leftover.Length > 0) raw.Write(leftover);
        var output = new MemoryStream();
        var buf = new byte[8192];
        int cursor = 0;

        while (output.Length <= MaxPayloadBytes)
        {
            var data = raw.GetBuffer();
            int len = (int)raw.Length;
            int lineEnd = FindCrlf(data, cursor, len);
            while (lineEnd < 0)
            {
                int n = await stream.ReadAsync(buf, token);
                if (n <= 0) return output.ToArray();
                raw.Seek(0, SeekOrigin.End);
                raw.Write(buf, 0, n);
                data = raw.GetBuffer();
                len = (int)raw.Length;
                lineEnd = FindCrlf(data, cursor, len);
            }

            var sizeLine = Encoding.ASCII.GetString(data, cursor, lineEnd - cursor).Split(';')[0].Trim();
            if (!int.TryParse(sizeLine, System.Globalization.NumberStyles.HexNumber, null, out int chunkSize) || chunkSize < 0)
                break;
            cursor = lineEnd + 2;
            if (chunkSize == 0) break;
            if (output.Length + chunkSize > MaxPayloadBytes) return null;

            while (len - cursor < chunkSize + 2)
            {
                int n = await stream.ReadAsync(buf, token);
                if (n <= 0) break;
                raw.Seek(0, SeekOrigin.End);
                raw.Write(buf, 0, n);
                data = raw.GetBuffer();
                len = (int)raw.Length;
            }
            int avail = Math.Min(chunkSize, Math.Max(0, len - cursor));
            if (avail > 0) output.Write(data, cursor, avail);
            cursor += avail;
            if (cursor + 2 <= len && data[cursor] == '\r' && data[cursor + 1] == '\n') cursor += 2;
        }
        return output.ToArray();

        static int FindCrlf(byte[] b, int start, int limit)
        {
            for (int i = start; i <= limit - 2; i++)
                if (b[i] == '\r' && b[i + 1] == '\n') return i;
            return -1;
        }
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

        if (mime.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            var formText = ExtractFormText(Encoding.UTF8.GetString(rawBody));
            if (!string.IsNullOrWhiteSpace(formText))
            {
                bool hasRtf = ClipboardHistoryStore.IndexOfRtfStart(Encoding.UTF8.GetBytes(formText)) >= 0;
                string unwrapped = hasRtf ? RtfToPlainText(formText) : (TryExtractCanonicalUrlFromHtml(formText) ?? formText);
                if (string.IsNullOrWhiteSpace(unwrapped)) unwrapped = formText;
                var (kind, norm) = ClipboardHistoryStore.ClassifyText(unwrapped, hasRtf);
                return new ClipboardIncomingPayload(kind, "text/plain; charset=utf-8", norm, Encoding.UTF8.GetBytes(norm), null);
            }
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

                    var textVal = (string?)obj["text"] ?? (string?)obj["url"] ?? (string?)obj["content"];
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

    public static string ExtractFormText(string rawForm)
    {
        if (string.IsNullOrEmpty(rawForm)) return "";
        if (!rawForm.Contains('=', StringComparison.Ordinal))
            return WebUtility.UrlDecode(rawForm);

        var pairs = rawForm.Split('&', StringSplitOptions.RemoveEmptyEntries);
        var parsed = new List<(string Key, string Value)>();
        foreach (var pair in pairs)
        {
            int eq = pair.IndexOf('=');
            if (eq < 0)
            {
                parsed.Add(("", WebUtility.UrlDecode(pair)));
            }
            else
            {
                var k = WebUtility.UrlDecode(pair[..eq]).Trim();
                var v = WebUtility.UrlDecode(pair[(eq + 1)..]);
                parsed.Add((k, v));
            }
        }

        string[] preferredKeys = ["content", "text", "clipboard", "url", "data", "value", "body", "message"];
        foreach (var pref in preferredKeys)
        {
            var hit = parsed.FirstOrDefault(p => p.Key.Equals(pref, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(p.Value));
            if (!string.IsNullOrEmpty(hit.Value)) return hit.Value;
        }

        if (parsed.Count == 1)
            return !string.IsNullOrEmpty(parsed[0].Value) ? parsed[0].Value : parsed[0].Key;

        return string.Join(Environment.NewLine, parsed.Select(p => string.IsNullOrEmpty(p.Key) ? p.Value : p.Value).Where(v => !string.IsNullOrEmpty(v)));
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

        if (kind == "RichText")
        {
            int rtfStart = ClipboardHistoryStore.IndexOfRtfStart(data);
            var rtfSource = rtfStart >= 0 ? Encoding.UTF8.GetString(data[rtfStart..]) : Encoding.UTF8.GetString(data).Trim('\0');
            var plain = RtfToPlainText(rtfSource);
            var fallback = Encoding.UTF8.GetString(data).Trim('\0');
            var (rtfKind, normalized) = ClipboardHistoryStore.ClassifyText(string.IsNullOrWhiteSpace(plain) ? fallback : plain, hasRtf: true);
            return new ClipboardIncomingPayload(rtfKind, mime, normalized, data, fileName);
        }

        var rawText = Encoding.UTF8.GetString(data).Trim('\0');
        if (string.IsNullOrWhiteSpace(rawText)) return null;

        var unwrappedText = TryExtractCanonicalUrlFromHtml(rawText) ?? rawText;
        var (textKind, normalizedText) = ClipboardHistoryStore.ClassifyText(unwrappedText, false);
        return new ClipboardIncomingPayload(textKind, mime, normalizedText, data, fileName);
    }

    static readonly System.Text.RegularExpressions.Regex[] CanonicalHtmlPatterns =
    [
        new(@"<link[^>]+rel\s*=\s*[""']?canonical[""']?[^>]+href\s*=\s*[""'](https?://[^""'\s<>]+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled),
        new(@"<link[^>]+href\s*=\s*[""'](https?://[^""'\s<>]+)[""'][^>]+rel\s*=\s*[""']?canonical[""']?", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled),
        new(@"<meta[^>]+(?:property|name)\s*=\s*[""']?(?:og:url|twitter:url)[""']?[^>]+content\s*=\s*[""'](https?://[^""'\s<>]+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled),
        new(@"<meta[^>]+content\s*=\s*[""'](https?://[^""'\s<>]+)[""'][^>]+(?:property|name)\s*=\s*[""']?(?:og:url|twitter:url)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled),
    ];

    public static string? TryExtractCanonicalUrlFromHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html) || html.Length < 120) return null;
        var trimmed = html.TrimStart();
        if (!trimmed.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!trimmed.Contains("<head", StringComparison.OrdinalIgnoreCase) ||
            !trimmed.Contains("<body", StringComparison.OrdinalIgnoreCase))
            return null;

        int headEnd = trimmed.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        var head = headEnd > 0 ? trimmed[..headEnd] : trimmed[..Math.Min(trimmed.Length, 16384)];
        foreach (var rx in CanonicalHtmlPatterns)
        {
            var m = rx.Match(head);
            if (!m.Success) continue;
            var candidate = WebUtility.HtmlDecode(m.Groups[1].Value.Trim());
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                return uri.AbsoluteUri;
        }
        return null;
    }

    public static string RtfToPlainText(string rtf)
    {
        if (string.IsNullOrWhiteSpace(rtf)) return rtf ?? "";
        int start = ClipboardHistoryStore.IndexOfRtfStart(Encoding.UTF8.GetBytes(rtf));
        if (start < 0) return rtf;
        // Re-locate on chars if UTF-8 offset differs from char offset due to wrapper prefix
        int charStart = rtf.IndexOf("{\\rtf", StringComparison.OrdinalIgnoreCase);
        if (charStart < 0) return rtf;

        var sb = new StringBuilder();
        var skipGroups = new Stack<bool>();
        var ucStack = new Stack<int>();
        bool currentSkip = false;
        int unicodeSkip = 1;
        int depth = 0;
        int i = charStart;

        static bool IsSkipDestination(ReadOnlySpan<char> span)
        {
            string[] skipped = ["\\*", "\\fonttbl", "\\colortbl", "\\stylesheet", "\\info", "\\pict",
                "\\object", "\\listtable", "\\listoverridetable", "\\revtbl", "\\rsidtbl", "\\filetbl", "\\mmathPr"];
            foreach (var kw in skipped)
            {
                if (!span.StartsWith(kw, StringComparison.OrdinalIgnoreCase)) continue;
                if (kw == "\\*" || span.Length == kw.Length || !char.IsLetter(span[kw.Length]))
                    return true;
            }
            return false;
        }

        static char DecodeWin1252Byte(int code) => code switch
        {
            0x80 => '\u20AC', 0x82 => '\u201A', 0x83 => '\u0192', 0x84 => '\u201E', 0x85 => '\u2026',
            0x86 => '\u2020', 0x87 => '\u2021', 0x88 => '\u02C6', 0x89 => '\u2030', 0x8A => '\u0160',
            0x8B => '\u2039', 0x8C => '\u0152', 0x8E => '\u017D', 0x91 => '\u2018', 0x92 => '\u2019',
            0x93 => '\u201C', 0x94 => '\u201D', 0x95 => '\u2022', 0x96 => '\u2013', 0x97 => '\u2014',
            0x98 => '\u02DC', 0x99 => '\u2122', 0x9A => '\u0161', 0x9B => '\u203A', 0x9C => '\u0153',
            0x9E => '\u017E', 0x9F => '\u0178',
            _ => (char)code
        };

        while (i < rtf.Length)
        {
            char c = rtf[i];
            if (c == '{')
            {
                depth++;
                skipGroups.Push(currentSkip);
                ucStack.Push(unicodeSkip);
                i++;
                if (i < rtf.Length && rtf[i] == '\\' && IsSkipDestination(rtf.AsSpan(i)))
                    currentSkip = true;
                continue;
            }
            if (c == '}')
            {
                depth--;
                currentSkip = skipGroups.Count > 0 && skipGroups.Pop();
                unicodeSkip = ucStack.Count > 0 ? ucStack.Pop() : 1;
                i++;
                if (depth <= 0) break;
                continue;
            }
            if (currentSkip) { i++; continue; }
            if (c == '\r' || c == '\n') { i++; continue; }
            if (c == '\\')
            {
                i++;
                if (i >= rtf.Length) break;
                char next = rtf[i];
                if (next is '\\' or '{' or '}') { sb.Append(next); i++; continue; }
                if (next is '\r' or '\n')
                {
                    i++;
                    if (next == '\r' && i < rtf.Length && rtf[i] == '\n') i++;
                    sb.AppendLine();
                    continue;
                }
                if (next == '~') { sb.Append(' '); i++; continue; }
                if (next == '_') { sb.Append('-'); i++; continue; }
                if (next == '-') { i++; continue; }
                if (next == '\'')
                {
                    if (i + 2 < rtf.Length && int.TryParse(rtf.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out int code))
                        sb.Append(DecodeWin1252Byte(code));
                    i += Math.Min(3, rtf.Length - i);
                    continue;
                }
                int wordStart = i;
                while (i < rtf.Length && char.IsLetter(rtf[i])) i++;
                var word = rtf[wordStart..i];
                bool hasParam = false;
                int paramVal = 0;
                if (i < rtf.Length && (rtf[i] == '-' || char.IsDigit(rtf[i])))
                {
                    int pStart = i;
                    if (rtf[i] == '-') i++;
                    while (i < rtf.Length && char.IsDigit(rtf[i])) i++;
                    hasParam = int.TryParse(rtf[pStart..i], out paramVal);
                }
                if (i < rtf.Length && rtf[i] == ' ') i++;

                if (word is "par" or "line") sb.AppendLine();
                else if (word == "tab") sb.Append('\t');
                else if (word == "emdash") sb.Append('\u2014');
                else if (word == "endash") sb.Append('\u2013');
                else if (word == "lquote") sb.Append('\u2018');
                else if (word == "rquote") sb.Append('\u2019');
                else if (word == "ldblquote") sb.Append('\u201C');
                else if (word == "rdblquote") sb.Append('\u201D');
                else if (word == "bullet") sb.Append('\u2022');
                else if (word == "uc") unicodeSkip = hasParam ? Math.Clamp(paramVal, 0, 16) : 1;
                else if (word == "u" && hasParam)
                {
                    char uch = (char)unchecked((ushort)paramVal);
                    if (uch is '\u2028' or '\u2029') sb.AppendLine();
                    else sb.Append(uch);

                    for (int s = 0; s < unicodeSkip && i < rtf.Length; s++)
                    {
                        if (rtf[i] is '{' or '}') break;
                        if (rtf[i] == '\\' && i + 3 < rtf.Length && rtf[i + 1] == '\'')
                            i += 4;
                        else
                            i++;
                    }
                }
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString().Trim();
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

    public static (string FileName, string FullPath)? TryResolveBundledShortcut(string path)
    {
        var fileName = path.ToLowerInvariant() switch
        {
            "/shortcuts/send-to-pc.shortcut" or "/shortcuts/sendtopc.shortcut" => SendShortcutFileName,
            "/shortcuts/copy-from-pc.shortcut" or "/shortcuts/copyfrompc.shortcut" => CopyShortcutFileName,
            _ => null
        };
        if (fileName is null) return null;
        var fullPath = RuntimeLocator.FindShortcutFile(fileName);
        return fullPath is not null && File.Exists(fullPath) ? (fileName, fullPath) : null;
    }

    string BuildCompanionHtml()
    {
        var st = Status();
        var qSuffix = st.RequireToken ? $"?t={Uri.EscapeDataString(st.Token)}" : "";
        var clipUrl = $"http://{st.MdnsHost}.local:{st.Port}/clip{qSuffix}";
        var tokJs = JsonSerializer.Serialize(st.RequireToken ? st.Token : "");
        var hostUrlJs = JsonSerializer.Serialize(clipUrl);

        var hasBundledSend = RuntimeLocator.FindShortcutFile(SendShortcutFileName) is not null;
        var hasBundledCopy = RuntimeLocator.FindShortcutFile(CopyShortcutFileName) is not null;
        var bundledBtns = new StringBuilder();
        if (hasBundledSend)
            bundledBtns.Append($"<a class='btn primary' href='/shortcuts/send-to-pc.shortcut{WebUtility.HtmlEncode(qSuffix)}'>Install Send to PC (.shortcut)</a>");
        if (hasBundledCopy)
            bundledBtns.Append($"<a class='btn primary' href='/shortcuts/copy-from-pc.shortcut{WebUtility.HtmlEncode(qSuffix)}'>Install Copy from PC (.shortcut)</a>");

        var sendScHtml = string.IsNullOrEmpty(st.SendShortcutUrl)
            ? ""
            : $"<a class='btn' href='{WebUtility.HtmlEncode(st.SendShortcutUrl)}'>Send to PC (iCloud)</a>";
        var copyScHtml = string.IsNullOrEmpty(st.CopyShortcutUrl)
            ? ""
            : $"<a class='btn' href='{WebUtility.HtmlEncode(st.CopyShortcutUrl)}'>Copy from PC (iCloud)</a>";

        return $$$"""
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>AiroSharePlay · {{{WebUtility.HtmlEncode(st.DeviceName)}}}</title>
<style>
  :root{color-scheme:dark light;--bg:#0e1117;--card:#171c28;--sub:#1d2332;--border:#262d40;--txt:#f1f5f9;--muted:#94a3b8;--accent:#4f8bff;}
  @media(prefers-color-scheme:light){:root{--bg:#f5f7fb;--card:#fff;--sub:#f8fafc;--border:#e2e8f0;--txt:#0f172a;--muted:#475569;--accent:#2563eb;}}
  body{margin:0;padding:16px;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',sans-serif;background:var(--bg);color:var(--txt);}
  .wrap{max-width:640px;margin:0 auto;display:grid;gap:14px;}
  .card{background:var(--card);border:1px solid var(--border);border-radius:14px;padding:16px;}
  h1,h2{margin:0 0 8px;font-size:18px;} h2{font-size:15px;}
  p,li{color:var(--muted);font-size:13.5px;line-height:1.5;margin:4px 0;}
  textarea,input[type=file]{width:100%;box-sizing:border-box;border-radius:10px;border:1px solid var(--border);padding:10px;background:var(--bg);color:var(--txt);font:inherit;}
  .row{display:flex;gap:8px;flex-wrap:wrap;margin-top:10px;}
  .btn{border:1px solid var(--border);border-radius:10px;padding:10px 14px;background:transparent;color:var(--txt);font-weight:600;text-decoration:none;cursor:pointer;font-size:13.5px;display:inline-block;}
  .btn.primary{background:var(--accent);border-color:var(--accent);color:#fff;}
  code{word-break:break-all;font-size:12px;background:var(--bg);padding:6px 10px;border-radius:8px;display:block;margin:8px 0;border:1px solid var(--border);}
  .step{background:var(--sub);border:1px solid var(--border);border-radius:10px;padding:12px;margin-top:10px;}
  .step b{color:var(--txt);}
  .item{padding:10px 0;border-top:1px solid var(--border);}
  .item:first-child{border-top:none;padding-top:0;}
  .meta{font-size:12px;color:var(--muted);margin-bottom:4px;}
  .toast{font-size:13px;color:var(--accent);margin-top:8px;min-height:18px;}
  details{margin-top:12px;}
  summary{cursor:pointer;font-size:13px;color:var(--muted);font-weight:600;}
</style>
</head>
<body>
<div class="wrap">
  <div class="card">
    <h1>AiroSharePlay Wi-Fi Clipboard</h1>
    <p>Connected to <b>{{{WebUtility.HtmlEncode(st.DeviceName)}}}</b> on Wi-Fi (<code>{{{WebUtility.HtmlEncode(st.MdnsHost)}}}.local:{{{st.Port}}}</code>)</p>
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
    <h2>1-Minute iPhone Shortcuts Setup</h2>
    <p>Install these 2 Apple-signed shortcuts once to share links, Messages text, screenshots, or files between iPhone and <b>{{{WebUtility.HtmlEncode(st.DeviceName)}}}</b>.</p>

    <div class="step">
      <b>Step 1 — Copy Your PC Address</b>
      <p>Your shortcuts use this permanent Wi-Fi address so they keep working even if your router changes IPs:</p>
      <code id="ep">{{{WebUtility.HtmlEncode(clipUrl)}}}</code>
      <div class="row">
        <button class="btn primary" onclick="copyEndpoint()">Copy My PC URL</button>
      </div>
      <div id="setup-msg" class="toast"></div>
    </div>

    <div class="step">
      <b>Step 2 — Install Both Pre-Built Shortcuts</b>
      <p>Tap each button below → allow download → tap it in Safari Downloads (↓) → tap <b>Add Shortcut</b>. Paste your copied PC URL if asked once on setup.</p>
      <div class="row">
        {{{bundledBtns}}}
        {{{sendScHtml}}}
        {{{copyScHtml}}}
      </div>
    </div>

    <div class="step">
      <b>Step 3 — Everyday Usage (Zero App Opening)</b>
      <ul>
        <li><b>iPhone → PC:</b> Copy a link, text, SMS bubble, or screenshot → run <b>Send to PC</b>. First run asks <i>"Allow Local Network?"</i> → tap <b>Always Allow</b>.</li>
        <li><b>PC → iPhone:</b> Press <b>Ctrl+C</b> on Windows → run <b>Copy from PC</b> on iPhone → paste anywhere.</li>
        <li><b>1-Tap Pro Tip:</b> Bind <b>Send to PC</b> in iPhone <i>Settings → Accessibility → Touch → Back Tap → Double Tap</i>.</li>
      </ul>
    </div>

    <details>
      <summary>Prefer building shortcuts manually? View action blocks</summary>
      <ol>
        <li><b>Send to PC</b>: <i>URL</i> (your PC URL above) → <i>Get Clipboard</i> → <i>Get Type</i> → <i>If Type is URL</i> put <i>Text([Clipboard])</i> + <i>Set Variable ClipPayload</i> else <i>Set Variable ClipPayload = [Clipboard]</i> → <i>Get Contents of URL</i> (Method: <b>POST</b>, Request Body: <b>File</b> = <i>ClipPayload</i>) → <i>Show Notification</i>.</li>
        <li><b>Copy from PC</b>: <i>URL</i> (paste above) → <i>Get Contents of URL</i> (Method: <b>GET</b>) → <i>Set Clipboard</i>.</li>
      </ol>
    </details>
  </div>

  <div class="card">
    <h2>Recent 5 Items</h2>
    <div id="hist"><p>Loading...</p></div>
  </div>
</div>
<script>
const TOK = {{{tokJs}}};
const EP = {{{hostUrlJs}}};
const Q = TOK ? '?t='+encodeURIComponent(TOK) : '';
const esc = s => String(s || '').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/"/g,'&quot;');
const msg = s => document.getElementById('status').textContent = s;
async function copyEndpoint(){
  const box = document.getElementById('setup-msg');
  try { await navigator.clipboard.writeText(EP); box.textContent = 'PC URL copied — now tap Step 2 below to install.'; }
  catch { box.textContent = 'Tap & hold the URL above to Copy, then tap Step 2.'; }
}
async function sendText(){
  const v = document.getElementById('txt').value;
  if(!v.trim()) return msg('Enter text or a link first.');
  const r = await fetch('/clip'+Q, {method:'POST', headers:{'Content-Type':'text/plain; charset=utf-8'}, body:v});
  msg(await r.text()); loadHist();
}
async function sendFile(f){
  if(!f) return;
  const fd = new FormData(); fd.append('file', f, f.name);
  const r = await fetch('/clip'+Q, {method:'POST', body:fd});
  msg(await r.text()); loadHist();
}
async function copyFromPc(){
  const r = await fetch('/clip'+Q);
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
  const r = await fetch('/api/state'+Q);
  const d = await r.json();
  const box = document.getElementById('hist');
  if(!d.history.length){ box.innerHTML = '<p>No clipboard items yet.</p>'; return; }
  box.innerHTML = d.history.map(it => {
    const t = esc(it.title);
    const val = it.isLink ? `<a href="${esc(it.text)}" target="_blank" rel="noopener">${t}</a>` : (it.isImage || it.isFile ? `<a href="/api/item/${encodeURIComponent(it.id)}${Q}" target="_blank">${t}</a>` : t);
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
