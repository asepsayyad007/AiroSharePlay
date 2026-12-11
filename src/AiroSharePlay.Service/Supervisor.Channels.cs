// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NekoDrop.Service;

public sealed partial class Supervisor
{

    // The last peer report may be waiting for an idle move. Remember it in settings
    // once the radio is on that channel or commits to moving there.
    int _moveGen, _peerChannel;
    DateTime _peerChannelSince = DateTime.UtcNow;
    // #122: an iPhone named 44 and 149 by turns, a few seconds apart. Each
    // move restarts the radio, so the PC followed it back and forth, lost the
    // peer every time and its receiver lost its address mid-start. A move
    // between 44 and 149 waits until the peer has kept naming the new channel
    // for a while, and never comes right after the radio started.
    static readonly TimeSpan PeerChannelSteady = TimeSpan.FromSeconds(15);
    static readonly TimeSpan MoveAfterStart = TimeSpan.FromSeconds(45);
    // #122 (2.4.8): the iPhone named 149 for 20 s while the PC still heard its
    // AWDL frames on 44 about once a second; the move cut a pending /Ask and
    // the iPhone was not reachable on 149 for 27 s. Its channel sequence
    // visits both, so while AWDL frames keep arriving on our channel a hop
    // waits, up to PeerChannelLong in case those frames are another device's.
    static readonly TimeSpan PeerHeardRecently = TimeSpan.FromSeconds(10);
    static readonly TimeSpan PeerChannelLong = TimeSpan.FromSeconds(120);

    // #186: an iPhone named 44 (its sequence also visits 149), the PC moved
    // there, then heard nothing on 44 for an hour while the phone was still in
    // reach: the move to 44 only comes from frames heard, so once the phone
    // left 44 nothing could bring the PC back. Every peer sequence we have seen
    // visits 149 in its social slots, so after a long silence on 44 go back to
    // 149, where the phone is still heard and can name 44 again. Only when a
    // peer here has visited 149 (remembered across restarts, so the reboot case
    // in #186 is covered), so a region without 149 never moves there.
    static readonly TimeSpan QuietPeerChannel = TimeSpan.FromMinutes(5);
    // #186 (2.5.5): after a reboot the radio started on the remembered 44 and
    // heard not one AWDL frame there for four minutes, still short of the five
    // above. A start that has heard nothing at all on 44 has no peer to keep it
    // there, so it goes back to 149 sooner.
    static readonly TimeSpan QuietAfterStart = TimeSpan.FromSeconds(90);
    void Saw149(string why)
    {
        lock (_lock)
        {
            if (_cfg.PeerVisits149) return;
            _cfg.PeerVisits149 = true;
            SaveLearnedRadioSettings(why, _cfg.Save, Say);
        }
    }

    internal static bool QuietChannelFallback(int channel, bool seen149, TimeSpan sinceAwdlHeard, TimeSpan sinceStart,
                                              TimeSpan sinceData, bool heardSinceStart = true, int pinChannel = 0)
    {
        var quiet = heardSinceStart ? QuietPeerChannel : QuietAfterStart;
        return pinChannel == 0 && channel == 44 && seen149 && sinceAwdlHeard >= quiet && sinceStart >= quiet &&
               sinceData >= TimeSpan.FromSeconds(60);
    }

    internal static Action? StageAutomaticChannelLearning(ServiceConfig config, int learnedChannel,
        (int Move, int Radio) queuedGeneration, (int Move, int Radio) currentGeneration, Action onLaunched)
    {
        if (config.PinChannel != 0 || queuedGeneration != currentGeneration) return null;
        return () =>
        {
            config.PeerChannel = learnedChannel;
            onLaunched();
        };
    }

    bool PassiveChannelFallback(int generation, int channel) =>
        State == RadioState.On && Chip.Traits.PassiveChannelFallback && _launchGen == generation &&
        _channel == channel && channel > 14 && !_channelOpen && _rxToUs == 0 && _wifi != "connected";

    bool QuietChannelFallback(DateTime now, out TimeSpan silence)
    {
        var heardSinceStart = _lastAwdlHeard > _startedAt;
        silence = now - (heardSinceStart ? _lastAwdlHeard : _startedAt);
        return State == RadioState.On && QuietChannelFallback(_channel, _cfg.PeerVisits149, silence,
            now - _startedAt, now - _lastData, heardSinceStart, _cfg.PinChannel);
    }

