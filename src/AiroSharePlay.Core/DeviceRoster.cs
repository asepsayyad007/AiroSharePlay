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
    public string Subtitle => string.IsNullOrWhiteSpace(Model) ? "Apple AirDrop" : Model;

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
        if (!existing.Busy) existing.Status = "Click or drop files to send";
        return existing;
    }

    public static void SweepStale(IList<PeerDevice> list, TimeSpan maxAge)
    {
        var cutoff = DateTime.UtcNow - maxAge;
        foreach (var item in list.Where(p => p.Stale && !p.Busy && p.StaleSince < cutoff).ToList())
            list.Remove(item);
    }
}
