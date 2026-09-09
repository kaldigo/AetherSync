using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Combines and performs redraw requests for one pair handler.</summary>
internal sealed class PairRedrawManager(
    ILogger logger,
    IpcManager ipcManager,
    DalamudUtilService dalamudUtil,
    PairRedrawEventTracker redrawEventTracker)
{
    private readonly record struct QueuedRedraws(
        PairRedrawDecision PlayerDecision,
        ObjectKind[] OwnedObjects);

    private const int DeferredTextureReapplyFrames = 5;

    private static readonly ObjectKind[] OwnedRedrawOrder =
    [
        ObjectKind.MinionOrMount,
        ObjectKind.Pet,
        ObjectKind.Companion,
        ObjectKind.FashionAccessory
    ];
    private readonly Lock _lock = new();
    private readonly PairPlayerRedrawState _playerState = new();
    private readonly HashSet<ObjectKind> _queuedOwnedRedraws = [];
    private PairRedrawEventBaseline? _hardRedrawBaseline;

    public void Reset()
    {
        lock (_lock)
        {
            _playerState.Reset();
            ClearQueuedOwnedRedrawsUnsafe();
            ClearHardRedrawBaselineUnsafe();
        }
    }

    public PairRedrawDecision BeginPlayerScope(PairApplyChangeSet changeSet)
    {
        lock (_lock)
        {
            _playerState.BeginScope();
            ClearHardRedrawBaselineUnsafe();

            return changeSet.TryGetValue(ObjectKind.Player, out var playerChanges)
                ? _playerState.QueuePending(playerChanges)
                : PairRedrawDecision.None;
        }
    }

    public void CaptureHardRedrawBaselineBeforePenumbraIfQueued(GameObjectHandler handler)
        => CaptureHardRedrawBaselineIfQueued(handler, PairHardRedrawBaselinePhase.BeforePenumbra);

    public void CaptureHardRedrawBaselineBeforeCustomizationIfQueued(GameObjectHandler handler)
        => CaptureHardRedrawBaselineIfQueued(handler, PairHardRedrawBaselinePhase.BeforeCustomization);

    public void CaptureHardRedrawBaselineBeforeManipulationIfQueued(GameObjectHandler handler)
        => CaptureHardRedrawBaselineIfQueued(handler, PairHardRedrawBaselinePhase.BeforeManipulation);

    private void CaptureHardRedrawBaselineIfQueued(GameObjectHandler handler, PairHardRedrawBaselinePhase phase)
    {
        lock (_lock)
        {
            if (!_playerState.ShouldCaptureBaseline(phase))
            {
                return;
            }
        }

        var baseline = redrawEventTracker.CaptureBaseline(handler);
        lock (_lock)
        {
            if (_playerState.ShouldCaptureBaseline(phase))
            {
                _hardRedrawBaseline = baseline.IsValid ? baseline : null;
            }
        }
    }

    public void AbortPlayerScope()
    {
        lock (_lock)
        {
            if (!_playerState.TryPrepareCompletion(false, PairChangeType.None, out _))
            {
                return;
            }

            ClearQueuedOwnedRedrawsUnsafe();
            ClearHardRedrawBaselineUnsafe();
        }
    }

    public void QueueNextApplyPlayerRedraw(PairRedrawDecision decision)
    {
        if (decision == PairRedrawDecision.None)
        {
            return;
        }

        lock (_lock)
        {
            _playerState.QueueNextApply(decision);
        }
    }

    public bool QueueIntegrationRedraw(PairChangeType changes, IntegrationRedrawIntent intent)
    {
        var decision = intent switch
        {
            IntegrationRedrawIntent.SoftReapply => PairRedrawDecision.SoftReapply,
            IntegrationRedrawIntent.HardRedraw => PairRedrawDecision.HardRedraw,
            _ => PairRedrawDecision.None
        };
        if (decision == PairRedrawDecision.None)
        {
            return false;
        }

        lock (_lock)
        {
            _playerState.QueueModChange(decision, changes);
        }

        return true;
    }

    public void QueuePlannedRedraws(PairRedrawPlan plan)
    {
        lock (_lock)
        {
            foreach (var redraw in plan.Entries)
            {
                if (redraw.ObjectKind == ObjectKind.Player)
                {
                    _playerState.QueuePlannedRedraw(redraw.Decision, redraw.Causes, redraw.Changes);
                }
                else
                {
                    QueueOwnedDeferredRedrawUnsafe(redraw.ObjectKind);
                }
            }
        }
    }

    public async Task<PairRedrawDecision> CompletePlayerScopeAsync(GameObjectHandler handler,
        PairApplyTargetContext? targetContext,
        PairOwnedObjectSyncCoordinator ownedObjectSyncCoordinator,
        Guid applicationId,
        bool applyCompletedSuccessfully,
        PairChangeType appliedTypes,
        CancellationToken token)
    {
        if (!TryPrepareQueuedRedraws(applyCompletedSuccessfully, appliedTypes, out var redraws))
        {
            return PairRedrawDecision.None;
        }

        try
        {
            if (redraws.PlayerDecision != PairRedrawDecision.None)
            {
                using (OperationTimingProfile.MeasureCurrent("redraw.player"))
                {
                    await ExecutePlayerRedrawAsync(handler, targetContext, redraws.PlayerDecision, applicationId, token)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                ClearHardRedrawBaseline();
            }

            using (OperationTimingProfile.MeasureCurrent("redraw.owned"))
            {
                foreach (var objectKind in redraws.OwnedObjects)
                {
                    await ExecuteOwnedRedrawAsync(ownedObjectSyncCoordinator, objectKind, applicationId, token)
                        .ConfigureAwait(false);
                }
            }

            token.ThrowIfCancellationRequested();
            CommitPreparedRedraws();
            return redraws.PlayerDecision;
        }
        catch
        {
            AbortPreparedRedraws();
            throw;
        }
    }

    private void QueueOwnedDeferredRedrawUnsafe(ObjectKind objectKind)
    {
        if (objectKind is ObjectKind.MinionOrMount or ObjectKind.Pet or ObjectKind.Companion or ObjectKind.FashionAccessory)
        {
            _queuedOwnedRedraws.Add(objectKind);
        }
    }

    private bool TryPrepareQueuedRedraws(bool applyCompletedSuccessfully, PairChangeType appliedTypes,
        out QueuedRedraws redraws)
    {
        lock (_lock)
        {
            if (!_playerState.TryPrepareCompletion(applyCompletedSuccessfully, appliedTypes, out var playerDecision))
            {
                redraws = default;
                return false;
            }

            if (!applyCompletedSuccessfully)
            {
                ClearQueuedOwnedRedrawsUnsafe();
                ClearHardRedrawBaselineUnsafe();
                redraws = default;
                return false;
            }

            redraws = new QueuedRedraws(playerDecision, [.. OwnedRedrawOrder.Where(_queuedOwnedRedraws.Contains)]);

            if (redraws.PlayerDecision != PairRedrawDecision.HardRedraw)
            {
                ClearHardRedrawBaselineUnsafe();
            }

            return true;
        }
    }

    private void CommitPreparedRedraws()
    {
        lock (_lock)
        {
            _playerState.CommitCompletion();
            ClearQueuedOwnedRedrawsUnsafe();
            ClearHardRedrawBaselineUnsafe();
        }
    }

    private void AbortPreparedRedraws()
    {
        lock (_lock)
        {
            _playerState.AbortCompletion();
            ClearQueuedOwnedRedrawsUnsafe();
            ClearHardRedrawBaselineUnsafe();
        }
    }

    private void ClearQueuedOwnedRedrawsUnsafe()
    {
        _queuedOwnedRedraws.Clear();
    }

    private async Task ExecutePlayerRedrawAsync(GameObjectHandler handler, PairApplyTargetContext? targetContext,
        PairRedrawDecision redrawDecision,
        Guid applicationId,
        CancellationToken token)
    {
        switch (redrawDecision)
        {
            case PairRedrawDecision.HardRedraw:
                using (OperationTimingProfile.MeasureCurrent("redraw.penumbra"))
                {
                    if (targetContext is null)
                    {
                        throw new InvalidOperationException(
                            "The pair actor target is unavailable for redraw completion.");
                    }

                    var baseline = ConsumeHardRedrawBaseline();
                    var result = await ipcManager.Penumbra.RunApplicationBoundRedrawOperationAsync(logger, handler,
                            applicationId, _ =>
                            {
                                var operationResult = PenumbraRedrawOperationResult.Failed;
                                var executed = targetContext.ExecuteOnValidatedTarget(target =>
                                {
                                    if (dalamudUtil.IsZoning)
                                    {
                                        return false;
                                    }

                                    // Read the redraw sequence immediately before IPC in the same framework callback.
                                    // A Penumbra redraw can arrive while this method waits for the target to become ready.
                                    using (OperationTimingProfile.MeasureCurrent("redraw.hard_decision"))
                                    {
                                        if (!ShouldIssueHardRedraw(baseline, handler, target, applicationId))
                                        {
                                            operationResult = PenumbraRedrawOperationResult.Skipped;
                                            return true;
                                        }
                                    }

                                    logger.LogDebug("[{ApplicationId}] Calling on IPC: PenumbraRedrawDirect",
                                        applicationId);
                                    var applied = ipcManager.Penumbra.TryRequestImmediateRedraw(target.ObjectIndex,
                                        RedrawType.Redraw);
                                    operationResult = applied
                                        ? PenumbraRedrawOperationResult.Applied
                                        : PenumbraRedrawOperationResult.Failed;
                                    return applied;
                                }, token, out var actionSucceeded);
                                return executed && actionSucceeded
                                    ? operationResult
                                    : PenumbraRedrawOperationResult.Failed;
                            }, token)
                        .ConfigureAwait(false);
                    if (result == PenumbraRedrawOperationResult.Failed)
                    {
                        throw new InvalidOperationException("Penumbra could not redraw the pair actor.");
                    }

                    if (result == PenumbraRedrawOperationResult.Skipped)
                    {
                        OperationTimingProfile.CountCurrent("redraw.hard_skipped");
                    }
                }
                break;
            case PairRedrawDecision.DeferredSoftReapply:
                using (OperationTimingProfile.MeasureCurrent("redraw.deferred_wait"))
                {
                    await dalamudUtil.WaitForFrameworkFramesAsync(DeferredTextureReapplyFrames, token).ConfigureAwait(false);
                }
                goto case PairRedrawDecision.SoftReapply;
            case PairRedrawDecision.SoftReapply:
                using (OperationTimingProfile.MeasureCurrent("redraw.glamourer_reapply"))
                {
                    await ExecutePlayerTargetEffectAsync(targetContext,
                            target => ipcManager.Glamourer.TryReapplyByObjectIndexOnFrameworkThread(logger,
                                target.ObjectIndex,
                                applicationId), "Glamourer could not reapply the pair actor.", token)
                        .ConfigureAwait(false);
                }
                break;
        }
    }

    private async Task ExecutePlayerTargetEffectAsync(PairApplyTargetContext? targetContext, Func<PairTarget, bool> action,
        string failureMessage, CancellationToken token)
    {
        if (targetContext is null)
        {
            throw new InvalidOperationException("The pair actor target is unavailable for redraw completion.");
        }

        var succeeded = await dalamudUtil.RunOnFrameworkAsync(() =>
            {
                var executed = targetContext.ExecuteOnValidatedTarget(action, token, out var actionSucceeded);
                return executed && actionSucceeded;
            })
            .ConfigureAwait(false);
        if (!succeeded)
        {
            throw new InvalidOperationException(failureMessage);
        }
    }

    private bool ShouldIssueHardRedraw(PairRedrawEventBaseline? baseline, GameObjectHandler handler, PairTarget target,
        Guid applicationId)
    {
        if (baseline is not { } captured)
        {
            logger.LogTrace("[{applicationId}] HardRedraw proceeding: no Penumbra redraw event baseline captured",
                applicationId);
            return true;
        }

        var observation = redrawEventTracker.ObserveRedrawAfter(captured, target.Address, target.ObjectIndex);
        if (observation.HasEventAfterBaseline)
        {
            LogHardRedrawSkipped(handler, applicationId, observation, "already recorded");
            return false;
        }

        logger.LogDebug(
            "[{applicationId}] HardRedraw fallback: no usable Penumbra redraw event observed, issuing Lightless hard redraw ({handler}, status={Status}, baselineAddress={BaselineAddress:X}, baselineIndex={BaselineIndex}, currentAddress={CurrentAddress:X}, currentIndex={CurrentIndex}, baselineSeq={BaselineSequence}, latestSeq={LatestSequence})",
            applicationId,
            handler, observation.Status, captured.Address, captured.ObjectIndex,
            observation.CurrentAddress, observation.CurrentObjectIndex, captured.Sequence,
            observation.LatestSequence);
        return true;
    }

    private void LogHardRedrawSkipped(
        GameObjectHandler handler,
        Guid applicationId,
        PairRedrawEventObservation observation,
        string reason)
    {
        logger.LogDebug(
            "[{applicationId}] HardRedraw skipped: Penumbra redraw event {Reason} ({handler}, baselineAddress={BaselineAddress:X}, baselineIndex={BaselineIndex}, currentAddress={CurrentAddress:X}, currentIndex={CurrentIndex}, baselineSeq={BaselineSequence}, latestSeq={LatestSequence})",
            applicationId,
            reason,
            handler,
            observation.Baseline.Address,
            observation.Baseline.ObjectIndex,
            observation.CurrentAddress,
            observation.CurrentObjectIndex,
            observation.Baseline.Sequence,
            observation.LatestSequence);
    }

    private void ClearHardRedrawBaseline()
    {
        lock (_lock)
        {
            ClearHardRedrawBaselineUnsafe();
        }
    }

    private void ClearHardRedrawBaselineUnsafe()
        => _hardRedrawBaseline = null;

    private PairRedrawEventBaseline? ConsumeHardRedrawBaseline()
    {
        lock (_lock)
        {
            var baseline = _hardRedrawBaseline;
            ClearHardRedrawBaselineUnsafe();
            return baseline;
        }
    }

    private async Task ExecuteOwnedRedrawAsync(
        PairOwnedObjectSyncCoordinator ownedObjectSyncCoordinator,
        ObjectKind objectKind,
        Guid applicationId,
        CancellationToken token)
    {
        await ownedObjectSyncCoordinator
            .RedrawIfRenderedAsync(objectKind, applicationId, token)
            .ConfigureAwait(false);
    }
}
