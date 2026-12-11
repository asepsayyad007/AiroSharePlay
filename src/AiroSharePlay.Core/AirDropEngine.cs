using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json.Nodes;

namespace AiroSharePlay.Core;

public sealed class AirDropEngine : IDisposable
{
    Process? _process;
    readonly object _stdinLock = new();
    volatile bool _retiring;

    public event Action<Process, JsonObject>? Event;
    public event Action<string>? Log;

    public bool Running => !_retiring && _process is { HasExited: false };
    public bool IsCurrent(Process source) => !_retiring && ReferenceEquals(source, _process);

    public async Task StartAsync(AppSettings s)
    {
        var python = RuntimeLocator.FindPython() ?? throw new FileNotFoundException("python.exe not found");
        var script = RuntimeLocator.FindAirDropEngine() ?? throw new FileNotFoundException("airdrop/engine.py not found");
        Directory.CreateDirectory(s.SaveFolder);

        var psi = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(script)!,
        };
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("--name");
        psi.ArgumentList.Add(s.DeviceName);
        psi.ArgumentList.Add("--outdir");
        psi.ArgumentList.Add(s.SaveFolder);
        if (s.AirDropAutoAccept) psi.ArgumentList.Add("--take-all");

        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["NEKODROP_SERVICE_ID"] = s.ServiceId;
        psi.Environment["NEKODROP_PRESERVE_TIMESTAMPS"] = s.PreserveTimestamps ? "1" : "0";
        var pydeps = RuntimeLocator.FindPyDeps(script);
        var pyPaths = new[] { Path.GetDirectoryName(script), pydeps }.Where(p => !string.IsNullOrEmpty(p));
        psi.Environment["PYTHONPATH"] = string.Join(";", pyPaths);
        if (RuntimeLocator.FindAppleIdentityDir() is { } idDir)
        {
            psi.Environment["NEKODROP_IDENTITY"] = idDir;
            psi.Environment["NEKODROP_RECEIVE"] = "everyone";
        }

        var proc = await Task.Run(() => Process.Start(psi) ?? throw new InvalidOperationException("Failed to start AirDrop engine"));
        _process = proc;
        _retiring = false;
        proc.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            try
            {
                if (JsonNode.Parse(e.Data) is JsonObject o) Event?.Invoke(proc, o);
            }
            catch (System.Text.Json.JsonException)
            {
                Log?.Invoke(e.Data);
            }
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) Log?.Invoke(e.Data);
        };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
    }

    public static int GetAwdlInterfaceIndex()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                if (ni.Name == "awdl0" && ni.OperationalStatus == OperationalStatus.Up)
                    return ni.GetIPProperties().GetIPv6Properties().Index;
        }
        catch (Exception) { }
        return -1;
    }

    bool Send(JsonObject command)
    {
        var proc = _process;
        if (!Running || proc is null) return false;
        try
        {
            var line = command.ToJsonString();
            lock (_stdinLock)
            {
                if (!Running) return false;
                proc.StandardInput.WriteLine(line);
                proc.StandardInput.Flush();
            }
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException)
        {
            return false;
        }
    }

    public void Look(bool on) => Send(new JsonObject { ["do"] = "look", ["on"] = on });
    public bool Answer(string id, bool accept) => Send(new JsonObject { ["do"] = "answer", ["id"] = id, ["accept"] = accept });
    public void Cancel(string id) => Send(new JsonObject { ["do"] = "cancel", ["id"] = id });

    public bool SendFiles(string id, string peer, IEnumerable<string> files)
    {
        var arr = new JsonArray();
        foreach (var f in files) arr.Add(f);
        return Send(new JsonObject { ["do"] = "send", ["id"] = id, ["peer"] = peer, ["files"] = arr });
    }

    public bool SendUrls(string id, string peer, IEnumerable<string> urls)
    {
        var arr = new JsonArray();
        foreach (var u in urls) arr.Add(u);
        return Send(new JsonObject { ["do"] = "send", ["id"] = id, ["peer"] = peer, ["urls"] = arr });
    }

    public void Apply(AppSettings s) => Send(new JsonObject
    {
        ["do"] = "set",
        ["name"] = s.DeviceName,
        ["folder"] = s.SaveFolder,
        ["ask"] = !s.AirDropAutoAccept,
        ["preserveTimestamps"] = s.PreserveTimestamps,
    });

    public async Task<bool> StopAsync()
    {
        if (_process is not { } proc) return false;
        _retiring = true;
        await Task.Run(() =>
        {
            if (proc.HasExited) return;
            try { proc.StandardInput.WriteLine("""{"do":"quit"}"""); proc.StandardInput.Flush(); } catch (Exception) { }
            if (!proc.WaitForExit(2500))
            {
                try { proc.Kill(); } catch (Exception) { }
                proc.WaitForExit(1500);
            }
        });
        proc.Dispose();
        _process = null;
        return true;
    }

    public void Dispose() => _ = StopAsync();
}
