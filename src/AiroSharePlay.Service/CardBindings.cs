// SPDX-License-Identifier: GPL-2.0-only
namespace NekoDrop.Service;

/// <summary>Windows can still be binding a driver after the caller's wait expires.</summary>
sealed class CardBindings
{
    readonly Dictionary<string, (string Inf, Task Work)> _pending = new(StringComparer.OrdinalIgnoreCase);

    public Task? Pending(string hardwareId)
    {
        lock (_pending)
            return _pending.TryGetValue(hardwareId, out var pending) && !pending.Work.IsCompleted ? pending.Work : null;
    }

    public void Run(string hardwareId, string inf, TimeSpan timeout, Action bind)
    {
        Task work;
        lock (_pending)
        {
            if (_pending.TryGetValue(hardwareId, out var pending) && !pending.Work.IsCompleted)
            {
                if (!pending.Inf.Equals(inf, StringComparison.OrdinalIgnoreCase))
                    throw new CardBindException($"Windows is still binding {Path.GetFileName(pending.Inf)}; " +
                                                $"try {Path.GetFileName(inf)} again after it finishes", new TimeoutException());
                work = pending.Work;
            }
            else
            {
                work = Task.Run(bind);
                _pending[hardwareId] = (inf, work);
            }
        }
        if (Task.WaitAny([work], timeout) >= 0) work.GetAwaiter().GetResult();
    }
}
