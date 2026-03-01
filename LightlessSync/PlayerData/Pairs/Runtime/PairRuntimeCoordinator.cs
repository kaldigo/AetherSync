namespace LightlessSync.PlayerData.Pairs;

/// <summary> runtime coordinator with serialized pause transitions and runtime entrypoint routing </summary>
internal sealed class PairRuntimeCoordinator : IPairRuntimeCoordinator
{
    private static readonly TimeSpan ActorLookupInterval = TimeSpan.FromSeconds(1);

    private readonly Action _ensureInitialized;
    private readonly Func<Task> _pauseInternalAsync;
    private readonly Func<Task> _resumeInternalAsync;
    private readonly Action _frameworkUpdate;
    private readonly Action<Guid> _handleVisibilityGain;
    private readonly Action<bool, string?> _handleVisibilityLoss;
    private readonly Lock _pauseLock = new();
    private Task _pauseTransitionTask = Task.CompletedTask;
    private DateTime _nextActorLookupUtc = DateTime.MinValue;

    public PairRuntimeCoordinator(
        Action ensureInitialized,
        Func<Task> pauseInternalAsync,
        Func<Task> resumeInternalAsync,
        Action frameworkUpdate,
        Action<Guid> handleVisibilityGain,
        Action<bool, string?> handleVisibilityLoss)
    {
        _ensureInitialized = ensureInitialized;
        _pauseInternalAsync = pauseInternalAsync;
        _resumeInternalAsync = resumeInternalAsync;
        _frameworkUpdate = frameworkUpdate;
        _handleVisibilityGain = handleVisibilityGain;
        _handleVisibilityLoss = handleVisibilityLoss;
    }

    public bool IsPaused { get; private set; }
    public string? LastVisibilityLossReason { get; private set; }
    public DateTime? LastVisibilityLossAt { get; private set; }

    public void EnsureInitialized()
    {
        _ensureInitialized();
    }

    public void SetPaused(bool paused)
    {
        lock (_pauseLock)
        {
            if (IsPaused == paused)
            {
                return;
            }

            IsPaused = paused;
            _pauseTransitionTask = _pauseTransitionTask
                .ContinueWith(_ => paused ? _pauseInternalAsync() : _resumeInternalAsync(), TaskScheduler.Default)
                .Unwrap();
        }
    }

    public void FrameworkUpdate()
    {
        _frameworkUpdate();
    }

    public void HandleVisibilityGain(Guid appData)
    {
        _handleVisibilityGain(appData);
    }

    public void HandleVisibilityLoss(bool logChange, string? cancellationReason = null)
    {
        _handleVisibilityLoss(logChange, cancellationReason);
    }

    public bool TryBeginActorLookup(DateTime now)
    {
        if (now < _nextActorLookupUtc)
        {
            return false;
        }

        _nextActorLookupUtc = now + ActorLookupInterval;
        return true;
    }

    public void RecordVisibilityLoss(string? reason)
    {
        LastVisibilityLossReason = reason;
        LastVisibilityLossAt = DateTime.UtcNow;
    }
}
