using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace AiroSharePlay.Core;

public sealed class AirPlayEngine : IDisposable
{
    readonly object _gate = new();
    Process? _process;
    string _configKey = "";

    public string? ViewerUrl { get; private set; }
    public string? ActiveDeviceName { get; private set; }
    public bool ActiveMirroring { get; private set; }
    public bool IsRunning => _process is { HasExited: false };

    public event Action<string>? Ready;
    public event Action<string, string, bool>? SessionOpened;
    public event Action<string, string, bool>? SessionUpdated;
    public event Action<int, int>? VideoResized;
    public event Action<string>? FullscreenRequested;
    public event Action? SessionEnded;
    public event Action<string>? ReceiverError;
    public event Action<string>? Log;

    static string DataDir => Path.Combine(AppLogger.DataDir, "airplay");

    public void Apply(AppSettings s)
    {
        lock (_gate)
        {
            if (!s.AirPlayEnabled)
            {
                StopLocked();
                return;
            }

            var addr = FindPrimaryLanIpv4() ?? "";
            var key = $"{addr}|{s.DeviceName}|{s.AirPlayPort}|{s.AirPlayMusic}|{s.AirPlaySound}|{s.AirPlayAutoOpen}";
            if (_process is { HasExited: false } && _configKey == key) return;

            StopLocked();

            var python = RuntimeLocator.FindPython();
            var script = RuntimeLocator.FindAirPlayBridge();
            if (python is null || script is null)
            {
                ReceiverError?.Invoke("AirPlay runtime files (python.exe or airplay-bridge.py) were not found.");
                return;
            }

            Directory.CreateDirectory(DataDir);
            var psi = new ProcessStartInfo(python)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(script)!,
            };
            foreach (var arg in new[]
            {
                "-I", "-X", "utf8", "-u", script,
                "--address", addr,
                "--name", s.DeviceName,
                "--folder", s.SaveFolder,
                "--data", DataDir,
                "--port", Math.Clamp(s.AirPlayPort, 1024, 65535).ToString(),
            })
                psi.ArgumentList.Add(arg);

            if (!s.AirPlayMusic) psi.ArgumentList.Add("--no-music");
            if (!s.AirPlaySound) psi.ArgumentList.Add("--no-mirror-sound");
            if (!s.AirPlayAutoOpen) psi.ArgumentList.Add("--no-auto-open");

            var proc = Process.Start(psi);
            if (proc is null)
            {
                ReceiverError?.Invoke("Failed to launch AirPlay receiver process.");
                return;
            }

            _process = proc;
            _configKey = key;
            proc.EnableRaisingEvents = true;

            bool readySeen = false;
            proc.OutputDataReceived += (_, e) =>
            {
                if (!ReferenceEquals(_process, proc) || string.IsNullOrWhiteSpace(e.Data)) return;
                try
                {
                    if (JsonNode.Parse(e.Data) is JsonObject o)
                    {
                        if ((string?)o["event"] == "airplay_ready") readySeen = true;
                        HandleEvent(o);
                    }
                }
                catch (System.Text.Json.JsonException) { }
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data)) Log?.Invoke(e.Data);
            };
            proc.Exited += (_, _) =>
            {
                if (ReferenceEquals(_process, proc))
                {
                    ActiveDeviceName = null;
                    if (!readySeen)
                    {
                        int code = 0;
                        try { code = proc.ExitCode; } catch { }
                        ReceiverError?.Invoke($"AirPlay bridge exited before ready (exit code {code}).");
                    }
                    SessionEnded?.Invoke();
                }
            };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }
    }

    public void EndSession()
    {
        lock (_gate)
        {
            if (_process is not { HasExited: false } proc) return;
            try
            {
                proc.StandardInput.WriteLine("""{"do":"end"}""");
                proc.StandardInput.Flush();
            }
            catch (Exception) { }
        }
    }

    void HandleEvent(JsonObject o)
    {
        switch ((string?)o["event"])
        {
            case "airplay_ready":
                ViewerUrl = (string?)o["url"];
                if (ViewerUrl is not null) Ready?.Invoke(ViewerUrl);
                break;
            case "airplay_open":
                ViewerUrl = (string?)o["url"] ?? ViewerUrl;
                ActiveDeviceName = (string?)o["name"] ?? "";
                ActiveMirroring = o["mirroring"]?.GetValue<bool>() ?? true;
                if (ViewerUrl is not null) SessionOpened?.Invoke(ViewerUrl, ActiveDeviceName, ActiveMirroring);
                break;
            case "airplay_mode":
                ViewerUrl = (string?)o["url"] ?? ViewerUrl;
                ActiveDeviceName = (string?)o["name"] ?? "";
                ActiveMirroring = o["mirroring"]?.GetValue<bool>() ?? true;
                if (ViewerUrl is not null) SessionUpdated?.Invoke(ViewerUrl, ActiveDeviceName, ActiveMirroring);
                break;
            case "airplay_resize":
                int w = o["width"]?.GetValue<int>() ?? 0;
                int h = o["height"]?.GetValue<int>() ?? 0;
                if (w > 0 && h > 0) VideoResized?.Invoke(w, h);
                break;
            case "airplay_fullscreen":
                FullscreenRequested?.Invoke((string?)o["mode"] ?? "toggle");
                break;
            case "airplay_end":
                ActiveDeviceName = null;
                SessionEnded?.Invoke();
                break;
            case "airplay_error":
                ReceiverError?.Invoke((string?)o["message"] ?? "AirPlay receiver error");
                break;
        }
    }

    void StopLocked()
    {
        if (_process is not { } proc) return;
        _process = null;
        _configKey = "";
        ViewerUrl = null;
        ActiveDeviceName = null;
        try { proc.StandardInput.WriteLine("""{"do":"quit"}"""); proc.StandardInput.Flush(); } catch (Exception) { }
        try { if (!proc.WaitForExit(1000)) proc.Kill(); } catch (Exception) { }
        proc.Dispose();
    }

    public static string? FindPrimaryLanIpv4()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                    (n.Name == "nekodrop" || n.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet) &&
                    !n.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) &&
                    !n.Description.Contains("VMware", StringComparison.OrdinalIgnoreCase) &&
                    !n.Description.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) &&
                    !n.Description.Contains("WSL", StringComparison.OrdinalIgnoreCase))
                .Select(n => (Name: n.Name, Props: n.GetIPProperties()))
                .Where(n => n.Props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork &&
                                                             !g.Address.Equals(System.Net.IPAddress.Any)))
                .OrderBy(n => n.Name == "nekodrop" ? 0 : 1)
                .SelectMany(n => n.Props.UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Where(a =>
                {
                    var b = a.Address.GetAddressBytes();
                    return b[0] > 0 && b[0] < 224 && b[0] != 127 && !(b[0] == 169 && b[1] == 254);
                })
                .Select(a => a.Address.ToString())
                .FirstOrDefault();
        }
        catch (Exception) { return null; }
    }

    public void Dispose()
    {
        lock (_gate) StopLocked();
    }
}
