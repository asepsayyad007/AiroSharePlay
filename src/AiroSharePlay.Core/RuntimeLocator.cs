using System.IO;

namespace AiroSharePlay.Core;

public static class RuntimeLocator
{
    static string ProgramFilesNekoDrop => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "nekodrop");

    static IEnumerable<string> BaseSearchRoots()
    {
        yield return AppContext.BaseDirectory;
        var cur = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        for (int i = 0; i < 6 && cur is not null; i++, cur = cur.Parent)
            yield return cur.FullName;
        yield return ProgramFilesNekoDrop;
    }

    public static string? FindPython()
    {
        foreach (var root in BaseSearchRoots())
        {
            var bundled = Path.Combine(root, "python", "python.exe");
            if (File.Exists(bundled)) return bundled;
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            var trimmed = dir.Trim();
            if (trimmed.Length == 0) continue;
            var candidate = Path.Combine(trimmed, "python.exe");
            if (File.Exists(candidate) && !candidate.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
                return candidate;
        }
        return null;
    }

    public static string? FindAirPlayBridge()
    {
        foreach (var root in BaseSearchRoots())
        {
            foreach (var rel in new[]
            {
                Path.Combine("engines", "airplay", "airplay-bridge.py"),
                Path.Combine("src", "engines", "airplay", "airplay-bridge.py"),
                Path.Combine("airplay", "airplay-bridge.py"),
            })
            {
                var p = Path.Combine(root, rel);
                if (File.Exists(p)) return p;
            }
        }
        return null;
    }

    public static string? FindAirDropEngine()
    {
        foreach (var root in BaseSearchRoots())
        {
            var p = Path.Combine(root, "airdrop", "engine.py");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public static string? FindPyDeps(string? scriptPath = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(scriptPath))
        {
            var dir = Path.GetDirectoryName(scriptPath);
            if (dir is not null)
            {
                var parent = Directory.GetParent(dir)?.FullName;
                if (parent is not null) candidates.Add(Path.Combine(parent, "pydeps"));
            }
        }
        foreach (var root in BaseSearchRoots())
            candidates.Add(Path.Combine(root, "pydeps"));
        return candidates.FirstOrDefault(Directory.Exists);
    }

    public static string? FindAppleIdentityDir()
    {
        var asp = Path.Combine(AppLogger.DataDir, "appleid");
        if (File.Exists(Path.Combine(asp, "identity.json"))) return asp;
        var neko = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "nekodrop", "appleid");
        return Directory.Exists(neko) ? neko : null;
    }
}
