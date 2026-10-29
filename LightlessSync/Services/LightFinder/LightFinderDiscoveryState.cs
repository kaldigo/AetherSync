using LightlessSync.API.Dto.User;
using LightlessSync.Utils;
using System.Collections.Frozen;

namespace LightlessSync.Services.LightFinder;

public readonly record struct LightFinderBroadcastEntry(bool IsBroadcasting, DateTime ExpiryTime, string? GID);

internal sealed record LightFinderDiscoverySnapshot(
    FrozenDictionary<string, LightFinderBroadcastEntry> Entries, string? LocalCid)
{
    internal static readonly LightFinderDiscoverySnapshot Empty = new(
        FrozenDictionary<string, LightFinderBroadcastEntry>.Empty, null);

    internal IEnumerable<KeyValuePair<string, LightFinderBroadcastEntry>> Active(DateTime now, bool excludeLocal)
    {
        foreach (var entry in Entries)
        {
            if (IsActive(entry.Key, entry.Value, now, excludeLocal))
                yield return entry;
        }
    }

    internal int CountSyncshellGroups(HashSet<string> groups, DateTime now, bool excludeLocal)
    {
        groups.Clear();
        foreach (var (cid, entry) in Entries)
        {
            if (!string.IsNullOrEmpty(entry.GID) && IsActive(cid, entry, now, excludeLocal))
                groups.Add(entry.GID);
        }

        return groups.Count;
    }

    private bool IsActive(string cid, LightFinderBroadcastEntry entry, DateTime now, bool excludeLocal)
    {
        return entry.IsBroadcasting && entry.ExpiryTime > now
            && (!excludeLocal || !string.IsNullOrEmpty(LocalCid) && !string.Equals(cid, LocalCid, StringComparison.Ordinal));
    }

    internal bool HasSameSyncshells(LightFinderDiscoverySnapshot other)
    {
        if (!string.Equals(LocalCid, other.LocalCid, StringComparison.Ordinal))
            return false;

        return ContainsSyncshells(other) && other.ContainsSyncshells(this);
    }

    private bool ContainsSyncshells(LightFinderDiscoverySnapshot other)
    {
        foreach (var (cid, entry) in other.Entries)
        {
            if (entry.IsBroadcasting && !string.IsNullOrEmpty(entry.GID)
                && (!Entries.TryGetValue(cid, out var current) || !current.IsBroadcasting
                    || !string.Equals(current.GID, entry.GID, StringComparison.Ordinal)))
                return false;
        }

        return true;
    }
}

