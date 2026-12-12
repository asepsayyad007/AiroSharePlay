using System.IO;

namespace AiroSharePlay.Core;

public static class RuntimeLocator
{
    static IEnumerable<string> BaseSearchRoots()
    {
        yield return AppContext.BaseDirectory;
        var cur = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        for (int i = 0; i < 6 && cur is not null; i++, cur = cur.Parent)
        {
            yield return cur.FullName;
            var rt = Path.Combine(cur.FullName, "runtime");
            if (Directory.Exists(rt)) yield return rt;
        }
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
            foreach (var rel in new[]
            {
                Path.Combine("engines", "airdrop", "engine.py"),
                Path.Combine("src", "engines", "airdrop", "engine.py"),
                Path.Combine("airdrop", "engine.py"),
            })
            {
                var p = Path.Combine(root, rel);
                if (File.Exists(p)) return p;
            }
        }
        return null;
    }

    public static string? FindServiceExe()
    {
        foreach (var root in BaseSearchRoots())
        {
            foreach (var rel in new[]
            {
                "AiroSharePlayService.exe",
                Path.Combine("src", "AiroSharePlay.Service", "bin", "Release", "net8.0-windows", "AiroSharePlayService.exe"),
                Path.Combine("src", "AiroSharePlay.Service", "bin", "Debug", "net8.0-windows", "AiroSharePlayService.exe"),
            })
            {
                var p = Path.Combine(root, rel);
                if (File.Exists(p)) return p;
            }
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
                var grand = parent is not null ? Directory.GetParent(parent)?.FullName : null;
                if (grand is not null) candidates.Add(Path.Combine(grand, "pydeps"));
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
        return Directory.Exists(asp) ? asp : null;
    }

    public static string? FindShortcutsDir()
    {
        foreach (var root in BaseSearchRoots())
        {
            var p = Path.Combine(root, "shortcuts");
            if (Directory.Exists(p)) return p;
        }
        return null;
    }

    public static string? FindShortcutFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        foreach (var root in BaseSearchRoots())
        {
            var p = Path.Combine(root, "shortcuts", fileName);
            if (File.Exists(p)) return p;
        }
        return null;
    }
}
