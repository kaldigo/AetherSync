using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Services;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairHandler
{
    /// <summary> handles disposal time teardown and best effort external state revert </summary>
    private sealed class PairCleanupService
    {
        private readonly PairHandler _owner;

        public PairCleanupService(PairHandler owner)
        {
            _owner = owner;
        }

        public void RunCleanup()
        {
            // capture last known identity and address before tearing down runtime state
            _owner.SetUploading(false);
            var name = _owner.PlayerName;

            lock (_owner._cleanupGate)
            {
                if (!string.IsNullOrEmpty(name))
                {
                    _owner._lastKnownName = name;
                }

                var currentAddress = _owner.PlayerCharacter;
                if (currentAddress != nint.Zero)
                {
                    _owner._lastKnownAddress = currentAddress;
                }
            }

            var user = _owner.GetPrimaryUserDataSafe();
            var alias = _owner.GetPrimaryAliasOrUidSafe();
            try
            {
                var applicationId = Guid.NewGuid();
                _owner._applicationCancellationTokenSource?.CancelDispose();
                _owner._applicationCancellationTokenSource = null;

                _owner.LogDownloadCancellation("dispose");
                _owner._downloadCancellationTokenSource?.CancelDispose();
                _owner._downloadCancellationTokenSource = null;
                _owner._downloadManager.Dispose();

                if (!string.IsNullOrEmpty(name))
                {
                    _owner.Mediator.Publish(new EventMessage(new Event(name, user, nameof(PairHandler), EventSeverity.Informational, "Disposing User")));
                }

                if (_owner.IsFrameworkUnloading())
                {
                    _owner.Logger.LogWarning("Framework is unloading, skipping disposal for {name} ({user})", name, alias);
                    return;
                }

                if (_owner._lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    // app shutdown path runs revert detached so dispose can finish quickly
                    ScheduleSafeRevertOnDisposal(applicationId, name, alias);
                    return;
                }

                if (string.IsNullOrEmpty(name)
                    || !_owner._dalamudUtil.IsLoggedIn
                    || _owner._dalamudUtil.IsZoning
                    || _owner._dalamudUtil.IsInCutscene)
                {
                    return;
                }


                var releaseTempCollection = true;
                if (!_owner.IsVisible)
                {
                    _owner._ipcManager.Glamourer.RevertByNameAsync(_owner.Logger, name, applicationId).GetAwaiter().GetResult();
                }
                else
                {
                    // when still visible, revert per object kind using cached pair data
                    using var cts = new CancellationTokenSource();
                    cts.CancelAfter(TimeSpan.FromSeconds(60));

                    _owner.Logger.LogInformation("[{applicationId}] CachedData is null {isNull}, contains things: {contains}",
                        applicationId, _owner._cachedData == null, _owner._cachedData?.FileReplacements.Any() ?? false);

                    foreach (var item in _owner._cachedData?.FileReplacements ?? [])
                    {
                        try
                        {
                            _owner.RevertCustomizationDataAsync(item.Key, name, applicationId, cts.Token).GetAwaiter().GetResult();
                        }
                        catch (InvalidOperationException ex)
                        {
                            _owner.Logger.LogWarning(ex, "Failed disposing player (not present anymore?)");
                            releaseTempCollection = false;
                            break;
                        }
                    }

                    if (releaseTempCollection && _owner._ipcManager.Penumbra.APIAvailable)
                    {
                        releaseTempCollection = TryRedrawVisibleActorBeforeCollectionRelease(applicationId, cts.Token, name, alias);
                    }
                }

                if (releaseTempCollection)
                {
                    _owner.ResetPenumbraCollection(reason: nameof(PairHandler.Dispose));
                }
                else
                {
                    _owner.Logger.LogWarning("[{applicationId}] Skipping temp collection removal for {name} ({user}) due to unsafe visible actor cleanup state", applicationId, name, alias);
                }
            }
            catch (Exception ex)
            {
                _owner.Logger.LogWarning(ex, "Error on disposal of {name}", name);
            }
            finally
            {
                _owner._charaHandler?.Dispose();
                _owner._charaHandler = null;
                _owner.PlayerName = null;
                _owner._cachedData = null;
                _owner.LastReceivedCharacterData = null;
                _owner.ResetApplyState();
                _owner._performanceMetricsCache.Clear(_owner.Ident);
            }
        }

        private bool TryRedrawVisibleActorBeforeCollectionRelease(Guid applicationId, CancellationToken token, string name, string alias)
        {
            var handler = _owner._charaHandler;
            if (handler is null || handler.Address == nint.Zero)
            {
                _owner.Logger.LogWarning("[{applicationId}] Cannot redraw {name} ({user}) before temp collection removal: handler unavailable", applicationId, name, alias);
                return false;
            }

            try
            {
                _owner._ipcManager.Penumbra.RedrawAsync(_owner.Logger, handler, applicationId, token).GetAwaiter().GetResult();
                _owner._dalamudUtil.WaitWhileCharacterIsDrawing(_owner.Logger, handler, applicationId, 10000, token).GetAwaiter().GetResult();
                return true;
            }
            catch (OperationCanceledException)
            {
                _owner.Logger.LogWarning("[{applicationId}] Redraw safety step canceled for {name} ({user}), skipping temp collection removal", applicationId, name, alias);
                return false;
            }
            catch (Exception ex)
            {
                _owner.Logger.LogWarning(ex, "[{applicationId}] Redraw safety step failed for {name} ({user}), skipping temp collection removal", applicationId, name, alias);
                return false;
            }
        }

        private void ScheduleSafeRevertOnDisposal(Guid applicationId, string? name, string alias)
        {
            // snapshot cleanup inputs now so async revert does not depend on disposed handler state
            string? cleanupName;
            nint cleanupAddress;
            ushort cleanupObjectIndex;
            lock (_owner._cleanupGate)
            {
                cleanupName = !string.IsNullOrEmpty(name) ? name : _owner._lastKnownName;
                cleanupAddress = _owner._lastKnownAddress;
                cleanupObjectIndex = _owner._lastKnownObjectIndex;
            }

            var cleanupIdent = _owner.Ident;
            var customizeIds = _owner._customizeIds.SnapshotIds();

            if (string.IsNullOrEmpty(cleanupName)
                && cleanupAddress == nint.Zero
                && cleanupObjectIndex == ushort.MaxValue
                && customizeIds.Count == 0)
            {
                return;
            }

            _ = Task.Run(() => SafeRevertOnDisposalAsync(
                applicationId,
                cleanupName,
                cleanupAddress,
                cleanupObjectIndex,
                cleanupIdent,
                customizeIds,
                alias));
        }

        private async Task SafeRevertOnDisposalAsync(
            Guid applicationId,
            string? cleanupName,
            nint cleanupAddress,
            ushort cleanupObjectIndex,
            string cleanupIdent,
            IReadOnlyList<Guid> customizeIds,
            string alias)
        {
            // shutdown revert is best effort and should never throw back into dispose
            try
            {
                if (_owner.IsFrameworkUnloading())
                {
                    return;
                }

                if (!string.IsNullOrEmpty(cleanupName) && _owner._ipcManager.Glamourer.APIAvailable)
                {
                    await _owner._ipcManager.Glamourer.RevertByNameAsync(_owner.Logger, cleanupName, applicationId).ConfigureAwait(false);
                }

                if (_owner._ipcManager.CustomizePlus.APIAvailable && customizeIds.Count > 0)
                {
                    foreach (var customizeId in customizeIds)
                    {
                        await _owner._ipcManager.CustomizePlus.RevertByIdAsync(customizeId).ConfigureAwait(false);
                    }
                }

                var address = cleanupAddress;
                if (address == nint.Zero && cleanupObjectIndex != ushort.MaxValue)
                {
                    address = await _owner._dalamudUtil.RunOnFrameworkThread(() =>
                    {
                        var obj = _owner._dalamudUtil.GetCharacterFromObjectTableByIndex(cleanupObjectIndex);
                        if (obj is not Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter player)
                        {
                            return nint.Zero;
                        }

                        if (!DalamudUtilService.TryGetHashedCID(player, out var hash)
                            || !_owner.IsIdentHash(hash))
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

                if (_owner._ipcManager.CustomizePlus.APIAvailable)
                {
                    await _owner._ipcManager.CustomizePlus.RevertAsync(address).ConfigureAwait(false);
                }

                if (_owner._ipcManager.Heels.APIAvailable)
                {
                    await _owner._ipcManager.Heels.RestoreOffsetForPlayerAsync(address).ConfigureAwait(false);
                }

                if (_owner._ipcManager.Honorific.APIAvailable)
                {
                    await _owner._ipcManager.Honorific.ClearTitleAsync(address).ConfigureAwait(false);
                }

                if (_owner._ipcManager.Moodles.APIAvailable)
                {
                    await _owner.RevertMoodlesAsync(address).ConfigureAwait(false);
                }

                if (_owner._ipcManager.PetNames.APIAvailable)
                {
                    await _owner._ipcManager.PetNames.ClearPlayerData(address).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _owner.Logger.LogDebug(ex, "Failed shutdown cleanup for {name}", cleanupName ?? cleanupIdent);
            }
        }
    }
}
