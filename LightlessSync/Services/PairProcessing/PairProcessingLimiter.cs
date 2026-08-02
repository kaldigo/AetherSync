using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.PairProcessing;

public sealed class PairProcessingLimiter : DisposableMediatorSubscriberBase
{
    private const int HardLimit = TransferConcurrencyLimits.MaxConcurrentPairApplications;
    private readonly LightlessConfigService _configService;
    private readonly Lock _limitLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly SemaphoreSlim _semaphore;
    private CancellationTokenSource _waitCancellationCts = new();
    private int _currentLimit;
    private int _pendingReductions;
    private int _waiting;
    private int _inFlight;
    private int _isDisposed;
    private bool _enabled;

    public PairProcessingLimiter(ILogger<PairProcessingLimiter> logger, LightlessMediator mediator, LightlessConfigService configService)
        : base(logger, mediator)
    {
        _configService = configService;
        _currentLimit = CalculateLimit();
        _enabled = _configService.Current.EnablePairProcessingLimiter;
        _semaphore = new SemaphoreSlim(_currentLimit, HardLimit);

        Mediator.Subscribe<PairProcessingLimitChangedMessage>(this, _ => UpdateSemaphoreLimit());
    }

    public ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken)
        => WaitInternalAsync(cancellationToken);

    public PairProcessingLimiterSnapshot GetSnapshot()
    {
        lock (_limitLock)
        {
            var waiting = Math.Max(0, Volatile.Read(ref _waiting));
            var inFlight = Math.Max(0, Volatile.Read(ref _inFlight));
            return new PairProcessingLimiterSnapshot(_enabled, _enabled ? _currentLimit : HardLimit, inFlight, waiting);
        }
    }

    private bool IsDisposed => Volatile.Read(ref _isDisposed) != 0;

    private async ValueTask<IAsyncDisposable> WaitInternalAsync(CancellationToken token)
    {
        if (IsDisposed)
        {
            return NoopReleaser.Instance;
        }

        CancellationToken waitCancellationToken;
        CancellationTokenSource linkedTokenSource;
        lock (_limitLock)
        {
            if (IsDisposed || !_enabled)
            {
                return NoopReleaser.Instance;
            }

            waitCancellationToken = _waitCancellationCts.Token;
            linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(
                token,
                _disposeCts.Token,
                waitCancellationToken);
        }

        Interlocked.Increment(ref _waiting);
        try
        {
            await _semaphore.WaitAsync(linkedTokenSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            (_disposeCts.IsCancellationRequested || waitCancellationToken.IsCancellationRequested)
            && !token.IsCancellationRequested)
        {
            return NoopReleaser.Instance;
        }
        catch (ObjectDisposedException) when (_disposeCts.IsCancellationRequested || IsDisposed)
        {
            return NoopReleaser.Instance;
        }
        finally
        {
            linkedTokenSource.Dispose();
            Interlocked.Decrement(ref _waiting);
        }

        lock (_limitLock)
        {
            if (IsDisposed || !_enabled || waitCancellationToken.IsCancellationRequested)
            {
                TryReleaseSemaphore();
                return NoopReleaser.Instance;
            }

            _inFlight++;
            return new Releaser(this);
        }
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
            var desiredLimit = TransferConcurrencyLimits.ClampConcurrentPairApplications(
                currentConfig.MaxConcurrentPairApplications);

            if (enabled == _enabled && desiredLimit == _currentLimit)
                return;

            if (_enabled && !enabled)
            {
                _enabled = false;
                CancelCurrentWaitersUnsafe();
            }

            ApplyLimitUnsafe(desiredLimit);
            _enabled = enabled;
        }
    }

    private void ApplyLimitUnsafe(int desiredLimit)
    {
        if (desiredLimit == _currentLimit)
            return;

        if (desiredLimit > _currentLimit)
        {
            var increment = desiredLimit - _currentLimit;
            var canceledReductions = Math.Min(increment, _pendingReductions);
            _pendingReductions -= canceledReductions;
            increment -= canceledReductions;
            if (increment > 0)
            {
                TryReleaseSemaphore(increment);
            }
        }
        else
        {
            var remaining = _currentLimit - desiredLimit;
            while (remaining > 0 && _semaphore.Wait(0))
            {
                remaining--;
            }

            _pendingReductions += remaining;
        }

        _currentLimit = desiredLimit;
        Logger.LogDebug("Pair processing concurrency updated to {limit} (pending reductions: {pending})", _currentLimit, _pendingReductions);
    }

    private void CancelCurrentWaitersUnsafe()
    {
        var previous = _waitCancellationCts;
        _waitCancellationCts = new CancellationTokenSource();
        previous.Cancel();
        previous.Dispose();
    }

    private int CalculateLimit()
    {
        var configured = _configService.Current.MaxConcurrentPairApplications;
        return TransferConcurrencyLimits.ClampConcurrentPairApplications(configured);
    }

    private void TryReleaseSemaphore(int count = 1)
    {
        if (count <= 0)
        {
            return;
        }

        try
        {
            _semaphore.Release(count);
        }
        catch (SemaphoreFullException ex)
        {
            Logger.LogDebug(ex, "Attempted to release {count} pair processing slots but semaphore is already at the hard limit", count);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ReleaseOne()
    {
        lock (_limitLock)
        {
            _inFlight = Math.Max(0, _inFlight - 1);
            if (IsDisposed)
                return;

            if (_pendingReductions > 0)
            {
                _pendingReductions--;
                return;
            }

            TryReleaseSemaphore();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            base.Dispose(disposing);
            return;
        }

        lock (_limitLock)
        {
            if (IsDisposed)
            {
                return;
            }

            Volatile.Write(ref _isDisposed, 1);
            _disposeCts.Cancel();
            _waitCancellationCts.Cancel();
        }

        base.Dispose(disposing);
        _semaphore.Dispose();
        _disposeCts.Dispose();
        _waitCancellationCts.Dispose();
    }

    private sealed class Releaser(PairProcessingLimiter owner) : IAsyncDisposable
    {
        private PairProcessingLimiter? _owner = owner;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _owner, null)?.ReleaseOne();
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
