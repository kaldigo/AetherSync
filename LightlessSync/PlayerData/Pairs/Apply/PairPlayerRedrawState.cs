namespace LightlessSync.PlayerData.Pairs;

internal enum PairHardRedrawBaselinePhase
{
    None,
    BeforePenumbra,
    BeforeCustomization,
    BeforeManipulation,
}

internal readonly record struct PairPlayerRedrawScopeCompletion(
    bool IsFinal,
    bool Succeeded,
    PairRedrawDecision Decision);

/// <summary> owns player redraw state across apply attempts </summary>
internal sealed class PairPlayerRedrawState
{
    private int _scopeDepth;
    private long _nextApplyVersion;
    private long _consumedNextApplyVersion;
    private PairRedrawDecision _nextApply = PairRedrawDecision.None;
    private PairRedrawDecision _nextGlamourer = PairRedrawDecision.None;
    private PairRedrawDecision _queued = PairRedrawDecision.None;
    private PairRedrawDecision _queuedNextGlamourer = PairRedrawDecision.None;
    private PairHardRedrawBaselinePhase _hardRedrawBaselinePhase;
    private bool _consumeNextApply;
    private bool _consumeNextGlamourer;
    private bool _completionPrepared;
    private bool _scopeFailed;

    public bool HasPendingNextApply => _nextApply != PairRedrawDecision.None;
    public bool HasQueuedRedraw => _queued != PairRedrawDecision.None;

    public bool BeginScope()
    {
        if (_completionPrepared)
        {
            throw new InvalidOperationException("A redraw scope cannot begin before the prepared completion is resolved.");
        }

        var isFirst = _scopeDepth == 0;
        if (isFirst)
        {
            ClearScope();
        }

        _scopeDepth++;
        return isFirst;
    }

    public void Reset()
    {
        _scopeDepth = 0;
        _nextApply = PairRedrawDecision.None;
        _nextGlamourer = PairRedrawDecision.None;
        _nextApplyVersion = 0;
        ClearScope();
    }

    public void QueueNextApply(PairRedrawDecision decision)
    {
        if (decision == PairRedrawDecision.None)
        {
            return;
        }

        _nextApply = Max(_nextApply, decision);
        _nextApplyVersion++;
    }

    public PairRedrawDecision QueuePending(PairApplyObjectChanges changes)
    {
        if (changes == PairApplyObjectChanges.None)
        {
            return PairRedrawDecision.None;
        }

        var decision = _nextApply;
        if (decision != PairRedrawDecision.None)
        {
            _consumeNextApply = true;
            _consumedNextApplyVersion = _nextApplyVersion;
        }

        if (changes.Has(PlayerChanges.Glamourer) && _nextGlamourer != PairRedrawDecision.None)
        {
            decision = Max(decision, _nextGlamourer);
            _consumeNextGlamourer = true;
        }

        QueueCurrent(decision, changes);
        return decision;
    }

    public void QueueModChange(PairRedrawDecision decision, PairApplyObjectChanges changes)
    {
        QueueCurrent(decision, changes);
        if (decision == PairRedrawDecision.None
            || changes.Has(PlayerChanges.Glamourer)
            || !HasPenumbraChanges(changes))
        {
            return;
        }

        _queuedNextGlamourer = Max(_queuedNextGlamourer, decision);
    }

    public bool ShouldCaptureBaseline(PairHardRedrawBaselinePhase phase)
        => _queued == PairRedrawDecision.HardRedraw
            && _hardRedrawBaselinePhase == phase;

    public PairPlayerRedrawScopeCompletion PrepareCompletion(bool succeeded)
    {
        if (_scopeDepth == 0)
        {
            return default;
        }

        _scopeFailed |= !succeeded;
        if (--_scopeDepth > 0)
        {
            return default;
        }

        if (_scopeFailed)
        {
            ClearScope();
            return new PairPlayerRedrawScopeCompletion(true, false, PairRedrawDecision.None);
        }

        _completionPrepared = true;
        return new PairPlayerRedrawScopeCompletion(true, true, _queued);
    }

    public void CommitCompletion()
    {
        if (!_completionPrepared)
        {
            return;
        }

        if (_consumeNextApply && _consumedNextApplyVersion == _nextApplyVersion)
        {
            _nextApply = PairRedrawDecision.None;
        }

        if (_consumeNextGlamourer)
        {
            _nextGlamourer = PairRedrawDecision.None;
        }

        _nextGlamourer = Max(_nextGlamourer, _queuedNextGlamourer);
        ClearScope();
    }

    public void AbortCompletion()
        => ClearScope();

    private void QueueCurrent(PairRedrawDecision decision, PairApplyObjectChanges changes)
    {
        _queued = Max(_queued, decision);
        if (decision != PairRedrawDecision.HardRedraw)
        {
            return;
        }

        var phase = ResolveHardRedrawBaselinePhase(changes);
        if (phase > _hardRedrawBaselinePhase)
        {
            _hardRedrawBaselinePhase = phase;
        }
    }

    private void ClearScope()
    {
        _queued = PairRedrawDecision.None;
        _queuedNextGlamourer = PairRedrawDecision.None;
        _hardRedrawBaselinePhase = PairHardRedrawBaselinePhase.None;
        _consumeNextApply = false;
        _consumeNextGlamourer = false;
        _completionPrepared = false;
        _scopeFailed = false;
    }

    private static bool HasPenumbraChanges(PairApplyObjectChanges changes)
        => changes.Has(PlayerChanges.ModFiles) || changes.Has(PlayerChanges.ModManip);

    private static PairHardRedrawBaselinePhase ResolveHardRedrawBaselinePhase(PairApplyObjectChanges changes)
    {
        if (changes.Has(PlayerChanges.ModFiles))
        {
            var remainingChanges = changes & ~(PairApplyObjectChanges.ModFiles | PairApplyObjectChanges.ModManip);
            return remainingChanges.RequiresCustomizationStage()
                ? PairHardRedrawBaselinePhase.BeforeCustomization
                : PairHardRedrawBaselinePhase.BeforePenumbra;
        }

        if (changes.Has(PlayerChanges.ModManip))
        {
            return PairHardRedrawBaselinePhase.BeforeManipulation;
        }

        return changes.RequiresCustomizationStage()
            ? PairHardRedrawBaselinePhase.BeforeCustomization
            : PairHardRedrawBaselinePhase.BeforePenumbra;
    }

    private static PairRedrawDecision Max(PairRedrawDecision left, PairRedrawDecision right)
        => left >= right ? left : right;
}
