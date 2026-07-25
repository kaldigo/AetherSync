using LightlessSync.API.Data;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> buffers inbound pair updates until the pair exists locally </summary>
internal sealed class PendingInboundUpdateBuffer
{
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private DateTimeOffset _nextPruneAt = DateTimeOffset.MinValue;

    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PruneCheckInterval = TimeSpan.FromMinutes(1);
    private const int MaxUpdatesPerUser = 32;

    private sealed class Entry
    {
        public readonly List<PairReceivedUpdate> Updates = new();
        public DateTimeOffset LastTouchedAt = DateTimeOffset.UtcNow;
        public int Dropped;
    }

    public PendingInboundUpdateBuffer(ILogger logger)
    {
        _logger = logger;
    }

    public void Buffer(UserData user, PairReceivedUpdate update, string reason)
    {
        if (string.IsNullOrWhiteSpace(user.UID))
        {
            return;
        }

        lock (_lock)
        {
            var now = DateTimeOffset.UtcNow;
            if (now >= _nextPruneAt)
            {
                PruneExpiredLocked(now, DefaultTtl);
            }

            if (!_entries.TryGetValue(user.UID, out var entry))
            {
                entry = new Entry();
                _entries[user.UID] = entry;
            }

            entry.LastTouchedAt = now;
            if (update.UpdateType == PairInboundUpdateType.Full)
            {
                // a full payload supersedes any older updates we were holding for this user
                entry.Updates.Clear();
                entry.Updates.Add(update);
            }
            else
            {
                entry.Updates.Add(update);
            }

            TrimLocked(entry);

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Buffered inbound {type} for unknown pair {uid} ({reason}); pending={count} dropped={dropped}",
                    update.UpdateType,
                    user.UID,
                    reason,
                    entry.Updates.Count,
                    entry.Dropped);
            }
        }
    }

    private static void TrimLocked(Entry entry)
    {
        if (entry.Updates.Count <= MaxUpdatesPerUser)
        {
            return;
        }

        // prefer keeping the newest full update and only the deltas that followed it
        var lastFullIndex = -1;
        for (var idx = entry.Updates.Count - 1; idx >= 0; idx--)
        {
            if (entry.Updates[idx].UpdateType == PairInboundUpdateType.Full)
            {
                lastFullIndex = idx;
                break;
            }
        }

        if (lastFullIndex > 0)
        {
            entry.Dropped += lastFullIndex;
            entry.Updates.RemoveRange(0, lastFullIndex);
        }

        if (entry.Updates.Count <= MaxUpdatesPerUser)
        {
            return;
        }

        var droppedCount = entry.Updates.Count - MaxUpdatesPerUser;
        entry.Dropped += droppedCount;
        entry.Updates.RemoveRange(entry.Updates[0].UpdateType == PairInboundUpdateType.Full ? 1 : 0, droppedCount);
    }

    public bool TryDrain(string uid, out List<PairReceivedUpdate> updates)
    {
        static List<PairReceivedUpdate> CreateEmptyUpdates()
            => [];

        updates = null!;
        if (string.IsNullOrWhiteSpace(uid))
        {
            updates = CreateEmptyUpdates();
            return false;
        }

        lock (_lock)
        {
            if (!_entries.Remove(uid, out var entry) || entry.Updates.Count == 0)
            {
                updates = CreateEmptyUpdates();
                return false;
            }

            updates = entry.Updates;
            return true;
        }
    }

    public void Remove(string uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
        {
            return;
        }

        lock (_lock)
        {
            _entries.Remove(uid);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
        }
    }

    private void PruneExpiredLocked(DateTimeOffset now, TimeSpan ttl)
    {
        _nextPruneAt = now + (ttl < PruneCheckInterval ? ttl : PruneCheckInterval);
        if (_entries.Count == 0)
        {
            return;
        }

        var cutoff = now - ttl;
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
