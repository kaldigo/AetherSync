namespace LightlessSync.FileCache;

/// <summary>
/// Keeps leased files from being automatically evicted. Explicit storage clear and
/// invalid-file removal may ignore leases. If eviction has already started for a hash,
/// acquiring a lease waits for it to finish.
/// </summary>
public sealed class CacheLeaseRegistry
{
    private sealed class HashState
    {
        public int LeaseCount;
        public TaskCompletionSource? EvictionCompletion;
    }

    internal sealed class CacheLease : IDisposable, IAsyncDisposable
    {
        private CacheLeaseRegistry? _owner;
        private readonly string[] _hashes;

        internal CacheLease(CacheLeaseRegistry owner, string[] hashes)
        {
            _owner = owner;
            _hashes = hashes;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.Release(_hashes);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class CacheEvictionReservation : IDisposable
    {
        private CacheLeaseRegistry? _owner;
        private readonly string _hash;
        private readonly TaskCompletionSource _completion;

        internal CacheEvictionReservation(
            CacheLeaseRegistry owner,
            string hash,
            TaskCompletionSource completion)
        {
            _owner = owner;
            _hash = hash;
            _completion = completion;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.CompleteEviction(_hash, _completion);
        }
    }

    /// <summary>
    /// Tracks which files can be deleted during one cache cleanup.
    /// Decide once per hash: a file skipped because it was in use stays skipped
    /// for the rest of this cleanup.
    /// </summary>
    internal sealed class CacheEvictionBatch : IDisposable
    {
        private readonly CacheLeaseRegistry _owner;
        private readonly bool _ignoreLeases;
        private readonly Dictionary<string, CacheEvictionReservation?> _reservations = new(StringComparer.Ordinal);
        private readonly HashSet<string> _skippedHashes = new(StringComparer.Ordinal);
        private bool _disposed;

        internal CacheEvictionBatch(CacheLeaseRegistry owner, bool ignoreLeases)
        {
            _owner = owner;
            _ignoreLeases = ignoreLeases;
        }

        internal IReadOnlySet<string> SkippedHashes => _skippedHashes;

        internal bool TryReserve(string? hash)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!FileCacheKey.TryNormalizeHash(hash, out var normalizedHash))
            {
                // Files without a hash cannot have a cache lease.
                return true;
            }

            if (_reservations.TryGetValue(normalizedHash, out var existing))
            {
                return existing is not null;
            }

            var reservation = _owner.TryBeginEviction(normalizedHash, _ignoreLeases);
            _reservations.Add(normalizedHash, reservation);
            if (reservation is null)
            {
                _skippedHashes.Add(normalizedHash);
                return false;
            }

            return true;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var reservation in _reservations.Values)
            {
                reservation?.Dispose();
            }

            _reservations.Clear();
        }
    }

    private readonly Lock _sync = new();
    private readonly Dictionary<string, HashState> _states = new(StringComparer.Ordinal);

    internal async Task<CacheLease> AcquireAsync(
        IEnumerable<string> hashes,
        CancellationToken cancellationToken = default)
    {
        var normalizedHashes = NormalizeHashes(hashes);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task[] blockers;
            lock (_sync)
            {
                HashSet<Task>? pendingEvictions = null;
                foreach (var hash in normalizedHashes)
                {
                    if (_states.TryGetValue(hash, out var state)
                        && state.EvictionCompletion is { } completion)
                    {
                        (pendingEvictions ??= []).Add(completion.Task);
                    }
                }

                blockers = pendingEvictions is null ? [] : [.. pendingEvictions];

                if (blockers.Length == 0)
                {
                    foreach (var hash in normalizedHashes)
                    {
                        if (!_states.TryGetValue(hash, out var state))
                        {
                            state = new HashState();
                            _states.Add(hash, state);
                        }

                        state.LeaseCount++;
                    }

                    return new CacheLease(this, normalizedHashes);
                }
            }

            await Task.WhenAll(blockers).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Leases all requested hashes together. If any is being evicted, returns
    /// <see langword="null"/> without changing any lease counts.
    /// </summary>
    internal CacheLease? TryAcquire(IEnumerable<string> hashes)
    {
        var normalizedHashes = NormalizeHashes(hashes);

        lock (_sync)
        {
            foreach (var hash in normalizedHashes)
            {
                if (_states.TryGetValue(hash, out var state)
                    && state.EvictionCompletion is not null)
                {
                    return null;
                }
            }

            foreach (var hash in normalizedHashes)
            {
                if (!_states.TryGetValue(hash, out var state))
                {
                    state = new HashState();
                    _states.Add(hash, state);
                }

                state.LeaseCount++;
            }

            return new CacheLease(this, normalizedHashes);
        }
    }

    internal CacheEvictionReservation? TryBeginEviction(string hash, bool ignoreLeases = false)
    {
        if (!FileCacheKey.TryNormalizeHash(hash, out var normalizedHash))
        {
            return null;
        }

        lock (_sync)
        {
            if (!_states.TryGetValue(normalizedHash, out var state))
            {
                state = new HashState();
                _states.Add(normalizedHash, state);
            }

            if ((!ignoreLeases && state.LeaseCount != 0) || state.EvictionCompletion is not null)
            {
                return null;
            }

            var completion = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            state.EvictionCompletion = completion;
            return new CacheEvictionReservation(this, normalizedHash, completion);
        }
    }

    internal CacheEvictionBatch BeginEvictionBatch(bool ignoreLeases = false)
        => new(this, ignoreLeases);

    internal IReadOnlySet<string> GetLeasedHashesSnapshot()
    {
        lock (_sync)
        {
            return _states
                .Where(static pair => pair.Value.LeaseCount > 0)
                .Select(static pair => pair.Key)
                .ToHashSet(StringComparer.Ordinal);
        }
    }

    private static string[] NormalizeHashes(IEnumerable<string> hashes)
    {
        HashSet<string> normalized = new(StringComparer.Ordinal);
        foreach (var hash in hashes)
        {
            if (!FileCacheKey.TryNormalizeHash(hash, out var normalizedHash))
            {
                throw new ArgumentException("Cache leases require 40- or 64-character hexadecimal hashes.", nameof(hashes));
            }

            normalized.Add(normalizedHash);
        }

        string[] hashesArray = [.. normalized];
        Array.Sort(hashesArray, StringComparer.Ordinal);
        return hashesArray;
    }

    private void Release(string[] hashes)
    {
        lock (_sync)
        {
            foreach (var hash in hashes)
            {
                var state = _states[hash];
                state.LeaseCount--;
                if (state.LeaseCount == 0 && state.EvictionCompletion is null)
                {
                    _states.Remove(hash);
                }
            }
        }
    }

    private void CompleteEviction(string hash, TaskCompletionSource completion)
    {
        lock (_sync)
        {
            var current = _states[hash];
            current.EvictionCompletion = null;
            if (current.LeaseCount == 0)
            {
                _states.Remove(hash);
            }
        }

        completion.SetResult();
    }
}
