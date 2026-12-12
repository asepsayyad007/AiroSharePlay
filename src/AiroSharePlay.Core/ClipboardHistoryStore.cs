using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiroSharePlay.Core;

public sealed class ClipboardItem
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "Text"; // Text | Link | RichText | Image | File
    public string Source { get; set; } = "iPhone"; // iPhone | PC
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string TextContent { get; set; } = "";
    public string? RtfContent { get; set; }
    public string? FileName { get; set; }
    public string ContentType { get; set; } = "text/plain; charset=utf-8";
    public string? SavedFilePath { get; set; }
    public long ByteSize { get; set; }
    public string ContentDigest { get; set; } = "";

    [JsonIgnore]
    public string DisplayTime => TimestampUtc.ToLocalTime().ToString("HH:mm:ss");

    [JsonIgnore]
    public bool IsLink => Kind == "Link" && Uri.TryCreate(TextContent, UriKind.Absolute, out _);

    [JsonIgnore]
    public bool IsImage => Kind == "Image" && !string.IsNullOrWhiteSpace(SavedFilePath) && File.Exists(SavedFilePath);

    [JsonIgnore]
    public bool IsFile => Kind == "File" && !string.IsNullOrWhiteSpace(SavedFilePath) && File.Exists(SavedFilePath);

    [JsonIgnore]
    public bool CanOpen => IsLink || IsImage || IsFile;

    [JsonIgnore]
    public string Title
    {
        get
        {
            if (Kind is "Image" or "File")
                return string.IsNullOrWhiteSpace(FileName) ? $"Clipboard {Kind}" : FileName;
            var singleLine = (TextContent ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            while (singleLine.Contains("  ", StringComparison.Ordinal))
                singleLine = singleLine.Replace("  ", " ", StringComparison.Ordinal);
            return singleLine.Length > 100 ? singleLine[..97] + "..." : singleLine;
        }
    }

    [JsonIgnore]
    public string Subtitle => $"{Source} · {Kind} · {DisplayTime} · {FormatSize(ByteSize)}";

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.0} MB",
    };
}

public sealed class ClipboardHistoryStore
{
    public const int MaxItems = 5;
    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    readonly object _gate = new();
    readonly string _storePath;
    readonly string _cacheDir;
    readonly List<ClipboardItem> _items = [];

    public ClipboardHistoryStore(string? storePath = null, string? cacheDir = null)
    {
        _storePath = storePath ?? Path.Combine(AppLogger.DataDir, "clipboard-history.json");
        _cacheDir = cacheDir ?? Path.Combine(AppLogger.DataDir, "ClipboardCache");
        Load();
    }

    public IReadOnlyList<ClipboardItem> Snapshot()
    {
        lock (_gate) return _items.ToArray();
    }

    public ClipboardItem? Latest()
    {
        lock (_gate) return _items.FirstOrDefault();
    }

    public ClipboardItem AddText(string source, string text, string? rtf = null)
    {
        var (kind, normalized) = ClassifyText(text, !string.IsNullOrWhiteSpace(rtf));
        var bytes = Encoding.UTF8.GetBytes(normalized);
        var item = new ClipboardItem
        {
            Id = NewId(),
            Kind = kind,
            Source = source,
            TimestampUtc = DateTime.UtcNow,
            TextContent = normalized,
            RtfContent = rtf,
            ContentType = string.IsNullOrWhiteSpace(rtf) ? "text/plain; charset=utf-8" : "text/rtf",
            ByteSize = bytes.Length,
            ContentDigest = ComputeDigest(bytes),
        };
        return Insert(item);
    }

    public ClipboardItem AddBinary(string source, string kind, string fileName, string contentType, byte[] data, string? outputDir = null)
    {
        var id = NewId();
        var safeName = SanitizeFileName(fileName, kind == "Image" ? "clipboard-image.png" : "clipboard-file.bin");
        var targetDir = !string.IsNullOrWhiteSpace(outputDir) ? outputDir : _cacheDir;
        Directory.CreateDirectory(targetDir);
        var targetPath = Path.Combine(targetDir, $"{id}_{safeName}");
        File.WriteAllBytes(targetPath, data);

        var item = new ClipboardItem
        {
            Id = id,
            Kind = kind,
            Source = source,
            TimestampUtc = DateTime.UtcNow,
            TextContent = safeName,
            FileName = safeName,
            ContentType = contentType,
            SavedFilePath = targetPath,
            ByteSize = data.Length,
            ContentDigest = ComputeDigest(data),
        };
        return Insert(item);
    }

    public void Clear()
    {
        lock (_gate)
        {
            foreach (var it in _items) TryDeleteCacheBlob(it);
            _items.Clear();
            SaveLocked();
        }
    }

    ClipboardItem Insert(ClipboardItem item)
    {
        lock (_gate)
        {
            if (_items.Count > 0 && _items[0].ContentDigest == item.ContentDigest && _items[0].Kind == item.Kind)
            {
                var top = _items[0];
                if (!string.IsNullOrEmpty(item.SavedFilePath) && !string.Equals(top.SavedFilePath, item.SavedFilePath, StringComparison.OrdinalIgnoreCase))
                    TryDeleteCacheBlob(top);
                _items[0] = item;
            }
            else
            {
                _items.Insert(0, item);
            }

            while (_items.Count > MaxItems)
            {
                var evicted = _items[^1];
                _items.RemoveAt(_items.Count - 1);
                TryDeleteCacheBlob(evicted);
            }
            SaveLocked();
            return item;
        }
    }

