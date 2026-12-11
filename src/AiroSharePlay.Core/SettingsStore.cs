using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace AiroSharePlay.Core;

public sealed class AppSettings
{
    public string DeviceName { get; set; } = Environment.MachineName;
    public string SaveFolder { get; set; } = DefaultSaveFolder();
    public string ServiceId { get; set; } = "";

    // AirDrop
    public bool AirDropEnabled { get; set; } = true;
    public bool AirDropAutoAccept { get; set; }
    public string AirDropMode { get; set; } = "concurrent"; // concurrent | ondemand | off
    public bool PreserveTimestamps { get; set; } = true;

    // AirPlay
    public bool AirPlayEnabled { get; set; } = true;
    public bool AirPlayAutoOpen { get; set; } = true;
    public bool AirPlaySound { get; set; } = true;
    public bool AirPlayMusic { get; set; } = true;
    public int AirPlayPort { get; set; } = 7000;

    // Appearance
    public string ThemeMode { get; set; } = "Dark"; // System | Dark | Light

    // Wi-Fi Clipboard & Shortcuts
    public bool ClipboardEnabled { get; set; } = true;
    public bool ClipboardAutoCopy { get; set; } = true;
    public bool ClipboardAutoOpenLinks { get; set; } = true;
    public bool ClipboardAutoCapturePc { get; set; } = true;
    public bool ClipboardRequireToken { get; set; }
    public int ClipboardPort { get; set; } = 47890;
    public string ClipboardMdnsHost { get; set; } = "";
    public string ClipboardToken { get; set; } = "";
    public string SendToPcShortcutUrl { get; set; } = "";
    public string CopyFromPcShortcutUrl { get; set; } = "";

    public static string DefaultSaveFolder()
    {
        var downloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "AiroSharePlay");
        return downloads;
    }
}

public static class SettingsStore
{
    static readonly object SaveLock = new();
    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string DefaultPath => Path.Combine(AppLogger.DataDir, "settings.json");

    public static AppSettings Load(string? path = null)
    {
        var file = path ?? DefaultPath;
        AppSettings? s = null;
        try
        {
            if (File.Exists(file))
                s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file), JsonOpts);
        }
        catch (Exception ex)
        {
            AppLogger.Write("settings", $"Load failed ({ex.Message}); using defaults");
        }
        s ??= new AppSettings();
        Normalize(s);
        return s;
    }

    public static void Normalize(AppSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.DeviceName))
            s.DeviceName = Environment.MachineName;
        if (string.IsNullOrWhiteSpace(s.SaveFolder))
            s.SaveFolder = AppSettings.DefaultSaveFolder();
        if (s.ServiceId.Length != 12)
            s.ServiceId = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        if (s.AirPlayPort is < 1024 or > 65535)
            s.AirPlayPort = 7000;
        if (s.AirDropMode is not ("concurrent" or "ondemand" or "off"))
            s.AirDropMode = "concurrent";
        if (s.ThemeMode is not ("System" or "Dark" or "Light"))
            s.ThemeMode = "Dark";
        if (s.ClipboardPort is < 1024 or > 65535)
            s.ClipboardPort = 47890;
        if (string.IsNullOrWhiteSpace(s.ClipboardToken) || s.ClipboardToken.Trim().Length < 4)
            s.ClipboardToken = GetDefaultDeterministicToken();
        else
            s.ClipboardToken = s.ClipboardToken.Trim();
        s.ClipboardMdnsHost = string.IsNullOrWhiteSpace(s.ClipboardMdnsHost)
            ? BuildDefaultMdnsLabel(s.DeviceName)
            : SanitizeMdnsLabel(s.ClipboardMdnsHost);
        s.SendToPcShortcutUrl = NormalizeOptionalHttpUrl(s.SendToPcShortcutUrl);
        s.CopyFromPcShortcutUrl = NormalizeOptionalHttpUrl(s.CopyFromPcShortcutUrl);
    }

    public static string SanitizeMdnsLabel(string? raw)
    {
        var sb = new System.Text.StringBuilder();
        bool prevDash = false;
        foreach (char ch in (raw ?? "").Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if ((ch is ' ' or '-' or '_') && sb.Length > 0 && !prevDash)
            {
                sb.Append('-');
                prevDash = true;
            }
            if (sb.Length >= 48) break;
        }
        var res = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(res) ? "airoshareplay" : res;
    }

    public static string BuildDefaultMdnsLabel(string? deviceName)
    {
        var baseLabel = SanitizeMdnsLabel(deviceName);
        if (baseLabel.Length > 42) baseLabel = baseLabel[..42].TrimEnd('-');
        return baseLabel.EndsWith("-airo", StringComparison.Ordinal) ? baseLabel : $"{baseLabel}-airo";
    }

    public static string GetDefaultDeterministicToken()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            if (key?.GetValue("MachineGuid") is string guid && !string.IsNullOrWhiteSpace(guid))
            {
                var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("AiroSharePlayClip:" + guid.Trim()));
                return Convert.ToHexString(hash)[..16].ToLowerInvariant();
            }
        }
        catch { }
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("AiroSharePlayClip:" + Environment.MachineName)))[..16].ToLowerInvariant();
    }

    public static string NormalizeOptionalHttpUrl(string? raw)
    {
        var t = (raw ?? "").Trim();
        if (string.IsNullOrEmpty(t)) return "";
        return Uri.TryCreate(t, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.AbsoluteUri
            : "";
    }

    public static void Save(AppSettings s, string? path = null)
    {
        Normalize(s);
        var file = path ?? DefaultPath;
        var dir = Path.GetDirectoryName(file)!;
        var json = JsonSerializer.Serialize(s, JsonOpts);
        lock (SaveLock)
        {
            Directory.CreateDirectory(dir);
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, file, overwrite: true);
        }
    }
}
