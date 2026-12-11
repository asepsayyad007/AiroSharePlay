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
