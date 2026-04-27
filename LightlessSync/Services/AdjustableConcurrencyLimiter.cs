using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class AdjustableConcurrencyLimiter : IDisposable
{
    private readonly ILogger _logger;
    private readonly string _name;
    private readonly int _hardLimit;
    private readonly Lock _limitLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly SemaphoreSlim _semaphore;
    private int _currentLimit;
    private int _inFlight;
    private int _disposeState;

    public AdjustableConcurrencyLimiter(ILogger logger, string name, int initialLimit, int hardLimit = 64)
    {
        _logger = logger;
        _name = string.IsNullOrWhiteSpace(name) ? nameof(AdjustableConcurrencyLimiter) : name;
        _hardLimit = Math.Max(1, hardLimit);
        _currentLimit = Math.Clamp(initialLimit, 1, _hardLimit);
        _semaphore = new SemaphoreSlim(_currentLimit, _hardLimit);
    }

    public int CurrentLimit
        => Volatile.Read(ref _currentLimit);

    public async ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken token)
    {
        if (IsDisposed)
        {
            return NoopReleaser.Instance;
        }

        CancellationTokenSource? linkedTokenSource = null;
        try
        {
            linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(token, _disposeCts.Token);
            await _semaphore.WaitAsync(linkedTokenSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return NoopReleaser.Instance;
        }
        catch (ObjectDisposedException) when (IsDisposed)
        {
            return NoopReleaser.Instance;
        }
        finally
        {
            linkedTokenSource?.Dispose();
        }

        if (IsDisposed)
        {
            TryReleaseSemaphore();
            return NoopReleaser.Instance;
        }

        Interlocked.Increment(ref _inFlight);
        return new Releaser(this);
    }

    public void UpdateLimit(int desiredLimit)
    {
        lock (_limitLock)
        {
            if (IsDisposed)
            {
                return;
            }

            var sanitizedLimit = Math.Clamp(desiredLimit, 1, _hardLimit);
            var previousLimit = _currentLimit;
            _currentLimit = sanitizedLimit;
            AlignAvailableSlotsToLimitUnsafe();

            if (previousLimit != sanitizedLimit && _logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "{Limiter} concurrency updated to {Limit}",
                    _name,
                    sanitizedLimit);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();
        _disposeCts.Dispose();
        _semaphore.Dispose();
    }

    private bool IsDisposed
        => Volatile.Read(ref _disposeState) != 0;

    private void Release()
    {
        Interlocked.Decrement(ref _inFlight);
        lock (_limitLock)
        {
            if (IsDisposed)
            {
                return;
            }

            AlignAvailableSlotsToLimitUnsafe();
        }
    }

    private void AlignAvailableSlotsToLimitUnsafe()
    {
        var inFlight = Math.Max(0, Volatile.Read(ref _inFlight));
        var targetAvailable = Math.Max(0, _currentLimit - inFlight);
        while (_semaphore.CurrentCount > targetAvailable && _semaphore.Wait(0))
        {
        }

        var missingSlots = targetAvailable - _semaphore.CurrentCount;
        if (missingSlots > 0)
        {
            TryReleaseSemaphore(missingSlots);
        }
    }

    private bool TryReleaseSemaphore(int count = 1)
    {
        try
        {
            _semaphore.Release(count);
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (SemaphoreFullException)
        {
            return false;
        }
    }

    private sealed class Releaser(AdjustableConcurrencyLimiter owner) : IAsyncDisposable
    {
        private AdjustableConcurrencyLimiter? _owner = owner;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _owner, null)?.Release();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NoopReleaser : IAsyncDisposable
    {
        public static readonly NoopReleaser Instance = new();

        private NoopReleaser()
        {
        }

        public ValueTask DisposeAsync()
            => ValueTask.CompletedTask;
    }
}
