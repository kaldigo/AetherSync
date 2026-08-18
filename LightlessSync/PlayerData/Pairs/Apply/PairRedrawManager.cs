using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using ApiCharacterData = LightlessSync.API.Data.CharacterData;

namespace LightlessSync.PlayerData.Pairs;

internal readonly record struct PairRedrawQueueResult(
    bool RequiresRedrawBeforeCommit,
    bool QueuedSoftReapply,
    bool QueuedHardRedraw);

/// <summary> owns redraw intent merge and execution for one pair runtime </summary>
internal sealed class PairRedrawManager(
    ILogger logger,
    IpcManager ipcManager,
    DalamudUtilService dalamudUtil,
    PairRedrawEventTracker redrawEventTracker)
{
    private readonly record struct QueuedRedraws(
        PairRedrawDecision PlayerDecision,
        bool MinionOrMount,
        bool Pet,
        bool Companion,
        bool FashionAccessory);

    private const int DeferredTextureReapplyFrames = 5;
    private readonly Lock _lock = new();
    private readonly PairPlayerRedrawState _playerState = new();
    private PairRedrawEventBaseline? _hardRedrawBaseline;
    private bool _queuedMinionOrMountRedraw;
    private bool _queuedPetRedraw;
    private bool _queuedCompanionRedraw;
    private bool _queuedFashionAccessoryRedraw;

    public bool HasPendingNextApplyPlayerRedraw
    {
        get
        {
            lock (_lock)
            {
                return _playerState.HasPendingNextApply;
            }
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _playerState.Reset();
            ClearQueuedOwnedRedrawsUnsafe();
            ClearHardRedrawBaselineUnsafe();
        }
    }

    public void BeginPlayerScope()
    {
        lock (_lock)
        {
            if (_playerState.BeginScope())
            {
                ClearHardRedrawBaselineUnsafe();
            }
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
            var completion = _playerState.PrepareCompletion(succeeded: false);
            if (!completion.IsFinal)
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

    public PairRedrawDecision QueuePendingPlayerRedraw(PairApplyChangeSet changeSet)
    {
        lock (_lock)
        {
            if (!changeSet.UpdatedData.TryGetValue(ObjectKind.Player, out var playerChanges))
            {
                return PairRedrawDecision.None;
            }

            return _playerState.QueuePending(playerChanges);
        }
    }

    public PairRedrawQueueResult QueueModRedraws(
        ApiCharacterData previousData,
        PairApplyChangeSet changeSet,
        PlayerRealizationRequest realization)
    {
        var queuedSoftReapply = false;
        var queuedHardRedraw = false;
        var requiresRedrawBeforeCommit = false;

        foreach (var entry in changeSet.UpdatedData)
        {
            var redrawDecision = PairRedrawDecision.None;
            if (entry.Changes.Has(PlayerChanges.ModFiles))
            {
                redrawDecision = ResolveModRedrawDecision(previousData, realization, entry.ObjectKind);
                if (redrawDecision != PairRedrawDecision.None)
                {
                    requiresRedrawBeforeCommit = true;
                }
            }

            if (entry.ObjectKind != ObjectKind.Player)
            {
                if (redrawDecision == PairRedrawDecision.None)
                {
                    continue;
                }

                lock (_lock)
                {
                    QueueOwnedDeferredRedrawUnsafe(entry.ObjectKind);
                }

                queuedHardRedraw = true;
                continue;
            }

            if (redrawDecision != PairRedrawDecision.HardRedraw && entry.Changes.Has(PlayerChanges.ModManip))
            {
                redrawDecision = PairRedrawDecision.HardRedraw;
                requiresRedrawBeforeCommit = true;
            }

            if (redrawDecision == PairRedrawDecision.None)
            {
                continue;
            }

            lock (_lock)
            {
                _playerState.QueueModChange(redrawDecision, entry.Changes);
            }

            if (redrawDecision == PairRedrawDecision.HardRedraw)
            {
                queuedHardRedraw = true;
            }
            else
            {
                queuedSoftReapply = true;
            }
        }

        lock (_lock)
        {
            requiresRedrawBeforeCommit |= _playerState.HasQueuedRedraw;
        }

        return new PairRedrawQueueResult(requiresRedrawBeforeCommit, queuedSoftReapply, queuedHardRedraw);
    }

    public async Task<PairRedrawDecision> CompletePlayerScopeAsync(
        GameObjectHandler handler,
        PairOwnedObjectSyncCoordinator ownedObjectSyncCoordinator,
        Guid applicationId,
        bool applyCompletedSuccessfully,
        CancellationToken token)
    {
        if (!TryPrepareQueuedRedraws(applyCompletedSuccessfully, out var redraws))
        {
            return PairRedrawDecision.None;
        }

        try
        {
            if (redraws.PlayerDecision != PairRedrawDecision.None)
            {
                using (OperationTimingProfile.MeasureCurrent("redraw.player"))
                {
                    await ExecutePlayerRedrawAsync(handler, redraws.PlayerDecision, applicationId, token).ConfigureAwait(false);
                }
            }
            else
            {
                ClearHardRedrawBaseline();
            }

            using (OperationTimingProfile.MeasureCurrent("redraw.owned"))
            {
                if (redraws.MinionOrMount)
                {
                    await ExecuteOwnedRedrawAsync(ownedObjectSyncCoordinator, ObjectKind.MinionOrMount, applicationId, token).ConfigureAwait(false);
                }

                if (redraws.Pet)
                {
                    await ExecuteOwnedRedrawAsync(ownedObjectSyncCoordinator, ObjectKind.Pet, applicationId, token).ConfigureAwait(false);
                }

                if (redraws.Companion)
                {
                    await ExecuteOwnedRedrawAsync(ownedObjectSyncCoordinator, ObjectKind.Companion, applicationId, token).ConfigureAwait(false);
                }

                if (redraws.FashionAccessory)
                {
                    await ExecuteOwnedRedrawAsync(ownedObjectSyncCoordinator, ObjectKind.FashionAccessory, applicationId, token).ConfigureAwait(false);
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

    private static PairRedrawDecision ResolveModRedrawDecision(
        ApiCharacterData previousData,
        PlayerRealizationRequest realization,
        ObjectKind objectKind)
    {
        previousData.FileReplacements.TryGetValue(objectKind, out var previousReplacements);
        if (!realization.TryGetFileReplacements(objectKind, out var currentReplacements))
        {
            return PairRedrawDecision.None;
        }

        var changedEntries = EnumerateChangedFileReplacementEntries(previousReplacements, currentReplacements).ToArray();
        if (PairRedrawPathRules.HasFullRedrawPath(changedEntries))
        {
            return PairRedrawDecision.HardRedraw;
        }

        if (objectKind == ObjectKind.Player
            && PairRedrawPathRules.HasTextureOrMaterialOnlyPath(changedEntries))
        {
            return PairRedrawDecision.DeferredSoftReapply;
        }

        return PairRedrawDecision.SoftReapply;
    }

    private static IEnumerable<FileReplacementData> EnumerateChangedFileReplacementEntries(
        IReadOnlyCollection<FileReplacementData>? previousReplacements,
        IReadOnlyCollection<FileReplacementData>? currentReplacements)
    {
        var comparer = FileReplacementDataComparer.Instance;
        var previous = previousReplacements ?? Array.Empty<FileReplacementData>();
        var current = currentReplacements ?? Array.Empty<FileReplacementData>();
        return previous.Except(current, comparer).Concat(current.Except(previous, comparer));
    }

    private void QueueOwnedDeferredRedrawUnsafe(ObjectKind objectKind)
    {
        switch (objectKind)
        {
            case ObjectKind.MinionOrMount:
                _queuedMinionOrMountRedraw = true;
                break;
            case ObjectKind.Pet:
                _queuedPetRedraw = true;
                break;
            case ObjectKind.Companion:
                _queuedCompanionRedraw = true;
                break;
            case ObjectKind.FashionAccessory:
                _queuedFashionAccessoryRedraw = true;
                break;
        }
    }

    private bool TryPrepareQueuedRedraws(bool applyCompletedSuccessfully, out QueuedRedraws redraws)
    {
        lock (_lock)
        {
            var completion = _playerState.PrepareCompletion(applyCompletedSuccessfully);
            if (!completion.IsFinal)
            {
                redraws = default;
                return false;
            }

            if (!completion.Succeeded)
            {
                ClearQueuedOwnedRedrawsUnsafe();
                ClearHardRedrawBaselineUnsafe();
                redraws = default;
                return false;
            }

            redraws = new QueuedRedraws(
                completion.Decision,
                _queuedMinionOrMountRedraw,
                _queuedPetRedraw,
                _queuedCompanionRedraw,
                _queuedFashionAccessoryRedraw);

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
        _queuedMinionOrMountRedraw = false;
        _queuedPetRedraw = false;
        _queuedCompanionRedraw = false;
        _queuedFashionAccessoryRedraw = false;
    }

    private async Task ExecutePlayerRedrawAsync(
        GameObjectHandler handler,
        PairRedrawDecision redrawDecision,
        Guid applicationId,
        CancellationToken token)
    {
        switch (redrawDecision)
        {
            case PairRedrawDecision.HardRedraw:
                var baseline = ConsumeHardRedrawBaseline();
                if (baseline is not { } captured)
                {
                    logger.LogTrace("[{applicationId}] HardRedraw proceeding: no Penumbra redraw event baseline captured", applicationId);
                    using (OperationTimingProfile.MeasureCurrent("redraw.penumbra"))
                    {
                        await ipcManager.Penumbra.RedrawAsync(logger, handler, applicationId, token).ConfigureAwait(false);
                    }

                    break;
                }

                using (OperationTimingProfile.MeasureCurrent("redraw.penumbra"))
                {
                    await ipcManager.Penumbra.RedrawIfNeededAsync(
                        logger,
                        handler,
                        applicationId,
                        () =>
                        {
                            using (OperationTimingProfile.MeasureCurrent("redraw.hard_decision"))
                            {
                                return ShouldIssueHardRedraw(captured, handler, applicationId);
                            }
                        },
                        token).ConfigureAwait(false);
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
                    if (!await ipcManager.Glamourer.ReapplyDirectAsync(logger, handler, applicationId, token).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException("Glamourer could not reapply the pair actor.");
                    }
                }
                break;
        }
    }

    private bool ShouldIssueHardRedraw(
        PairRedrawEventBaseline baseline,
        GameObjectHandler handler,
        Guid applicationId)
    {
        var observation = redrawEventTracker.ObserveRedrawAfter(baseline, handler);
        if (observation.HasEventAfterBaseline)
        {
            LogHardRedrawSkipped(handler, applicationId, observation, "already recorded");
            OperationTimingProfile.CountCurrent("redraw.hard_skipped");
            return false;
        }

        logger.LogDebug(
            "[{applicationId}] HardRedraw fallback: no usable Penumbra redraw event observed, issuing Lightless hard redraw ({handler}, status={Status}, baselineAddress={BaselineAddress:X}, baselineIndex={BaselineIndex}, currentAddress={CurrentAddress:X}, currentIndex={CurrentIndex}, baselineSeq={BaselineSequence}, latestSeq={LatestSequence})",
            applicationId,
            handler,
            observation.Status,
            baseline.Address,
            baseline.ObjectIndex,
            observation.CurrentAddress,
            observation.CurrentObjectIndex,
            baseline.Sequence,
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
