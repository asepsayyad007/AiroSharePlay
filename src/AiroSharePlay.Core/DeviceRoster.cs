using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace AiroSharePlay.Core;

public sealed class PeerDevice : INotifyPropertyChanged
{
    string _name = "";
    string _model = "";
    string _status = "Ready";
    bool _stale;
    bool _busy;
    double _progress;

    public required string Id { get; init; }
    public string Protocol { get; set; } = "airdrop";

    public string Name
    {
        get => _name;
        set { if (_name != value) { _name = value; Notify(); } }
    }

    public string Model
    {
        get => _model;
        set { if (_model != value) { _model = value; Notify(); Notify(nameof(Subtitle)); } }
    }

    public string Status
    {
        get => _status;
        set { if (_status != value) { _status = value; Notify(); } }
    }

    public bool Stale
    {
        get => _stale;
        set { if (_stale != value) { _stale = value; Notify(); } }
    }

    public bool Busy
    {
        get => _busy;
        set { if (_busy != value) { _busy = value; Notify(); } }
    }

    public double Progress
    {
        get => _progress;
        set { if (Math.Abs(_progress - value) > 0.001) { _progress = value; Notify(); } }
    }

    public DateTime StaleSince { get; private set; }
    public DateTime StatusHoldUntilUtc { get; private set; }
    public string Subtitle => string.IsNullOrWhiteSpace(Model) ? "Apple AirDrop" : Model;

    public void SetStickyStatus(string status, TimeSpan holdDuration)
    {
        StatusHoldUntilUtc = DateTime.UtcNow + holdDuration;
        Status = status;
    }

    internal void ResetExpiredStickyStatus(DateTime nowUtc)
    {
        if (!Busy && StatusHoldUntilUtc > DateTime.MinValue && nowUtc >= StatusHoldUntilUtc)
        {
            StatusHoldUntilUtc = DateTime.MinValue;
            Status = "Click or drop files to send";
        }
    }

    public void MarkStale()
    {
        if (!Stale) StaleSince = DateTime.UtcNow;
        Stale = true;
    }

    public void ClearStale() => Stale = false;

    public event PropertyChangedEventHandler? PropertyChanged;
    void Notify([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public sealed class TransferOffer : INotifyPropertyChanged
{
    string _status = "Waiting for confirmation";
    double _progress;
    bool _isActive = true;
    bool _isPendingDecision = true;
    bool _isCompleted;
    string _savedFolder = "";

    public required string Id { get; init; }
    public required string Sender { get; init; }
    public required string Summary { get; init; }

    public string Status
    {
        get => _status;
        set { if (_status != value) { _status = value; Notify(); } }
    }

    public double Progress
    {
        get => _progress;
        set { if (Math.Abs(_progress - value) > 0.001) { _progress = value; Notify(); } }
    }

    public bool IsPendingDecision
    {
        get => _isPendingDecision;
        set { if (_isPendingDecision != value) { _isPendingDecision = value; Notify(); } }
    }

    public bool IsActive
    {
        get => _isActive;
        set { if (_isActive != value) { _isActive = value; Notify(); } }
    }

    public bool IsCompleted
    {
        get => _isCompleted;
        set { if (_isCompleted != value) { _isCompleted = value; Notify(); } }
    }

    public string SavedFolder
    {
        get => _savedFolder;
        set { if (_savedFolder != value) { _savedFolder = value; Notify(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void Notify([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public static class PeerRosterLogic
{
    public static PeerDevice Upsert(IList<PeerDevice> list, string id, string name, string model)
    {
        var existing = list.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));
        if (existing is null)
        {
            existing = new PeerDevice { Id = id };
            list.Add(existing);
        }
        existing.Name = string.IsNullOrWhiteSpace(name) ? "Apple Device" : name;
        existing.Model = model;
        existing.ClearStale();
        if (!existing.Busy && DateTime.UtcNow >= existing.StatusHoldUntilUtc)
            existing.Status = "Click or drop files to send";
        return existing;
    }

    public static void SweepStale(IList<PeerDevice> list, TimeSpan maxAge)
    {
        var now = DateTime.UtcNow;
        var cutoff = now - maxAge;
        foreach (var item in list.Where(p => p.Stale && !p.Busy && p.StaleSince < cutoff).ToList())
            list.Remove(item);
        foreach (var item in list)
            item.ResetExpiredStickyStatus(now);
    }
}

public static class AirDropTransferHelper
{
    public static double? ComputeProgressPercent(long? done, long? total, double? explicitPercent)
    {
        if (explicitPercent.HasValue) return Math.Clamp(explicitPercent.Value, 0, 100);
        if (done.HasValue && total is > 0) return Math.Clamp(done.Value * 100.0 / total.Value, 0, 100);
        return null;
    }

    public static (bool CanRetry, string Title, string Message) DescribeSendFailure(
        string state, string reason, string peerName, string? detail = null)
    {
        var who = string.IsNullOrWhiteSpace(peerName) ? "Mobile user" : peerName;
        if (state is "declined" or "refused")
        {
            return (true, "Transfer Declined",
                $"{who} declined the file transfer.\n\nDo you want to retry?");
        }
        if (state == "failed")
        {
            var why = reason switch
            {
                "no_answer" => $"{who} did not respond in time.",
                "gone" or "unreachable" => $"{who} is no longer reachable over AirDrop.",
                "stalled" => $"The transfer to {who} timed out.",
                _ => $"Transfer to {who} failed{(string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}")}."
            };
            return (true, "Transfer Not Completed", $"{why}\n\nDo you want to retry?");
        }
        return (false, "", "");
    }

    public static (string Title, string Body) FormatIncomingNotification(
        string sender, string summary, long? totalBytes, bool autoAccept)
    {
        var who = string.IsNullOrWhiteSpace(sender) ? "Apple Device" : sender;
        var item = string.IsNullOrWhiteSpace(summary) ? "incoming file(s)" : summary;
        var sizePart = totalBytes is > 0 ? $" ({FormatByteSize(totalBytes.Value)})" : "";
        var action = autoAccept
            ? "Auto-accepting into your save folder."
            : "Click to open AiroSharePlay and Accept or Decline.";
        return ($"Incoming AirDrop from {who}", $"{item}{sizePart} — {action}");
    }

    public static string SummarizeItems(IReadOnlyList<string> paths)
    {
        if (paths is null || paths.Count == 0) return "files";
        var names = paths.Select(Path.GetFileName).Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();
        if (names.Length == 0) return paths.Count == 1 ? "1 item" : $"{paths.Count} items";
        if (names.Length == 1) return names[0]!;
        if (names.Length <= 2) return $"{names[0]}, {names[1]}";
        return $"{names[0]}, {names[1]} +{names.Length - 2} more";
    }

    public static (string Title, string Body) FormatSendCompletedNotification(string peerName, IReadOnlyList<string> files)
    {
        var who = string.IsNullOrWhiteSpace(peerName) ? "Apple Device" : peerName;
        var summary = SummarizeItems(files);
        if (files is null || files.Count <= 1)
            return ($"Sent to {who}", $"{summary} was delivered via AirDrop.");
        return ($"Sent {files.Count} files to {who}", $"Delivered {summary} via AirDrop.");
    }

    public static string FormatByteSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):0.##} GB",
    };
}