internal sealed class LightFinderDiscoveryState(
    Func<List<string>, CancellationToken, Task<IReadOnlyDictionary<string, BroadcastStatusInfoDto>?>> query,
    Action<Exception> onFailure,
    TimeProvider? timeProvider = null) : IDisposable
{
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan FailureRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxTtl = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan NegativeTtl = TimeSpan.FromMinutes(1);
    private const int MaxBatchSize = 30;

    private sealed class Request(TimeProvider clock) : IDisposable
    {
        internal readonly CancellationTokenSource Cancellation = new(RequestTimeout, clock);
        internal Task Completion = Task.CompletedTask;
        internal Task CancellationCompletion = Task.CompletedTask;
        public void Dispose() => Cancellation.Dispose();
    }

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, LightFinderBroadcastEntry> _entries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _nearby = new(StringComparer.Ordinal);
    private LightFinderDiscoverySnapshot _snapshot = LightFinderDiscoverySnapshot.Empty;
    private Request? _request;
    private DateTime _retryAfter;
    private string? _localCid;
    private long _generation;
    private bool _suspended;
    private bool _disposed;

    internal LightFinderDiscoverySnapshot Snapshot => Volatile.Read(ref _snapshot);
    internal long Generation => Volatile.Read(ref _generation);
    internal bool IsSuspended => Volatile.Read(ref _suspended);

    internal Task UpdateAsync(long generation, IEnumerable<string> nearby, string? localCid,
        LightFinderBroadcastSnapshot localBroadcast)
    {
        lock (_lock)
        {
            if (_disposed || _suspended || generation != _generation || !localBroadcast.Enabled)
                return Task.CompletedTask;

            var now = _clock.GetUtcNow().UtcDateTime;
            var changed = !string.Equals(_localCid, localCid, StringComparison.Ordinal);
            _localCid = localCid;
            _nearby.Clear();
            _nearby.UnionWith(nearby);
            foreach (var (cid, entry) in _entries)
            {
                if (!_nearby.Contains(cid) || entry.ExpiryTime <= now)
                    changed |= _entries.Remove(cid);
            }

            if (!string.IsNullOrEmpty(localCid) && _nearby.Contains(localCid)
                && localBroadcast is { Known: true, ExpiresAt: { } expiry } && expiry.UtcDateTime > now)
            {
                var local = new LightFinderBroadcastEntry(true, expiry.UtcDateTime, localBroadcast.ActiveGid);
                changed |= !_entries.TryGetValue(localCid, out var previous) || previous != local;
                _entries[localCid] = local;
            }

            if (changed)
                PublishSnapshot();

            if (_request is not null || now < _retryAfter)
                return _request?.Completion ?? Task.CompletedTask;

            List<string>? cids = null;
            foreach (var cid in _nearby)
            {
                if (!string.Equals(cid, localCid, StringComparison.Ordinal) && !_entries.ContainsKey(cid))
                    (cids ??= new List<string>(MaxBatchSize)).Add(cid);
                if (cids?.Count == MaxBatchSize)
                    break;
            }

            if (cids is null)
                return Task.CompletedTask;

            var request = new Request(_clock);
            _request = request;
            request.Completion = Task.Run(() => QueryAsync(request, cids));
            return request.Completion;
        }
    }

    internal void Suspend()
    {
        lock (_lock)
        {
            _suspended = true;
            ResetLocked();
        }
    }

    internal void Resume()
    {
        lock (_lock)
            _suspended = false;
    }

    internal void Reset(bool resume = false)
    {
        lock (_lock)
        {
            if (resume)
                _suspended = false;
            ResetLocked();
        }
    }

    private void ResetLocked()
    {
        ++_generation;
        var request = _request;
        _request = null;
        if (request is not null)
            request.CancellationCompletion = request.Cancellation.CancelAsync();
        _entries.Clear();
        _nearby.Clear();
        _localCid = null;
        _retryAfter = DateTime.MinValue;
        Volatile.Write(ref _snapshot, LightFinderDiscoverySnapshot.Empty);
    }

    private async Task QueryAsync(Request request, List<string> cids)
    {
        var token = request.Cancellation.Token;
        var succeeded = false;
        try
        {
            token.ThrowIfCancellationRequested();
            var results = await query(cids, token).WaitAndObserveAsync(token).ConfigureAwait(false);
            lock (_lock)
            {
                if (!ReferenceEquals(_request, request) || token.IsCancellationRequested || results is null)
                    return;

                var now = _clock.GetUtcNow().UtcDateTime;
                foreach (var cid in cids)
                {
                    if (!_nearby.Contains(cid) || string.Equals(cid, _localCid, StringComparison.Ordinal))
                        continue;

                    results.TryGetValue(cid, out var info);
                    var ttl = info switch
                    {
                        null => FailureRetryDelay,
                        { IsBroadcasting: true, TTL: { } duration } => TimeSpan.FromTicks(Math.Clamp(duration.Ticks, 0, MaxTtl.Ticks)),
                        _ => NegativeTtl,
                    };
                    _entries[cid] = new(info?.IsBroadcasting == true, now + ttl, info?.GID);
                }

                succeeded = true;
                PublishSnapshot();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (IsCurrent(request))
                onFailure(new TimeoutException("Lightfinder discovery request timed out"));
        }
        catch (Exception ex)
        {
            if (IsCurrent(request))
                onFailure(ex);
        }
        finally
        {
            Task cancellationCompletion;
            lock (_lock)
            {
                if (ReferenceEquals(_request, request))
                {
                    _request = null;
                    if (!succeeded)
                        _retryAfter = _clock.GetUtcNow().UtcDateTime + FailureRetryDelay;
                }

                cancellationCompletion = request.CancellationCompletion;
            }

            try
            {
                await cancellationCompletion.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                onFailure(ex);
            }
            finally
            {
                request.Dispose();
            }
        }
    }

    private bool IsCurrent(Request request)
    {
        lock (_lock)
            return ReferenceEquals(_request, request);
    }

    private void PublishSnapshot()
    {
        Volatile.Write(ref _snapshot, new(_entries.ToFrozenDictionary(StringComparer.Ordinal), _localCid));
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            ResetLocked();
        }
    }
}