    void Load()
    {
        try
        {
            if (!File.Exists(_storePath)) return;
            var loaded = JsonSerializer.Deserialize<List<ClipboardItem>>(File.ReadAllText(_storePath), JsonOpts);
            if (loaded is null) return;
            lock (_gate)
            {
                _items.Clear();
                foreach (var it in loaded.Take(MaxItems))
                {
                    if (it.Kind is "Image" or "File" && (string.IsNullOrWhiteSpace(it.SavedFilePath) || !File.Exists(it.SavedFilePath)))
                        continue;
                    _items.Add(it);
                }
            }
        }
        catch { }
    }

    void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_storePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var tmp = _storePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_items, JsonOpts));
            File.Move(tmp, _storePath, overwrite: true);
        }
        catch { }
    }

    void TryDeleteCacheBlob(ClipboardItem item)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(item.SavedFilePath)) return;
            var cachePrefix = Path.GetFullPath(_cacheDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(item.SavedFilePath);
            if (full.StartsWith(cachePrefix, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                File.Delete(full);
        }
        catch { }
    }

    public static (string Kind, string Text) ClassifyText(string raw, bool hasRtf = false)
    {
        var text = raw ?? "";
        var trimmed = text.Trim();
        if (!trimmed.Any(char.IsWhiteSpace) &&
            Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            !string.IsNullOrWhiteSpace(uri.Host))
        {
            return ("Link", uri.AbsoluteUri);
        }
        return (hasRtf ? "RichText" : "Text", text);
    }

    public static (string Kind, string Mime, string Extension) SniffPayload(ReadOnlySpan<byte> data, string? contentType, string? fileName)
    {
        var ct = (contentType ?? "").Split(';')[0].Trim().ToLowerInvariant();
        var ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();

        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            return ("Image", "image/png", ".png");
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return ("Image", "image/jpeg", ".jpg");
        if (data.Length >= 6 && (data[..6].SequenceEqual("GIF87a"u8) || data[..6].SequenceEqual("GIF89a"u8)))
            return ("Image", "image/gif", ".gif");
        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8))
            return ("Image", "image/webp", ".webp");
        if (data.Length >= 2 && data[0] == 0x42 && data[1] == 0x4D && ct.StartsWith("image/", StringComparison.Ordinal))
            return ("Image", "image/bmp", ".bmp");
        if (data.Length >= 12 && data[4..8].SequenceEqual("ftyp"u8))
        {
            var brand = Encoding.ASCII.GetString(data.Slice(8, 4));
            if (brand is "heic" or "heix" or "hevc" or "mif1" or "msf1")
                return ("Image", "image/heic", ".heic");
        }
        if (data.Length >= 5 && data[..5].SequenceEqual("%PDF-"u8))
            return ("File", "application/pdf", ".pdf");
        if (data.Length >= 4 && data[0] == 0x50 && data[1] == 0x4B && data[2] == 0x03 && data[3] == 0x04)
            return ("File", string.IsNullOrEmpty(ct) ? "application/zip" : ct, string.IsNullOrEmpty(ext) ? ".zip" : ext);

        if (ct.StartsWith("image/", StringComparison.Ordinal))
            return ("Image", ct, string.IsNullOrEmpty(ext) ? ".png" : ext);
        if (ct is "text/rtf" or "application/rtf" or "application/rtfd" or "application/x-rtfd" ||
            IndexOfRtfStart(data) >= 0)
        {
            bool isRtfd = ct.Contains("rtfd", StringComparison.Ordinal) ||
                          (data.Length >= 4 && data[..4].SequenceEqual("rtfd"u8));
            return ("RichText", isRtfd ? "application/rtfd" : "text/rtf", isRtfd ? ".rtfd" : ".rtf");
        }

        bool hasControlBytes = false;
        int checkLen = Math.Min(data.Length, 4096);
        for (int i = 0; i < checkLen; i++)
        {
            byte b = data[i];
            if (b == 0 || (b < 0x09) || (b > 0x0D && b < 0x20))
            {
                hasControlBytes = true;
                break;
            }
        }
        if (hasControlBytes || (!string.IsNullOrEmpty(fileName) && !ct.StartsWith("text/", StringComparison.Ordinal) && ct != "application/json" && !string.IsNullOrEmpty(ext) && ext is not (".txt" or ".md" or ".csv" or ".json" or ".log")))
            return ("File", string.IsNullOrEmpty(ct) ? "application/octet-stream" : ct, string.IsNullOrEmpty(ext) ? ".bin" : ext);

        return ("Text", "text/plain; charset=utf-8", ".txt");
    }

    public static int IndexOfRtfStart(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5) return -1;
        int lead = 0;
        while (lead < data.Length && lead < 32 && data[lead] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or 0)
            lead++;
        if (lead + 5 <= data.Length && data.Slice(lead, 5).SequenceEqual("{\\rtf"u8))
            return lead;

        bool hasRtfdPrefix = lead + 4 <= data.Length && data.Slice(lead, 4).SequenceEqual("rtfd"u8);
        if (!hasRtfdPrefix)
        {
            var head = data[..Math.Min(data.Length, 64)];
            hasRtfdPrefix = head.IndexOf("TXT.rtf"u8) >= 0;
        }
        if (!hasRtfdPrefix) return -1;

        var headerWindow = data[..Math.Min(data.Length, 1024)];
        return headerWindow.IndexOf("{\\rtf"u8);
    }

    public static string SanitizeFileName(string? name, string fallback)
    {
        var baseName = Path.GetFileName((name ?? "").Trim());
        if (string.IsNullOrWhiteSpace(baseName)) return fallback;
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(baseName.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    public static string ComputeDigest(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(SHA256.HashData(data))[..16].ToLowerInvariant();

    static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
}
