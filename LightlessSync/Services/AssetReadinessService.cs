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

    private readonly Lock _readinessLock = new();
    private readonly Lock _mutationLock = new();
    private readonly Dictionary<string, ReadinessState> _inFlight =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MutationState> _mutations =
        new(StringComparer.OrdinalIgnoreCase);

    public void MarkInFlight(string hash, string extension)
    {
        if (!TryBuildKey(hash, extension, out var key))
        {
            return;
        }

        lock (_readinessLock)
        {
            if (_inFlight.TryGetValue(key, out var state))
            {
                state.RefCount++;
            }
            else
            {
                _inFlight.Add(key, new ReadinessState());
            }
        }
    }

    public void MarkReady(string hash, string extension, bool success)
    {
        if (!TryBuildKey(hash, extension, out var key))
        {
            return;
        }

        ReadinessState? completedState = null;
        lock (_readinessLock)
        {
            if (!_inFlight.TryGetValue(key, out var state))
            {
                return;
            }

            state.RefCount--;
            if (state.RefCount == 0)
            {
                _inFlight.Remove(key);
                completedState = state;
            }
        }

        completedState?.Completion.TrySetResult(success);
    }

    public bool IsInFlight(string hash, string extension)
    {
        if (!TryBuildKey(hash, extension, out var key))
        {
            return false;
        }

        lock (_readinessLock)
        {
            return _inFlight.ContainsKey(key);
        }
    }

    public Task<bool> WaitForReadyAsync(string hash, string extension, CancellationToken token)
    {
        if (!TryBuildKey(hash, extension, out var key))
        {
            return Task.FromResult(true);
        }

        Task<bool>? completion;
        lock (_readinessLock)
        {
            completion = _inFlight.TryGetValue(key, out var state)
                ? state.Completion.Task
                : null;
        }

        return completion is null
            ? Task.FromResult(true)
            : completion.WaitAsync(token);
    }

    public async ValueTask<IAsyncDisposable?> AcquireMutationLeaseAsync(string hash, string extension, CancellationToken token)
    {
        if (!TryBuildKey(hash, extension, out var key))
        {
            return null;
        }

        MutationState state;
        lock (_mutationLock)
        {
            if (_mutations.TryGetValue(key, out var existing))
            {
                state = existing;
            }
            else
            {
                state = new MutationState();
                _mutations.Add(key, state);
            }

            state.RefCount++;
        }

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

    private void ReleaseMutationLease(string key, MutationState state)
    {
        state.Semaphore.Release();
        ReleaseMutationReference(key, state);
    }

    private void ReleaseMutationReference(string key, MutationState state)
    {
        var dispose = false;
        lock (_mutationLock)
        {
            state.RefCount--;
            if (state.RefCount == 0 &&
                _mutations.TryGetValue(key, out var current) &&
                ReferenceEquals(current, state))
            {
                _mutations.Remove(key);
                dispose = true;
            }
        }

        if (dispose)
        {
            state.Semaphore.Dispose();
        }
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
