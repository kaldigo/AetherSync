using LightlessSync.API.Data;
using LightlessSync.PlayerData.Integrations;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> buffers inbound pair updates until the pair exists locally </summary>
internal sealed class PendingInboundUpdateBuffer
{
    private readonly ILogger _logger;
    private readonly CharacterSyncAlgebra _syncAlgebra;
    private readonly InboundDesiredStateReducer _reducer;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private DateTimeOffset _nextPruneAt = DateTimeOffset.MinValue;

    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PruneCheckInterval = TimeSpan.FromMinutes(1);

    private sealed class Entry(UserData user, InboundDesiredState state, DateTimeOffset lastTouchedAt)
    {
        public UserData User = user;
        public InboundDesiredState State = state;
        public DateTimeOffset LastTouchedAt = lastTouchedAt;
    }

    public PendingInboundUpdateBuffer(ILogger logger, CharacterSyncAlgebra syncAlgebra, TimeProvider? time = null)
    {
        _logger = logger;
        _syncAlgebra = syncAlgebra;
        _reducer = new InboundDesiredStateReducer(syncAlgebra);
        _time = time ?? TimeProvider.System;
    }

    public void Buffer(PairReceivedUpdate update)
    {
        if (string.IsNullOrWhiteSpace(update.User.UID) || (!update.IsFull && update.Patch.IsEmpty))
        {
            return;
        }

        lock (_lock)
        {
            var now = _time.GetUtcNow();
            if (now >= _nextPruneAt)
            {
                PruneExpiredLocked(now);
            }

            if (!_entries.TryGetValue(update.User.UID, out var entry) || entry.LastTouchedAt < now - DefaultTtl)
            {
                entry = new Entry(update.User, _reducer.Clear(), now);
                _entries[update.User.UID] = entry;
            }

            entry.User = update.User;
            entry.LastTouchedAt = now;
            entry.State = update.IsFull
                ? _reducer.Replace(entry.State, update.Baseline!).State
                : _reducer.Patch(entry.State, update.Patch).State;

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Buffered inbound {type} for unknown pair {uid}", update.IsFull ? "full state" : "patch",
                    update.User.UID);
            }
        }
    }

    public bool TryDrain(string uid, out PairReceivedUpdate update)
    {
        update = default;
        if (string.IsNullOrWhiteSpace(uid))
        {
            return false;
        }

        lock (_lock)
        {
            if (!_entries.Remove(uid, out var entry) || entry.LastTouchedAt < _time.GetUtcNow() - DefaultTtl)
            {
                return false;
            }

            if (entry.State.HasBaseline)
            {
                update = PairReceivedUpdate.Replace(entry.User,
                    _syncAlgebra.ApplyPatch(CharacterSyncAlgebra.Empty, entry.State.Authority).Snapshot);
                return true;
            }

            if (!entry.State.PendingBeforeBaseline.IsEmpty)
            {
                update = PairReceivedUpdate.ApplyPatch(entry.User, entry.State.PendingBeforeBaseline);
                return true;
            }

            return false;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            _nextPruneAt = DateTimeOffset.MinValue;
        }
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        _nextPruneAt = now + PruneCheckInterval;
        if (_entries.Count == 0)
        {
            return;
        }

        var cutoff = now - DefaultTtl;
        List<string>? expiredUids = null;
        foreach (var (uid, entry) in _entries)
        {
            if (entry.LastTouchedAt < cutoff)
            {
                expiredUids ??= [];
                expiredUids.Add(uid);
            }
        }

        if (expiredUids is null)
        {
            return;
        }

        foreach (var uid in expiredUids)
        {
            _entries.Remove(uid);
        }
    }
}
