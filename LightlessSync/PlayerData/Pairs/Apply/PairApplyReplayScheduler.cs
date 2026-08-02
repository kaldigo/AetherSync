using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> owns latest state replay requests while pair apply work is active </summary>
internal sealed class PairApplyReplayScheduler(
    ILogger logger,
    Func<string> getLogIdentifier,
    Func<bool> canDispatch,
    Func<PairApplyIntent, PairInboundUpdate?> createReplayUpdate,
    Action<Guid, PairInboundUpdate> dispatchReplay,
    Action signalIdleStateChanged)
{
    private readonly Lock _lock = new();
    private PairApplyIntent _pendingIntent;
    private bool _hasPendingReplay;
    private int _dispatchScheduled;

    public bool IsIdle
    {
        get
        {
            lock (_lock)
                return !_hasPendingReplay && Volatile.Read(ref _dispatchScheduled) == 0;
        }
    }

    public bool HasPendingReplay
    {
        get
        {
            lock (_lock)
                return _hasPendingReplay;
        }
    }

    public void Request(Guid applicationBase, PairApplyIntent intent)
    {
        lock (_lock)
        {
            _pendingIntent = _hasPendingReplay ? Merge(_pendingIntent, intent) : intent;
            _hasPendingReplay = true;
        }

        signalIdleStateChanged();
        logger.LogTrace(
            "[BASE-{appBase}] Queued desired state replay after active apply work for {handler}",
            applicationBase,
            getLogIdentifier());
    }

    public void Clear()
    {
        lock (_lock)
        {
            _pendingIntent = PairApplyIntent.None;
            _hasPendingReplay = false;
        }

        signalIdleStateChanged();
    }

    public bool TryDispatch()
    {
        if (!canDispatch())
            return false;

        PairApplyIntent intent;
        lock (_lock)
        {
            if (!_hasPendingReplay)
                return false;

            intent = _pendingIntent;
            _pendingIntent = PairApplyIntent.None;
            _hasPendingReplay = false;
        }

        var replayUpdate = createReplayUpdate(intent);
        if (replayUpdate is null)
        {
            signalIdleStateChanged();
            return false;
        }

        logger.LogTrace("Dispatching deferred desired state replay for {handler} after active apply work", getLogIdentifier());
        dispatchReplay(Guid.NewGuid(), replayUpdate.Value);
        signalIdleStateChanged();
        return true;
    }

    public void ScheduleDispatchIfReady()
    {
        if (!HasPendingReplay || !canDispatch())
            return;

        if (Interlocked.CompareExchange(ref _dispatchScheduled, 1, 0) != 0)
            return;

        signalIdleStateChanged();
        _ = Task.Run(() =>
        {
            try
            {
                TryDispatch();
            }
            finally
            {
                Interlocked.Exchange(ref _dispatchScheduled, 0);
                signalIdleStateChanged();
            }
        });
    }

    private static PairApplyIntent Merge(PairApplyIntent current, PairApplyIntent next)
        => new(
            current.ForceApplyCustomization || next.ForceApplyCustomization,
            current.ForceApplyMods || next.ForceApplyMods,
            current.IsOptimizationReplay && next.IsOptimizationReplay);
}
