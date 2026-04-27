using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Services;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairHandler
{
    /// <summary> handles disposal time teardown and best effort external state revert </summary>
    private sealed class PairCleanupService(PairHandler owner)
    {
        private readonly record struct DisposalCleanupSnapshot(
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
            try
            {
                var applicationId = Guid.NewGuid();
                owner._visibleReplayCoordinator.CancelInFlightReplay();
                owner._applicationCancellationTokenSource?.CancelDispose();
                owner._applicationCancellationTokenSource = null;

                owner.LogDownloadCancellation("dispose");
                owner._downloadCancellationTokenSource?.CancelDispose();
                owner._downloadCancellationTokenSource = null;
                owner.ClearDownloadState();

                if (!string.IsNullOrEmpty(name))
                {
                    owner.Mediator.Publish(new EventMessage(new Event(name, user, nameof(PairHandler), EventSeverity.Informational, "Disposing User")));
                }

                if (owner.IsGameFrameworkDestroying())
                {
                    owner.Logger.LogWarning("Framework is unloading, skipping disposal for {name} ({user})", name, alias);
                    return;
                }

                if (owner._lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    // app shutdown path runs revert detached so dispose can finish quickly
                    ScheduleSafeRevertOnDisposal(applicationId, CaptureDisposalCleanupSnapshot(name));
                    return;
                }

                if (string.IsNullOrEmpty(name)
                    || !owner._dalamudUtil.IsLoggedIn
                    || owner._dalamudUtil.IsZoning
                    || owner._dalamudUtil.IsInCutscene)
                {
                    return;
                }


                var releaseTempCollection = true;
                if (!wasVisible)
                {
                    SafeRevertOnDisposalAsync(applicationId, CaptureDisposalCleanupSnapshot(name)).GetAwaiter().GetResult();
                }
                else
                {
                    // when still visible, revert using the same cleanup shit as pause lol
                    using var cts = new CancellationTokenSource();
                    cts.CancelAfter(TimeSpan.FromSeconds(60));
                    owner.RevertToRestoredAsync(applicationId, cts.Token).GetAwaiter().GetResult();

                    if (releaseTempCollection && owner._ipcManager.Penumbra.APIAvailable)
                    {
                        releaseTempCollection = TryRedrawVisibleActorBeforeCollectionRelease(applicationId, cts.Token, name, alias);
                    }
                }

                if (releaseTempCollection)
                {
                    owner.ResetPenumbraCollection();
                }
                else
                {
                    owner.Logger.LogWarning("[{applicationId}] Skipping temp collection removal for {name} ({user}) due to unsafe visible actor cleanup state", applicationId, name, alias);
                }
            }
            catch (Exception ex)
            {
                owner.Logger.LogWarning(ex, "Error on disposal of {name}", name);
            }
            finally
            {
                owner._charaHandler?.Dispose();
                owner._charaHandler = null;
                owner.PlayerName = null;
                owner._playerApplyState.Clear();
                owner.ResetApplyState();
                owner._performanceMetricsCache.Clear(owner.Ident);
            }
        }

        private bool TryRedrawVisibleActorBeforeCollectionRelease(Guid applicationId, CancellationToken token, string name, string alias)
        {
            var handler = owner._charaHandler;
            if (handler is null || handler.Address == nint.Zero)
            {
                owner.Logger.LogWarning("[{applicationId}] Cannot redraw {name} ({user}) before temp collection removal: handler unavailable", applicationId, name, alias);
                return false;
            }

            try
            {
                owner._ipcManager.Penumbra.RedrawAsync(owner.Logger, handler, applicationId, token).GetAwaiter().GetResult();
                var drawCompleted = owner._dalamudUtil.WaitWhileCharacterIsDrawing(owner.Logger, handler, applicationId, 10000, token).GetAwaiter().GetResult();
                if (!drawCompleted)
                {
                    owner.Logger.LogWarning("[{applicationId}] Redraw safety draw wait did not complete for {name} ({user}), skipping temp collection removal", applicationId, name, alias);
                    return false;
                }
                return true;
            }
            catch (OperationCanceledException)
            {
                owner.Logger.LogWarning("[{applicationId}] Redraw safety step canceled for {name} ({user}), skipping temp collection removal", applicationId, name, alias);
                return false;
            }
            catch (Exception ex)
            {
                owner.Logger.LogWarning(ex, "[{applicationId}] Redraw safety step failed for {name} ({user}), skipping temp collection removal", applicationId, name, alias);
                return false;
            }
        }

        private DisposalCleanupSnapshot CaptureDisposalCleanupSnapshot(string? currentName)
        {
            // snapshot cleanup inputs now so async revert does not depend on disposed handler state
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

            return new DisposalCleanupSnapshot(
                cleanupName,
                cleanupAddress,
                cleanupObjectIndex,
                cleanupIdent,
                customizeIds,
                ownedCleanupSnapshots);
        }

        private void ScheduleSafeRevertOnDisposal(Guid applicationId, DisposalCleanupSnapshot cleanup)
        {
            if (!cleanup.HasWork)
            {
                return;
            }

            _ = Task.Run(() => SafeRevertOnDisposalAsync(
                applicationId,
                cleanup));
        }

        private async Task SafeRevertOnDisposalAsync(
            Guid applicationId,
            DisposalCleanupSnapshot cleanup)
        {
            // shutdown revert is best effort and should never throw back into dispose
            try
            {
                if (owner.IsGameFrameworkDestroying())
                {
                    return;
                }

                if (!string.IsNullOrEmpty(cleanup.Name) && owner._ipcManager.Glamourer.APIAvailable)
                {
                    await owner._ipcManager.Glamourer.RevertByNameAsync(owner.Logger, cleanup.Name, applicationId).ConfigureAwait(false);
                }

                if (owner._ipcManager.Glamourer.APIAvailable)
                {
                    foreach (var ownedSnapshot in cleanup.OwnedCleanupSnapshots)
                    {
                        if (!ownedSnapshot.HasGlamourerData || string.IsNullOrWhiteSpace(ownedSnapshot.LastKnownName))
                        {
                            continue;
                        }

                        await owner._ipcManager.Glamourer
                            .RevertByNameAsync(owner.Logger, ownedSnapshot.LastKnownName, applicationId)
                            .ConfigureAwait(false);
                    }
                }

                if (owner._ipcManager.CustomizePlus.APIAvailable && cleanup.CustomizeIds.Count > 0)
                {
                    foreach (var customizeId in cleanup.CustomizeIds)
                    {
                        await owner._ipcManager.CustomizePlus.RevertByIdAsync(customizeId).ConfigureAwait(false);
                    }
                }

                var address = cleanup.Address;
                if (address == nint.Zero && cleanup.ObjectIndex != ushort.MaxValue)
                {
                    address = await owner._dalamudUtil.RunOnFrameworkThread(() =>
                    {
                        var obj = owner._dalamudUtil.GetCharacterFromObjectTableByIndex(cleanup.ObjectIndex);
                        if (obj is not Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter player)
                        {
                            return nint.Zero;
                        }

                        if (!DalamudUtilService.TryGetHashedCID(player, out var hash)
                            || !owner.IsIdentHash(hash))
                        {
                            return nint.Zero;
                        }

                        return player.Address;
                    }).ConfigureAwait(false);
                }

                if (address == nint.Zero)
                {
                    return;
                }

                if (owner._ipcManager.CustomizePlus.APIAvailable)
                {
                    await owner._ipcManager.CustomizePlus.RevertAsync(address).ConfigureAwait(false);
                }

                if (owner._ipcManager.Heels.APIAvailable)
                {
                    await owner._ipcManager.Heels.RestoreOffsetForPlayerAsync(address).ConfigureAwait(false);
                }

                if (owner._ipcManager.Honorific.APIAvailable)
                {
                    await owner._ipcManager.Honorific.ClearTitleAsync(address).ConfigureAwait(false);
                }

                if (owner._ipcManager.Moodles.APIAvailable)
                {
                    await owner.RevertMoodlesAsync(address).ConfigureAwait(false);
                }

                if (owner._ipcManager.PetNames.APIAvailable)
                {
                    await owner._ipcManager.PetNames.ClearPlayerData(address).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                owner.Logger.LogDebug(ex, "Failed detached cleanup for {name}", cleanup.Name ?? cleanup.Ident);
            }
        }
    }
}
