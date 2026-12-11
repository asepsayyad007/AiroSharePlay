// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;

namespace NekoDrop.Service;

/// <summary>Coalesces repeated BLE advertisements after AirDrop hands back the card.</summary>
internal sealed class PassiveWakeGate
{
    // The client forwards at most one advertisement per 15 seconds.
    static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(30);
    static readonly TimeSpan QuickReleaseCooldown = TimeSpan.FromSeconds(15);
    static readonly TimeSpan MaxQuietWait = TimeSpan.FromMinutes(2);
    (long StartedAt, bool Quick)? _handBack;
    long? _lastSignal;
    bool _waitingForQuiet;

    public bool Observe(long now, bool recovering)
    {
        var wasQuiet = _lastSignal is not long last || Stopwatch.GetElapsedTime(last, now) >= QuietPeriod;
        _lastSignal = now;
        if (recovering)
        {
            // Advertisements first seen during hand-back can also continue after recovery.
            _waitingForQuiet = _handBack.HasValue;
            return false;
        }
        if (_handBack is { } handBack)
        {
            var elapsed = Stopwatch.GetElapsedTime(handBack.StartedAt, now);
            if ((handBack.Quick && elapsed < QuickReleaseCooldown) ||
                (_waitingForQuiet && !wasQuiet && elapsed < MaxQuietWait)) return false;
            _handBack = null;
        }
        return true;
    }

    public void BeginHandBack(long now, bool quick)
    {
        _waitingForQuiet = _lastSignal is long last && Stopwatch.GetElapsedTime(last, now) < QuietPeriod;
        _handBack = (now, quick);
    }
}
