using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.PairProcessing;

public sealed class PairProcessingLimiter : DisposableMediatorSubscriberBase
{
    private const int _hardLimit = 32;
    private readonly LightlessConfigService _configService;
    private readonly Lock _disposeGate = new();
    private readonly Lock _limitLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly SemaphoreSlim _semaphore;
    private int _currentLimit;
    private int _pendingReductions;
    private int _pendingIncrements;
    private int _waiting;
    private int _inFlight;
    private int _isDisposed;

    public PairProcessingLimiter(ILogger<PairProcessingLimiter> logger, LightlessMediator mediator, LightlessConfigService configService)
        : base(logger, mediator)
    {
        _configService = configService;
        _currentLimit = CalculateLimit();
        var initialCount = _configService.Current.EnablePairProcessingLimiter ? _currentLimit : _hardLimit;
        _semaphore = new SemaphoreSlim(initialCount, _hardLimit);

        Mediator.Subscribe<PairProcessingLimitChangedMessage>(this, _ => UpdateSemaphoreLimit());
    }

    public ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken)
    {
        return WaitInternalAsync(cancellationToken);
    }

    public PairProcessingLimiterSnapshot GetSnapshot()
    {
        lock (_limitLock)
        {
            var currentConfig = _configService.Current;
            var enabled = currentConfig.EnablePairProcessingLimiter;

            var limit = enabled ? _currentLimit : _hardLimit;
            var waiting = Math.Max(0, Volatile.Read(ref _waiting));
            var inFlight = Math.Max(0, Volatile.Read(ref _inFlight));
            return new PairProcessingLimiterSnapshot(enabled, limit, inFlight, waiting);
        }
    }

    private bool IsEnabled => _configService.Current.EnablePairProcessingLimiter;
    private bool IsDisposed => Volatile.Read(ref _isDisposed) != 0;

    private async ValueTask<IAsyncDisposable> WaitInternalAsync(CancellationToken token)
    {
        if (IsDisposed)
        {
            return NoopReleaser.Instance;
        }

        var enabledAtEntry = IsEnabled;
        if (!enabledAtEntry)
        {
            return NoopReleaser.Instance;
        }

        CancellationTokenSource? linkedTokenSource = null;
        Interlocked.Increment(ref _waiting);
        try
        {
            lock (_disposeGate)
            {
                if (IsDisposed)
                {
                    return NoopReleaser.Instance;
                }

                linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(token, _disposeCts.Token);
            }

            await _semaphore.WaitAsync(linkedTokenSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return NoopReleaser.Instance;
        }
        catch (ObjectDisposedException) when (_disposeCts.IsCancellationRequested || IsDisposed)
        {
            return NoopReleaser.Instance;
        }
        catch
        {
            throw;
        }
        finally
        {
            linkedTokenSource?.Dispose();
            Interlocked.Decrement(ref _waiting);
        }

        if (IsDisposed)
        {
            TryReleaseSemaphore();
            return NoopReleaser.Instance;
        }

        var enabledAfterWait = IsEnabled;
        if (!enabledAfterWait)
        {
            TryReleaseSemaphore();
            return NoopReleaser.Instance;
        }

        Interlocked.Increment(ref _inFlight);
        return new Releaser(this);
    }

    private void UpdateSemaphoreLimit()
    {
        lock (_limitLock)
        {
            if (IsDisposed)
            {
                return;
            }

            var currentConfig = _configService.Current;
            var enabled = currentConfig.EnablePairProcessingLimiter;
            var desiredLimit = Math.Clamp(currentConfig.MaxConcurrentPairApplications, 1, _hardLimit);

            if (!enabled)
            {
                var releaseAmount = _hardLimit - _semaphore.CurrentCount;
                if (releaseAmount > 0)
                {
                    TryReleaseSemaphore(releaseAmount);
                }

                _currentLimit = desiredLimit;
                _pendingReductions = 0;
                _pendingIncrements = 0;
                return;
            }

            if (desiredLimit == _currentLimit)
            {
                AlignAvailableSlotsToLimit(desiredLimit);
                return;
            }

            if (desiredLimit > _currentLimit)
            {
                var increment = desiredLimit - _currentLimit;
                _pendingIncrements += increment;

                var available = _hardLimit - _semaphore.CurrentCount;
                var toRelease = Math.Min(_pendingIncrements, available);
                if (toRelease > 0 && TryReleaseSemaphore(toRelease))
                {
                    _pendingIncrements -= toRelease;
                }
            }
            else
            {
                var decrement = _currentLimit - desiredLimit;
                var removed = 0;
                while (removed < decrement && _semaphore.Wait(0))
                {
                    removed++;
                }

                var remaining = decrement - removed;
                if (remaining > 0)
                {
                    _pendingReductions += remaining;
                }

                if (_pendingIncrements > 0)
                {
                    var offset = Math.Min(_pendingIncrements, _pendingReductions);
                    _pendingIncrements -= offset;
                    _pendingReductions -= offset;
                }
            }

            _currentLimit = desiredLimit;
            Logger.LogDebug("Pair processing concurrency updated to {limit} (pending reductions: {pending})", _currentLimit, _pendingReductions);
        }
    }

    private void AlignAvailableSlotsToLimit(int desiredLimit)
    {
        var inFlight = Math.Max(0, Volatile.Read(ref _inFlight));
        var targetAvailable = Math.Max(0, desiredLimit - inFlight);
        var requestedReduction = Math.Max(0, _semaphore.CurrentCount - targetAvailable);
        if (requestedReduction <= 0)
        {
            return;
        }

        var removed = 0;
        while (removed < requestedReduction && _semaphore.Wait(0))
        {
            removed++;
        }

        var remaining = requestedReduction - removed;
        if (remaining > 0)
        {
            _pendingReductions += remaining;
        }

        if (_pendingIncrements > 0)
        {
            var offset = Math.Min(_pendingIncrements, _pendingReductions);
            _pendingIncrements -= offset;
            _pendingReductions -= offset;
        }

        if (removed > 0 || remaining > 0)
        {
            Logger.LogDebug("Pair processing available slots realigned to {targetAvailable} (removed: {removed}, pending reductions: {pending})",
                targetAvailable, removed, _pendingReductions);
        }
    }

    private int CalculateLimit()
    {
        var configured = _configService.Current.MaxConcurrentPairApplications;
        return Math.Clamp(configured, 1, _hardLimit);
    }

    private bool TryReleaseSemaphore(int count = 1)
    {
        if (count <= 0)
        {
            return true;
        }

        try
        {
            _semaphore.Release(count);
            return true;
        }
        catch (SemaphoreFullException ex)
        {
            Logger.LogDebug(ex, "Attempted to release {count} pair processing slots but semaphore is already at the hard limit.", count);
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void ReleaseOne()
    {
        var inFlight = Interlocked.Decrement(ref _inFlight);
        if (inFlight < 0)
        {
            Interlocked.Exchange(ref _inFlight, 0);
        }

        if (IsDisposed)
        {
            return;
        }

        if (!IsEnabled)
        {
            return;
        }

        lock (_limitLock)
        {
            if (_pendingReductions > 0)
            {
                _pendingReductions--;
                return;
            }

            if (_pendingIncrements > 0)
            {
                if (!TryReleaseSemaphore())
                {
                    return;
                }

                _pendingIncrements--;
                return;
            }
        }

        TryReleaseSemaphore();
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            base.Dispose(disposing);
            return;
        }

        lock (_disposeGate)
        {
            if (IsDisposed)
            {
                return;
            }

            Volatile.Write(ref _isDisposed, 1);
            _disposeCts.Cancel();
        }

        base.Dispose(disposing);
        _semaphore.Dispose();
        _disposeCts.Dispose();
    }

    private sealed class Releaser : IAsyncDisposable
    {
        private PairProcessingLimiter? _owner;

        public Releaser(PairProcessingLimiter owner)
        {
            _owner = owner;
        }

        public ValueTask DisposeAsync()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.ReleaseOne();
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
        {
            return ValueTask.CompletedTask;
        }
    }
}