    internal static bool ChannelMoveReady(bool hop, TimeSpan sinceData, TimeSpan peerSteady, TimeSpan sinceStart,
                                          TimeSpan sinceAwdlHeard) =>
        sinceData > TimeSpan.FromSeconds(10) &&
        (!hop || (peerSteady >= PeerChannelSteady && sinceStart >= MoveAfterStart &&
                  (sinceAwdlHeard >= PeerHeardRecently || peerSteady >= PeerChannelLong)));

    async Task MoveWhenIdle(int channel, (int Move, int Radio) generation)
    {
        // Upstream waits 10 s without data before a move (kChannelMoveIdleUS).
        // No time limit: it gave up waiting after 120 s and moved anyway, which
        // restarted the radio in the middle of a send that was going fine on the
        // old channel (#9: 1.8 MB/s on 44, cut with TLS EOF 120 s after the
        // iPhone first named 149). One mover at a time, and none once the peer
        // names our channel again (#9's iPhone alternated 44 and 149).
        while (true)
        {
            lock (_lock)
            {
                if (!_wanted || _cfg.PinChannel != 0 || _channel == channel || generation != (_moveGen, _launchGen)) return;
                if (PeerMoveReady(DateTime.UtcNow)) break;
            }
            await Task.Delay(1000);
        }
        Relaunch(channel, prepareChannelMove: () =>
        {
            if (_channel == channel || !PeerMoveReady(DateTime.UtcNow)) return null;
            return StageAutomaticChannelLearning(_cfg, channel, generation, (_moveGen, _launchGen), () =>
            {
                SaveLearnedRadioSettings("peer-channel", _cfg.Save, Say);
                Say($"peer uses channel {channel}: moved there (country {_cfg.Country})");
            });
        });
    }

    // From channel 6 the peer move only waits for idle data. A hop between 44 and 149
    // also waits for a steady peer.
    bool PeerMoveReady(DateTime now) => ChannelMoveReady(_channel is 44 or 149, now - _lastData,
        now - _peerChannelSince, now - _startedAt, now - _lastAwdlHeard);

    bool Relaunch(int channel, Wlan.Network? requested = null, Func<Action?>? prepareChannelMove = null)
    {
        int epoch = Volatile.Read(ref _wifiEpoch);
        _launchGate.Wait();
        try
        {
            lock (_lock)
            {
                if (!_wanted || _stationRetained || _stationModeEpoch == _wifiEpoch || epoch != _wifiEpoch) return false;
                // A queued scan result must not restart the radio after a newer
                // manual selection, disconnect or stop superseded its target.
                if (requested is not null)
                {
                    if (!ReferenceEquals(requested, _net)) return false;
                    // The same network asked for again while the radio already joining or
                    // joined to it is up (a second click, the client asking twice): a restart
                    // only WFSYS-resets the card once more. #239 saw four resets in a minute,
                    // one 44 ms after "ready", before Windows lost its scan results.
                    if (_runningStation is { } same && same == requested &&
                        _wifi is not ("failed" or "idle") &&
                        State is RadioState.Starting or RadioState.On)
                    {
                        _net = same;
                        if (ReferenceEquals(_pendingManualSuccess, requested)) _pendingManualSuccess = same;
                        _wifiJoinQueued = false;
                        Say($"Wi-Fi: already joining \"{same.Ssid}\"; not restarting the radio");
                        return false;
                    }
                    // The old station can reconnect on its own while this
                    // background choice is waiting for the launch gate.
                    if (_joinOrigin == JoinOrigin.Automatic && _runningStationConnected &&
                        _runningStation is { } recovered)
                    {
                        _net = recovered;
                        _joinOrigin = _runningJoinOrigin;
                        _userChose = _runningUserChose;
                        _staSsid = recovered.Ssid;
                        _wifiJoinQueued = false;
                        return false;
                    }
                }
            }
            // MT792x (#413): LaunchLocked stops the daemons itself and needs to see whether
            // that shutdown was clean, so only the other chips stop them early here.
            if (prepareChannelMove is null && !Chip.Traits.FinishScanBeforeStop) KillDaemons();
            return LaunchLocked(channel, epoch, prepareChannelMove: prepareChannelMove);
        }
        finally
        {
            if (requested is not null)
                lock (_lock)
                    if (ReferenceEquals(requested, _net)) _wifiJoinQueued = false;
            _launchGate.Release();
        }
    }
}
