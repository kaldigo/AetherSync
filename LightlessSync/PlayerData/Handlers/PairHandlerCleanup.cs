using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairHandler
{
    /// <summary> handles disposal time teardown and best effort external state revert </summary>
    private sealed class PairCleanupService(PairHandler owner)
    {
        private readonly Lock _preservedCleanupLock = new();
        private CleanupSnapshot? _preservedCleanup;
        private int _retainedDataCleared;
        private int _runtimeDisposed;

        private readonly record struct CleanupSnapshot(
            string? Name,
            nint Address,
            ushort ObjectIndex,
            string Ident,
            IReadOnlyList<Guid> CustomizeIds,
            IReadOnlyList<PairOwnedObjectCleanupSnapshot> OwnedCleanupSnapshots)
        {
            public bool HasWork
                => !string.IsNullOrEmpty(Name)
                || Address != nint.Zero
                || ObjectIndex != ushort.MaxValue
                || CustomizeIds.Count > 0
                || OwnedCleanupSnapshots.Count > 0;
        }

        public void RunCleanup()
        {
            // capture last known identity and address before tearing down runtime state
            var wasVisible = owner.IsVisible;
            owner.TransitionLifecycleState(PairLifecycleState.Reloading, "dispose");
            owner.SetUploading(false);
            var name = owner.PlayerName;

            lock (owner._cleanupGate)
            {
                if (!string.IsNullOrEmpty(name))
                {
                    owner._lastKnownName = name;
                }

                var currentAddress = owner.PlayerCharacter;
                if (currentAddress != nint.Zero)
                {
                    owner._lastKnownAddress = currentAddress;
                }
            }

            var user = owner.GetPrimaryUserDataSafe();
            var alias = owner.GetPrimaryAliasOrUidSafe();
            var cleanupScheduled = false;
            try
            {
                var applicationId = Guid.NewGuid();
                if (!wasVisible)
                {
                    owner.CancelRuntimeOperations("dispose");
                }

                owner.ClearDownloadState();

                if (!string.IsNullOrEmpty(name))
                {
                    owner.Mediator.Publish(new EventMessage(new Event(name, user, nameof(PairHandler), EventSeverity.Informational, "Disposing User")));
                }

                if (Volatile.Read(ref _retainedDataCleared) != 0)
                {
                    return;
                }

                if (owner.IsPluginUnloadActive() || owner.IsGameFrameworkExiting())
                {
                    owner.DetachPenumbraCollection(collectionRemoved: false);
                    owner.Logger.LogWarning("Framework is unloading, skipping disposal for {name} ({user})", name, alias);
                    return;
                }

                if (owner._lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    owner.DetachPenumbraCollection(collectionRemoved: false);
                    owner.Logger.LogDebug("Application is stopping, skipping disposal IPC for {name} ({user})", name, alias);
                    return;
                }

                if (string.IsNullOrEmpty(name)
                    || !owner._dalamudUtil.IsLoggedIn
                    || owner._dalamudUtil.IsZoning
                    || owner._dalamudUtil.IsInCutscene)
                {
                    return;
                }

                ScheduleDisposalRevertAsync(applicationId, wasVisible, name, alias);
                cleanupScheduled = true;
            }
            catch (Exception ex)
            {
                owner.Logger.LogWarning(ex, "Error on disposal of {name}", name);
            }
            finally
            {
                if (!cleanupScheduled)
                {
                    CompleteRuntimeDisposal();
                }
            }
        }

        private void PreserveCleanupState()
        {
            var cleanup = CaptureCurrentCleanupSnapshot(owner.PlayerName);
            if (!cleanup.HasWork)
            {
                return;
            }

            lock (_preservedCleanupLock)
            {
                _preservedCleanup ??= cleanup;
            }
        }

        public async Task ClearRetainedCharacterDataAsync(string reason, CancellationToken cancellationToken)
        {
            if (owner.TryGetPendingPauseTransition(out var pauseTransition))
            {
                await pauseTransition.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            await owner.CancelRetirementRevert().WaitAsync(cancellationToken).ConfigureAwait(false);
            await owner.StopRuntimeOperationsAsync(reason, cancellationToken).ConfigureAwait(false);
            PreserveCleanupState();
            var localStateCleared = false;
            var cleanupCompleted = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await RevertPreservedStateAsync(cancellationToken).ConfigureAwait(false);

                bool collectionReleased = await owner.ReleasePenumbraCollectionAsync(cancellationToken).ConfigureAwait(false);
                if (!collectionReleased)
                {
                    owner.Logger.LogDebug("Could not remove the temporary collection while clearing {handler}", owner.GetLogIdentifier());
                }

                ClearRetainedCharacterData(reason);
                localStateCleared = true;
                await RequestCleanupRedrawAsync(CancellationToken.None).ConfigureAwait(false);
                cleanupCompleted = collectionReleased;
            }
            finally
            {
                if (!localStateCleared)
                {
                    ClearRetainedCharacterData(reason);
                }

                if (cleanupCompleted)
                {
                    lock (_preservedCleanupLock)
                    {
                        _preservedCleanup = null;
                    }

                    Volatile.Write(ref _retainedDataCleared, 1);
                }
            }
        }

        private Task RevertPreservedStateAsync(CancellationToken cancellationToken)
            => TryGetPreservedCleanup(out var cleanup)
                ? RevertCleanupSnapshotAsync(Guid.NewGuid(), cleanup, cancellationToken)
                : Task.CompletedTask;

        private void ClearRetainedCharacterData(string reason)
        {
            owner.CancelRuntimeOperations(reason);
            owner.ClearDownloadState();
            owner._visibleReplayCoordinator.ClearReplay();
            owner._playerDesiredState.Clear();
            owner._playerApplyState.Clear();
            owner._dataReceivedInDowntime = null;
            owner._lastInboundUpdateType = PairInboundUpdateType.Full;
            owner._lastInboundDeltaHints = Array.Empty<PairInboundDeltaHint>();
            owner._lastAnimationValidationSnapshot = null;
            owner._pendingSnapshotBuilder = null;
            owner._animationPolicy.ClearRetainedState();
            owner.ResetMoodlesSnapshot();
            owner._playerCustomizeId.Clear();
            owner._ownedObjectSyncCoordinator.ClearRetainedState();
            lock (owner._persistentPetModLock)
            {
                owner._persistentPetFileReplacements.Clear();
            }

            lock (owner._collectionGate)
            {
                owner._lastAppliedManipulationCollection = Guid.Empty;
                owner._lastAppliedManipulationData = string.Empty;
                owner._lastAppliedModCollection = Guid.Empty;
                owner._lastAppliedModPaths = null;
            }

            owner.ResetApplyState();
            owner.ResetMissingModCounts();
            owner.LastAppliedDataBytes = -1;
            owner.LastAppliedDataTris = -1;
            owner.LastAppliedApproximateEffectiveTris = -1;
            owner.LastAppliedApproximateVRAMBytes = -1;
            owner.LastAppliedApproximateEffectiveVRAMBytes = -1;
            owner._performanceMetricsCache.Clear(owner.Ident);
        }

        private async Task RequestCleanupRedrawAsync(CancellationToken cancellationToken)
        {
            var handler = owner._charaHandler;
            if (handler is null
                || handler.Address == nint.Zero
                || !owner._ipcManager.Penumbra.APIAvailable)
            {
                return;
            }

            try
            {
                await owner._ipcManager.Penumbra
                    .RedrawDirectAsync(owner.Logger, handler, Guid.NewGuid(), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                owner.Logger.LogDebug(ex, "Final cleanup redraw failed for {handler}", owner.GetLogIdentifier());
            }
        }

        private void ScheduleDisposalRevertAsync(Guid applicationId, bool wasVisible, string name, string alias)
        {
            var usePreservedCleanup = TryGetPreservedCleanup(out var cleanup);
            if (!usePreservedCleanup)
            {
                cleanup = CaptureCurrentCleanupSnapshot(name);
            }

            _ = Task.Run(async () =>
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                try
                {
                    if (!wasVisible || usePreservedCleanup)
                    {
                        await RevertCleanupSnapshotAsync(applicationId, cleanup, cts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        // when still visible, reuse restored state cleanup before releasing the collection
                        await owner.RevertToRestoredAsync(applicationId, cts.Token, "dispose").ConfigureAwait(false);

                        if (owner._ipcManager.Penumbra.APIAvailable)
                        {
                            var redrawOk = await TryRedrawVisibleActorAsync(
                                applicationId,
                                name,
                                alias,
                                "before temp collection removal",
                                cts.Token).ConfigureAwait(false);
                            if (!redrawOk)
                            {
                                return;
                            }
                        }
                    }

                    await owner.ReleasePenumbraCollectionAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    owner.Logger.LogDebug("Async disposal revert timed out for {name} ({user})", name, alias);
                }
                catch (Exception ex)
                {
                    owner.Logger.LogDebug(ex, "Async disposal revert failed for {name} ({user})", name, alias);
                }
                finally
                {
                    CompleteRuntimeDisposal();
                }
            });
        }

        private void CompleteRuntimeDisposal()
        {
            if (Interlocked.Exchange(ref _runtimeDisposed, 1) != 0)
            {
                return;
            }

            if (owner.PenumbraCollectionId != Guid.Empty)
            {
                owner.DetachPenumbraCollection(collectionRemoved: false);
            }

            owner._charaHandler?.Dispose();
            owner._charaHandler = null;
            owner.PlayerName = null;
            owner._playerApplyState.Clear();
            owner.ResetApplyState();
            owner._performanceMetricsCache.Clear(owner.Ident);
            owner._ownedObjectSyncCoordinator.Dispose();
            (owner._animationPolicy as IDisposable)?.Dispose();
            owner._disposeCancellationTokenSource.Dispose();
        }

        private async Task<bool> TryRedrawVisibleActorAsync(
            Guid applicationId,
            string name,
            string alias,
            string reason,
            CancellationToken token)
        {
            var handler = owner._charaHandler;
            if (handler is null || handler.Address == nint.Zero)
            {
                owner.Logger.LogWarning(
                    "[{applicationId}] Cannot redraw {name} ({user}) {reason}: handler unavailable",
                    applicationId,
                    name,
                    alias,
                    reason);
                return false;
            }

            try
            {
                await owner._ipcManager.Penumbra.RedrawAsync(owner.Logger, handler, applicationId, token).ConfigureAwait(false);
                var drawCompleted = await owner._actorDrawReadiness
                    .WaitUntilNotDrawingAsync(
                        owner.Logger,
                        handler,
                        applicationId,
                        ActorDrawReadinessService.ActorDrawWaitOptions.AfterMutation(10000),
                        token)
                    .ConfigureAwait(false);
                if (!drawCompleted)
                {
                    owner.Logger.LogWarning(
                        "[{applicationId}] Redraw did not complete for {name} ({user}) {reason}",
                        applicationId,
                        name,
                        alias,
                        reason);
                    return false;
                }
                return true;
            }
            catch (OperationCanceledException)
            {
                owner.Logger.LogWarning(
                    "[{applicationId}] Redraw was canceled for {name} ({user}) {reason}",
                    applicationId,
                    name,
                    alias,
                    reason);
                return false;
            }
            catch (Exception ex)
            {
                owner.Logger.LogWarning(
                    ex,
                    "[{applicationId}] Redraw failed for {name} ({user}) {reason}",
                    applicationId,
                    name,
                    alias,
                    reason);
                return false;
            }
        }

        private CleanupSnapshot CaptureCurrentCleanupSnapshot(string? currentName)
        {
            // snapshot cleanup inputs now so async revert does not depend on mutable runtime state
            string? cleanupName;
            nint cleanupAddress;
            ushort cleanupObjectIndex;
            lock (owner._cleanupGate)
            {
                cleanupName = !string.IsNullOrEmpty(currentName) ? currentName : owner._lastKnownName;
                cleanupAddress = owner._lastKnownAddress;
                cleanupObjectIndex = owner._lastKnownObjectIndex;
            }

            var cleanupIdent = owner.Ident;
            var ownedCleanupSnapshots = owner._ownedObjectSyncCoordinator.SnapshotCleanupStates();
            var customizeIds = owner._playerCustomizeId.SnapshotIds();
            foreach (var ownedSnapshot in ownedCleanupSnapshots)
            {
                if (ownedSnapshot.CustomizeId.HasValue)
                {
                    customizeIds.Add(ownedSnapshot.CustomizeId.Value);
                }
            }

            customizeIds = customizeIds.Distinct().ToList();

            return new CleanupSnapshot(
                cleanupName,
                cleanupAddress,
                cleanupObjectIndex,
                cleanupIdent,
                customizeIds,
                ownedCleanupSnapshots);
        }

        private bool TryGetPreservedCleanup(out CleanupSnapshot cleanup)
        {
            lock (_preservedCleanupLock)
            {
                if (_preservedCleanup is not { } preserved)
                {
                    cleanup = default;
                    return false;
                }

                cleanup = preserved;
                return true;
            }
        }

        private async Task RevertCleanupSnapshotAsync(
            Guid applicationId,
            CleanupSnapshot cleanup,
            CancellationToken cancellationToken = default)
        {
            if (owner.IsPluginUnloadActive() || owner.IsGameFrameworkExiting())
            {
                return;
            }

            var address = await ResolveCleanupAddressAsync(cleanup, cancellationToken).ConfigureAwait(false);
            if (address != nint.Zero && owner._ipcManager.Heels.APIAvailable)
            {
                await TryCleanupStepAsync(
                    "heels offset",
                    () => owner._ipcManager.Heels.RestoreOffsetForPlayerAsync(address, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }

            if (!string.IsNullOrEmpty(cleanup.Name) && owner._ipcManager.Glamourer.APIAvailable)
            {
                await TryCleanupStepAsync(
                    "player Glamourer state",
                    () => owner._ipcManager.Glamourer.RevertByNameAsync(
                        owner.Logger,
                        cleanup.Name,
                        applicationId,
                        cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }

            if (owner._ipcManager.Glamourer.APIAvailable)
            {
                foreach (var ownedSnapshot in cleanup.OwnedCleanupSnapshots)
                {
                    if (!ownedSnapshot.HasGlamourerData || string.IsNullOrWhiteSpace(ownedSnapshot.LastKnownName))
                    {
                        continue;
                    }

                    await TryCleanupStepAsync(
                        $"{ownedSnapshot.ObjectKind} Glamourer state",
                        () => owner._ipcManager.Glamourer.RevertByNameAsync(
                            owner.Logger,
                            ownedSnapshot.LastKnownName,
                            applicationId,
                            cancellationToken),
                        cancellationToken).ConfigureAwait(false);
                }
            }

            if (owner._ipcManager.CustomizePlus.APIAvailable)
            {
                foreach (var customizeId in cleanup.CustomizeIds)
                {
                    await TryCleanupStepAsync(
                        "Customize+ state",
                        () => owner._ipcManager.CustomizePlus.RevertByIdAsync(customizeId, cancellationToken),
                        cancellationToken).ConfigureAwait(false);
                }
            }

            if (address == nint.Zero)
            {
                return;
            }

            if (owner._ipcManager.CustomizePlus.APIAvailable)
            {
                await TryCleanupStepAsync(
                    "player Customize+ state",
                    () => owner._ipcManager.CustomizePlus.RevertAsync(address, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }

            if (owner._ipcManager.Honorific.APIAvailable)
            {
                await TryCleanupStepAsync(
                    "title state",
                    () => owner._ipcManager.Honorific.ClearTitleAsync(address, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }

            if (owner._ipcManager.Moodles.APIAvailable)
            {
                await TryCleanupStepAsync(
                    "Moodles state",
                    () => owner.RevertMoodlesAsync(address, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }

            if (owner._ipcManager.PetNames.APIAvailable)
            {
                await TryCleanupStepAsync(
                    "pet name state",
                    () => owner._ipcManager.PetNames.ClearPlayerData(address, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task<nint> ResolveCleanupAddressAsync(CleanupSnapshot cleanup, CancellationToken cancellationToken)
        {
            try
            {
                return await owner._dalamudUtil.RunOnFrameworkThread(() =>
                {
                    if (cleanup.Address != nint.Zero
                        && owner._dalamudUtil.TryGetHashedCIDFromAddress(cleanup.Address, out var addressHash)
                        && owner.IsIdentHash(addressHash))
                    {
                        return cleanup.Address;
                    }

                    if (cleanup.ObjectIndex != ushort.MaxValue
                        && owner._dalamudUtil.TryGetCharacterAddressByObjectIndex(cleanup.ObjectIndex, out var indexedAddress)
                        && owner._dalamudUtil.TryGetHashedCIDFromAddress(indexedAddress, out var indexHash)
                        && owner.IsIdentHash(indexHash))
                    {
                        return indexedAddress;
                    }

                    return nint.Zero;
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                owner.Logger.LogDebug(ex, "Failed resolving cleanup target for {name}", cleanup.Name ?? cleanup.Ident);
                return nint.Zero;
            }
        }

        private async Task TryCleanupStepAsync(string step, Func<Task> action, CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await action().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                owner.Logger.LogDebug(ex, "Failed cleanup step {step} for {handler}", step, owner.GetLogIdentifier());
            }
        }
    }
}
