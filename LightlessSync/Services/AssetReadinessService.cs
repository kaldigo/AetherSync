using System.Collections.Concurrent;
using LightlessSync.FileCache;

namespace LightlessSync.Services;

public sealed class AssetReadinessService : IAssetMutationLeaseCoordinator
{
    private sealed class ReadinessState
    {
        public int RefCount = 1;
        public readonly TaskCompletionSource<bool> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class MutationState
    {
        public int RefCount;
        public readonly SemaphoreSlim Semaphore = new(1, 1);
    }

    private sealed class MutationLease : IAsyncDisposable, IDisposable
    {
        private readonly AssetReadinessService _owner;
        private readonly string _key;
        private readonly MutationState _state;
        private int _disposed;

        public MutationLease(AssetReadinessService owner, string key, MutationState state)
        {
            _owner = owner;
            _key = key;
            _state = state;
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _owner.ReleaseMutationLease(_key, _state);
        }
    }

    private readonly ConcurrentDictionary<string, ReadinessState> _inFlight =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MutationState> _mutations =
        new(StringComparer.OrdinalIgnoreCase);

    public void MarkInFlight(string hash, string extension)
    {
        if (!TryBuildKey(hash, extension, out var key))
        {
            return;
        }

        _inFlight.AddOrUpdate(
            key,
            _ => new ReadinessState(),
            (_, state) =>
            {
                Interlocked.Increment(ref state.RefCount);
                return state;
            });
    }

    public void MarkReady(string hash, string extension, bool success)
    {
        if (!TryBuildKey(hash, extension, out var key))
        {
            return;
        }

        if (!_inFlight.TryGetValue(key, out var state))
        {
            return;
        }

        if (Interlocked.Decrement(ref state.RefCount) > 0)
        {
            return;
        }

        if (_inFlight.TryRemove(new KeyValuePair<string, ReadinessState>(key, state)))
        {
            state.Completion.TrySetResult(success);
        }
    }

    public bool IsInFlight(string hash, string extension)
        => TryBuildKey(hash, extension, out var key) && _inFlight.ContainsKey(key);

    public Task<bool> WaitForReadyAsync(string hash, string extension, CancellationToken token)
    {
        if (!TryBuildKey(hash, extension, out var key))
        {
            return Task.FromResult(true);
        }

        if (!_inFlight.TryGetValue(key, out var state))
        {
            return Task.FromResult(true);
        }

        return WaitForStateAsync(state.Completion.Task, token);
    }

    public async ValueTask<IAsyncDisposable?> AcquireMutationLeaseAsync(string hash, string extension, CancellationToken token)
    {
        if (!TryBuildKey(hash, extension, out var key))
        {
            return null;
        }

        var state = _mutations.GetOrAdd(key, _ => new MutationState());
        Interlocked.Increment(ref state.RefCount);

        try
        {
            await state.Semaphore.WaitAsync(token).ConfigureAwait(false);
            return new MutationLease(this, key, state);
        }
        catch
        {
            ReleaseMutationReference(key, state);
            throw;
        }
    }

    private static async Task<bool> WaitForStateAsync(Task<bool> completion, CancellationToken token)
        => await completion.WaitAsync(token).ConfigureAwait(false);

    private void ReleaseMutationLease(string key, MutationState state)
    {
        state.Semaphore.Release();
        ReleaseMutationReference(key, state);
    }

    private void ReleaseMutationReference(string key, MutationState state)
    {
        if (Interlocked.Decrement(ref state.RefCount) != 0)
        {
            return;
        }

        _mutations.TryRemove(new KeyValuePair<string, MutationState>(key, state));
    }

    private static bool TryBuildKey(string hash, string extension, out string key)
    {
        key = string.Empty;
        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        var normalizedExtension = extension.TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalizedExtension))
        {
            return false;
        }

        key = $"{hash}|{normalizedExtension}";
        return true;
    }
}
