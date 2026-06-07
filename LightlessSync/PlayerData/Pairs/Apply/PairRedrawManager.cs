using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using ApiCharacterData = LightlessSync.API.Data.CharacterData;

namespace LightlessSync.PlayerData.Pairs;

internal readonly record struct PairRedrawQueueResult(
    bool QueuedModFileRedraw,
    bool QueuedSoftReapply,
    bool QueuedHardRedraw);

/// <summary> owns redraw intent merge and execution for one pair runtime </summary>
internal sealed class PairRedrawManager(
    ILogger logger,
    IpcManager ipcManager,
    DalamudUtilService dalamudUtil)
{
    private const int DeferredTextureReapplyFrames = 5;
    private readonly Lock _lock = new();
    private int _playerQueuedRedrawDepth;
    private PairRedrawDecision _nextApplyPlayerRedraw = PairRedrawDecision.None;
    private PairRedrawDecision _queuedPlayerRedraw = PairRedrawDecision.None;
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
                return _nextApplyPlayerRedraw != PairRedrawDecision.None;
            }
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _nextApplyPlayerRedraw = PairRedrawDecision.None;
            _playerQueuedRedrawDepth = 0;
            _queuedPlayerRedraw = PairRedrawDecision.None;
            _queuedMinionOrMountRedraw = false;
            _queuedPetRedraw = false;
            _queuedCompanionRedraw = false;
            _queuedFashionAccessoryRedraw = false;
        }
    }

    public void BeginPlayerScope()
    {
        lock (_lock)
        {

            _playerQueuedRedrawDepth++;
        }
    }

    public void AbortPlayerScope()
    {
        lock (_lock)
        {
            if (_playerQueuedRedrawDepth > 0)
            {
                _playerQueuedRedrawDepth--;
            }

            if (_playerQueuedRedrawDepth > 0)
            {
                return;
            }

            _queuedPlayerRedraw = PairRedrawDecision.None;
            _queuedMinionOrMountRedraw = false;
            _queuedPetRedraw = false;
            _queuedCompanionRedraw = false;
            _queuedFashionAccessoryRedraw = false;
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
            if (decision > _nextApplyPlayerRedraw)
            {
                _nextApplyPlayerRedraw = decision;
            }
        }
    }

    public PairRedrawDecision QueuePendingPlayerRedraw(PairApplyChangeSet changeSet)
    {
        lock (_lock)
        {
            if (_nextApplyPlayerRedraw == PairRedrawDecision.None
                || !changeSet.UpdatedData.TryGetValue(ObjectKind.Player, out _))
            {
                return PairRedrawDecision.None;
            }

            var decision = _nextApplyPlayerRedraw;
            _nextApplyPlayerRedraw = PairRedrawDecision.None;
            QueuePlayerDeferredRedrawUnsafe(decision);
            return decision;
        }
    }

    public PairRedrawQueueResult QueueModRedraws(
        ApiCharacterData previousData,
        PairApplyChangeSet changeSet,
        PlayerRealizationRequest realization)
    {
        var queuedSoftReapply = false;
        var queuedHardRedraw = false;
        var queuedModFileRedraw = false;

        foreach (var entry in changeSet.UpdatedData)
        {
            var redrawDecision = PairRedrawDecision.None;
            if (entry.Changes.Has(PlayerChanges.ModFiles))
            {
                redrawDecision = ResolveModRedrawDecision(previousData, realization, entry.ObjectKind);
                if (redrawDecision != PairRedrawDecision.None)
                {
                    queuedModFileRedraw = true;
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
            }

            if (redrawDecision == PairRedrawDecision.None)
            {
                continue;
            }

            lock (_lock)
            {
                QueuePlayerDeferredRedrawUnsafe(redrawDecision);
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

        return new PairRedrawQueueResult(queuedModFileRedraw, queuedSoftReapply, queuedHardRedraw);
    }

    public async Task<PairRedrawDecision> CompletePlayerScopeAsync(
        GameObjectHandler handler,
        PairOwnedObjectSyncCoordinator ownedObjectSyncCoordinator,
        Guid applicationId,
        bool applyCompletedSuccessfully,
        CancellationToken token)
    {
        if (!TryTakeQueuedRedraws(
                applyCompletedSuccessfully,
                out var playerDecision,
                out var redrawMinionOrMount,
                out var redrawPet,
                out var redrawCompanion,
                out var redrawFashionAccessory))
        {
            return PairRedrawDecision.None;
        }

        if (playerDecision != PairRedrawDecision.None)
        {
            await ExecutePlayerRedrawAsync(handler, playerDecision, applicationId, token).ConfigureAwait(false);
        }

        if (redrawMinionOrMount)
        {
            await ExecuteOwnedRedrawAsync(ownedObjectSyncCoordinator, ObjectKind.MinionOrMount, applicationId, token).ConfigureAwait(false);
        }

        if (redrawPet)
        {
            await ExecuteOwnedRedrawAsync(ownedObjectSyncCoordinator, ObjectKind.Pet, applicationId, token).ConfigureAwait(false);
        }

        if (redrawCompanion)
        {
            await ExecuteOwnedRedrawAsync(ownedObjectSyncCoordinator, ObjectKind.Companion, applicationId, token).ConfigureAwait(false);
        }

        if (redrawFashionAccessory)
        {
            await ExecuteOwnedRedrawAsync(ownedObjectSyncCoordinator, ObjectKind.FashionAccessory, applicationId, token).ConfigureAwait(false);
        }

        return playerDecision;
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

    private void QueuePlayerDeferredRedrawUnsafe(PairRedrawDecision decision)
    {
        if (decision > _queuedPlayerRedraw)
        {
            _queuedPlayerRedraw = decision;
        }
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

    private bool TryTakeQueuedRedraws(
        bool applyCompletedSuccessfully,
        out PairRedrawDecision playerDecision,
        out bool redrawMinionOrMount,
        out bool redrawPet,
        out bool redrawCompanion,
        out bool redrawFashionAccessory)
    {
        lock (_lock)
        {
            if (_playerQueuedRedrawDepth > 0)
            {
                _playerQueuedRedrawDepth--;
            }

            if (_playerQueuedRedrawDepth > 0)
            {
                playerDecision = PairRedrawDecision.None;
                redrawMinionOrMount = false;
                redrawPet = false;
                redrawCompanion = false;
                redrawFashionAccessory = false;
                return false;
            }

            if (!applyCompletedSuccessfully)
            {
                _queuedPlayerRedraw = PairRedrawDecision.None;
                _queuedMinionOrMountRedraw = false;
                _queuedPetRedraw = false;
                _queuedCompanionRedraw = false;
                _queuedFashionAccessoryRedraw = false;
                playerDecision = PairRedrawDecision.None;
                redrawMinionOrMount = false;
                redrawPet = false;
                redrawCompanion = false;
                redrawFashionAccessory = false;
                return false;
            }

            playerDecision = _queuedPlayerRedraw;
            redrawMinionOrMount = _queuedMinionOrMountRedraw;
            redrawPet = _queuedPetRedraw;
            redrawCompanion = _queuedCompanionRedraw;
            redrawFashionAccessory = _queuedFashionAccessoryRedraw;
            _queuedPlayerRedraw = PairRedrawDecision.None;
            _queuedMinionOrMountRedraw = false;
            _queuedPetRedraw = false;
            _queuedCompanionRedraw = false;
            _queuedFashionAccessoryRedraw = false;
            return playerDecision != PairRedrawDecision.None
                || redrawMinionOrMount
                || redrawPet
                || redrawCompanion
                || redrawFashionAccessory;
        }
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
                await ipcManager.Penumbra.RedrawDirectAsync(logger, handler, applicationId, token).ConfigureAwait(false);
                break;
            case PairRedrawDecision.DeferredSoftReapply:
                await dalamudUtil.WaitForFrameworkFramesAsync(DeferredTextureReapplyFrames, token).ConfigureAwait(false);
                await ipcManager.Glamourer.ReapplyDirectAsync(logger, handler, applicationId, token).ConfigureAwait(false);
                break;
            case PairRedrawDecision.SoftReapply:
                await ipcManager.Glamourer.ReapplyDirectAsync(logger, handler, applicationId, token).ConfigureAwait(false);
                break;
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
