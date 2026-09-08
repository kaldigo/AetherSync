using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Pairs;

internal enum PairHardRedrawBaselinePhase
{
    None,
    BeforePenumbra,
    BeforeCustomization,
    BeforeManipulation,
}

/// <summary>Tracks pending and completed player redraws across apply attempts.</summary>
internal sealed class PairPlayerRedrawState
{
    private bool _scopeActive;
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

    public bool HasQueuedRedraw => _queued != PairRedrawDecision.None;

    public void BeginScope()
    {
        if (_scopeActive || _completionPrepared)
        {
            throw new InvalidOperationException("A redraw scope is already active.");
        }

        ClearScope();
        _scopeActive = true;
    }

    public void Reset()
    {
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

    public PairRedrawDecision QueuePending(PairChangeType changes)
    {
        if (changes == PairChangeType.None)
        {
            return PairRedrawDecision.None;
        }

        var decision = _nextApply;
        if (decision != PairRedrawDecision.None)
        {
            _consumeNextApply = true;
            _consumedNextApplyVersion = _nextApplyVersion;
        }

        if (changes.Has(PairChangeType.Glamourer) && _nextGlamourer != PairRedrawDecision.None)
        {
            decision = Max(decision, _nextGlamourer);
            _consumeNextGlamourer = true;
        }

        QueueCurrent(decision, changes);
        return decision;
    }

    public void QueueModChange(PairRedrawDecision decision, PairChangeType changes)
    {
        QueueCurrent(decision, changes);
        if (decision == PairRedrawDecision.None || changes.Has(PairChangeType.Glamourer) || !HasPenumbraChanges(changes))
        {
            return;
        }

        _queuedNextGlamourer = Max(_queuedNextGlamourer, decision);
    }

    public bool ShouldCaptureBaseline(PairHardRedrawBaselinePhase phase)
    {
        return _queued == PairRedrawDecision.HardRedraw && _hardRedrawBaselinePhase == phase;
    }

    public bool TryPrepareCompletion(bool succeeded, out PairRedrawDecision decision)
    {
        decision = PairRedrawDecision.None;
        if (!_scopeActive)
        {
            return false;
        }

        _scopeActive = false;
        if (!succeeded)
        {
            ClearScope();
            return true;
        }

        _completionPrepared = true;
        decision = _queued;
        return true;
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
    {
        ClearScope();
    }

    private void QueueCurrent(PairRedrawDecision decision, PairChangeType changes)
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
        _scopeActive = false;
        _queued = PairRedrawDecision.None;
        _queuedNextGlamourer = PairRedrawDecision.None;
        _hardRedrawBaselinePhase = PairHardRedrawBaselinePhase.None;
        _consumeNextApply = false;
        _consumeNextGlamourer = false;
        _completionPrepared = false;
    }

    private static bool HasPenumbraChanges(PairChangeType changes)
    {
        return changes.Has(PairChangeType.ModdedPaths) || changes.Has(PairChangeType.Manipulation);
    }

    private static PairHardRedrawBaselinePhase ResolveHardRedrawBaselinePhase(PairChangeType changes)
    {
        if (changes.Has(PairChangeType.ModdedPaths))
        {
            var remainingChanges = changes & ~(PairChangeType.ModdedPaths | PairChangeType.Manipulation);
            return remainingChanges.RequiresCustomizationStage()
                ? PairHardRedrawBaselinePhase.BeforeCustomization
                : PairHardRedrawBaselinePhase.BeforePenumbra;
        }

        if (changes.Has(PairChangeType.Manipulation))
        {
            return PairHardRedrawBaselinePhase.BeforeManipulation;
        }

        return changes.RequiresCustomizationStage()
            ? PairHardRedrawBaselinePhase.BeforeCustomization
            : PairHardRedrawBaselinePhase.BeforePenumbra;
    }

    private static PairRedrawDecision Max(PairRedrawDecision left, PairRedrawDecision right)
    {
        return left >= right ? left : right;
    }
}
