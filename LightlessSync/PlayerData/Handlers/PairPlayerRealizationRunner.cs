using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairHandler
{
    /// <summary>
    /// The runner performs one realization attempt and returns its result.
    ///
    /// Realization is the whole enchilada: it attempts to take one desired character
    /// state snapshot and make it reality ("realizing" it). That includes resolving
    /// file replacements, downloading files, performing texture/model optimization,
    /// invoking the various sync plugin IPCs, managing the pair's Penumbra collection,
    /// performing any required redraws, and reporting which fields were applied,
    /// deferred, or require another attempt.
    ///
    /// See <see cref="PairPlayerRealizationResult"/> for the realization outcomes.
    ///
    /// An attempt is "superseded" when its desired state input no longer matches
    /// the reconciler's latest desired state (such as a new character update arriving).
    /// Being superseded doesn't mean every part of the attempt is interrupted.
    /// The active attempt has separate cancellation controls for preparation
    /// and apply. The reconciler decides which work, if any, should be canceled.
    ///
    /// A concrete example is an initial full snapshot followed by an Honorific update
    /// while files are downloading. The Honorific change supersedes the attempt, but
    /// does not invalidate its asset preparation, so the reconciler allows downloads
    /// and other preparation work to continue. Once preparation finishes, the runner
    /// asks the reconciler for permission to begin live apply. If the attempt remains
    /// superseded, the reconciler refuses and the runner stops without applying the
    /// stale snapshot.
    ///
    /// The reconciler also checks for superseded attempts when accepting the final
    /// result, so a stale result can't be acknowledged.
    /// </summary>
    private sealed class PairPlayerRealizationRunner(PairHandler host, PairPlayerReconciler reconciler)
    {
        private int _performanceMetricsDirty = 1;

        public DateTime? LastApplyAttemptAt { get; private set; }

        public DateTime? LastSuccessfulApplyAt { get; private set; }

        public int MissingCriticalMods { get; private set; }

        public int MissingNonCriticalMods { get; private set; }

        public int MissingForbiddenMods { get; private set; }

        public int MissingInvalidMods { get; private set; }

        private readonly record struct PreparedPlayerState(
            CharacterSyncSnapshot Snapshot,
            Dictionary<(string GamePath, string? Hash), string> ModdedPaths,
            PairPostApplyOptimization PostApplyOptimization,
            PulsarPreparationResult PulsarPreparation,
            PlayerPerformanceMeasurement? PerformanceMeasurement);

        /// <summary>
        /// A method receiving this candidate as a parameter must confirm the candidate
        /// is still active/valid before doing anything with it.
        /// </summary>
        private readonly record struct PlayerApplyCandidate(GameObjectHandler Handler, CancellationToken Token);

        public async Task<PairPlayerRealizationResult> RunAsync(ActivePlayerRealization active)
        {
            var plan = active.Plan;
            var preparationToken = active.PreparationCancellation.Token;
            var applicationBase = plan.ApplicationBase;
            var selectedTypes = plan.ChangeSet.Get(ObjectKind.Player);
            var result = new PairPlayerRealizationResult();

            using var applyProfile = host._applyMetricsTracker.BeginProfile(applicationBase);
            var applyStarted = false;
            var redrawScopeStarted = false;
            try
            {
                LastApplyAttemptAt = DateTime.UtcNow;
                host.ClearFailureState();
                if (!await TryPrepareAttemptHostAsync(plan, result, preparationToken).ConfigureAwait(false))
                {
                    return result;
                }

                host.SetUploading(false);
                host.LogApplyCharacterDataState(applicationBase, plan.ForceReplay);
                var pendingRedrawDecision = host._pairRedrawManager.BeginPlayerScope(plan.ChangeSet);
                redrawScopeStarted = true;
                ReportAttemptStarted(plan, pendingRedrawDecision);

                if (!host._cleanupQuiescenceGate.TryEnter(out var cleanupAdmission))
                {
                    result.WaitForWakeTypes |= selectedTypes;
                    host._applyMetricsTracker.RecordCancellation("pair cleanup has closed apply admission",
                        applicationBase);
                    return result;
                }

                using var cleanupLease = cleanupAdmission;

                // Acquire a lease to prevent cache files included in this pair's desired files from being cleaned up
                // during realization.
                // This is one of the many causes of missing body parts, though it's a somewhat uncommon race condition.
                // Note: *this* lease only covers realization; PenumbraIntegration grabs its own lease while building
                // the Penumbra collection, which is retained for the lifetime of those files.
                await using var cacheLease = plan.ChangeSet.RequiresModdedPathUpdate
                    ? await host._penumbraIntegration.AcquireModFileLeaseAsync(plan.DesiredSnapshot, preparationToken)
                        .ConfigureAwait(false)
                    : null;

                var prepared = await PreparePlayerStateAsync(plan, result, preparationToken).ConfigureAwait(false);
                if (prepared is not { } preparedState)
                {
                    return result;
                }

                if (!reconciler.TryBeginLiveApply(active, out var liveApplyToken))
                {
                    result.RetryNowTypes |= selectedTypes;
                    host._applyMetricsTracker.RecordDrop("superseded before live apply", applicationBase);
                    return result;
                }

                preparationToken.ThrowIfCancellationRequested();
                QueuePapMetadataPrewarm(preparedState.ModdedPaths, host._disposeCancellationTokenSource.Token);

                var candidate = await PreparePlayerApplyCandidateAsync(plan, result, liveApplyToken)
                    .ConfigureAwait(false);
                if (candidate is not { } playerCandidate)
                {
                    return result;
                }

                var applicationLease = await AcquireApplicationLeaseAsync(plan, result, playerCandidate.Token)
                    .ConfigureAwait(false);
                if (applicationLease is null)
                {
                    return result;
                }

                await using var applicationLeaseScope = applicationLease;
                playerCandidate.Token.ThrowIfCancellationRequested();

                if (!await ConfirmPlayerApplyCandidateAsync(plan, playerCandidate, result).ConfigureAwait(false))
                {
                    return result;
                }

                applyStarted = true;
                result.PreparedSnapshot = preparedState.Snapshot;
                await ApplyPreparedPlayerStateAsync(active, plan, preparedState, playerCandidate.Handler, result,
                        playerCandidate.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (preparationToken.IsCancellationRequested)
            {
                result.WaitForWakeTypes |= selectedTypes;
                host._applyMetricsTracker.RecordCancellation("operation canceled", applicationBase);
            }
            catch (Exception ex)
            {
                result.RetryAfterTypes |= selectedTypes;
                host.Logger.LogError(ex, "[BASE-{appBase}] Download/apply failed for {handler}", applicationBase,
                    host.GetLogIdentifier());
                host.RecordFailure($"Download/apply failed: {ex.Message}", "Exception");
                host._applyMetricsTracker.RecordDrop("download or dispatch exception", applicationBase);
            }
            finally
            {
                if (redrawScopeStarted && !applyStarted)
                {
                    host._pairRedrawManager.AbortPlayerScope();
                }
            }

            return result;
        }

        private async Task<bool> TryPrepareAttemptHostAsync(PlayerRealizationPlan plan,
            PairPlayerRealizationResult result, CancellationToken preparationToken)
        {
            var applicationBase = plan.ApplicationBase;
            var selectedTypes = plan.ChangeSet.Get(ObjectKind.Player);
            if (host.BlockIfBlacklisted("ApplyCharacterData", applicationBase))
            {
                result.WaitForWakeTypes |= selectedTypes;
                host._applyMetricsTracker.RecordDrop("preconditions failed: blacklisted", applicationBase);
                return false;
            }

            // Preflight checks: check if in combat, instance, gpose, zoning, Penumbra/Glamourer available, etc.
            if (host.TryDeferForRuntimeState(applicationBase, host._pair.UserData))
            {
                result.RetryNowTypes |= selectedTypes;
                host._applyMetricsTracker.RecordDrop("preconditions failed", applicationBase);
                return false;
            }

            if (host.CurrentGameObjectHandler is not null && host.PlayerCharacter != IntPtr.Zero)
            {
                return true;
            }

            var constructedFromTracking = !host._actorObjectService.HooksActive &&
                                          await host._dalamudUtil
                                              .RunOnFrameworkAsync(host.TryConstructHandlerFromTracking,
                                                  preparationToken)
                                              .ConfigureAwait(false);
            if (constructedFromTracking)
            {
                return true;
            }

            host.HandleUnavailableHandlerApply(applicationBase, host._pair.UserData);
            result.WaitForWakeTypes |= selectedTypes;
            return false;
        }

        private void ReportAttemptStarted(PlayerRealizationPlan plan, PairRedrawDecision pendingRedrawDecision)
        {
            var applicationBase = plan.ApplicationBase;
            switch (pendingRedrawDecision)
            {
                case PairRedrawDecision.HardRedraw:
                    host._applyMetricsTracker.RecordDrop("pending redraw queued as full redraw", applicationBase);
                    break;
                case PairRedrawDecision.DeferredSoftReapply:
                    host._applyMetricsTracker.RecordDrop("pending redraw converted to delayed glamourer reapply",
                        applicationBase);
                    break;
                case PairRedrawDecision.SoftReapply:
                    host._applyMetricsTracker.RecordDrop("pending redraw converted to glamourer reapply",
                        applicationBase);
                    break;
            }

            host._applyMetricsTracker.RecordDispatchStart(applicationBase);
            host.Mediator.Publish(new EventMessage(new Event(host.PlayerName, host._pair.UserData, nameof(PairHandler),
                EventSeverity.Informational, "Applying Character Data")));
            if (plan.ChangeSet.TryGetValue(ObjectKind.Player, out var playerChanges))
            {
                host._pluginWarningNotificationManager.NotifyForMissingPlugins(host._pair.UserData, host.PlayerName!,
                    playerChanges);
            }
        }

        private async Task<PreparedPlayerState?> PreparePlayerStateAsync(PlayerRealizationPlan plan,
            PairPlayerRealizationResult result, CancellationToken preparationToken)
        {
            var applicationBase = plan.ApplicationBase;
            var selectedTypes = plan.ChangeSet.Get(ObjectKind.Player);
            PairAssetPreparationOutcome preparationOutcome;
            using (host._applyMetricsTracker.BeginStage(applicationBase, PairApplyMetricStage.Download))
            {
                var compatibilityData = host._characterSyncAlgebra.ExportFull(plan.DesiredSnapshot);
                if (await host._playerPerformanceService
                        .CheckHeightUsageThresholdsAsync(host, compatibilityData, preparationToken)
                        .ConfigureAwait(false) !=
                    HeightThresholdCheckOutcome.Allowed)
                {
                    host.RecordFailure("Auto pause triggered by height threshold", "HeightThreshold");
                    result.WaitForWakeTypes |= selectedTypes;
                    host._applyMetricsTracker.RecordDrop("height threshold blocked preparation", applicationBase);
                    return null;
                }

                preparationOutcome = await host._modAssetPreparer
                    .PrepareAsync(plan, host.CurrentGameObjectHandler, preparationToken)
                    .ConfigureAwait(false);
            }

            if (preparationOutcome.Resolution is { } assetResolution)
            {
                UpdateMissingModCounts(assetResolution);
            }

            if (preparationOutcome is PairAssetsBlocked blocked)
            {
                host.RecordFailure(blocked.Failure.Reason, blocked.Failure.Kind.ToString());
                if (blocked.Failure.Kind == PairAssetPreparationFailureKind.AssetResolutionPending)
                {
                    result.RetryAfterTypes |= selectedTypes;
                }
                else
                {
                    result.WaitForWakeTypes |= selectedTypes;
                }

                host._applyMetricsTracker.RecordDrop($"asset preparation blocked ({blocked.Failure.Kind})",
                    applicationBase);
                return null;
            }

            var preparedAssets = preparationOutcome as PairAssetsReady ??
                                 throw new InvalidOperationException(
                                     $"Unsupported asset preparation outcome: {preparationOutcome.GetType().Name}");
            var preparedSnapshot = preparedAssets.PreparedSnapshot;
            var pulsarPreparation = await PreparePulsarAsync(plan, preparationToken).ConfigureAwait(false);
            if (selectedTypes.Has(PairChangeType.Pulsar) && !pulsarPreparation.IsReady)
            {
                if (pulsarPreparation.ShouldRetry)
                {
                    result.RetryAfterTypes |= PairChangeType.Pulsar;
                    host._applyMetricsTracker.RecordDrop("required Pulsar file unavailable", applicationBase);
                    return null;
                }

                preparedSnapshot = ProjectUnavailablePulsar(preparedSnapshot);
            }

            return new PreparedPlayerState(preparedSnapshot, preparedAssets.ModdedPaths,
                preparedAssets.PostApplyOptimization, pulsarPreparation, preparedAssets.PerformanceMeasurement);
        }

        private async ValueTask<PulsarPreparationResult> PreparePulsarAsync(PlayerRealizationPlan plan,
            CancellationToken preparationToken)
        {
            var selectedTypes = plan.ChangeSet.Get(ObjectKind.Player);
            if (!selectedTypes.Has(PairChangeType.Pulsar))
            {
                return new PulsarPreparationResult(null);
            }

            if (!PulsarIntegration.TryDecode(plan.DesiredSnapshot.GetString(PairChangeType.Pulsar, ObjectKind.Player),
                    out var desiredPulsar))
            {
                return new PulsarPreparationResult(null, FileTransferStatus.Invalid);
            }

            return await host._pulsarIntegration
                .PrepareInboundPlayerAsync(desiredPulsar, host._pair.UserData.UID, host.GetDownloadPriority(),
                    preparationToken)
                .ConfigureAwait(false);
        }

        private async Task<PlayerApplyCandidate?> PreparePlayerApplyCandidateAsync(PlayerRealizationPlan plan,
            PairPlayerRealizationResult result, CancellationToken liveApplyToken)
        {
            var applicationBase = plan.ApplicationBase;
            var selectedTypes = plan.ChangeSet.Get(ObjectKind.Player);
            if (!host.IsVisiblePlayerRuntimeOpen())
            {
                result.RetryNowTypes |= selectedTypes;
                host._applyMetricsTracker.RecordDrop("runtime unavailable after preparation", applicationBase);
                return null;
            }

            if (host.TryDeferForRuntimeState(applicationBase, host._pair.UserData))
            {
                result.RetryNowTypes |= selectedTypes;
                host._applyMetricsTracker.RecordDrop("runtime gate closed after preparation", applicationBase);
                return null;
            }

            if (liveApplyToken.IsCancellationRequested)
            {
                result.RetryNowTypes |= selectedTypes;
                host._applyMetricsTracker.RecordCancellation("live apply canceled before target mutation",
                    applicationBase);
                return null;
            }

            var handlerForApply = host.CurrentGameObjectHandler;
            if (!host.IsCurrentPlayerHandler(handlerForApply))
            {
                host.RecordFailure("Handler not available for application", "HandlerUnavailable");
                result.WaitForWakeTypes |= selectedTypes;
                host._applyMetricsTracker.RecordDrop("handler unavailable", applicationBase);
                return null;
            }

            bool targetPrepared;
            try
            {
                targetPrepared = await TryPrepareApplyTargetAsync(applicationBase, handlerForApply, liveApplyToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (liveApplyToken.IsCancellationRequested)
            {
                result.RetryNowTypes |= selectedTypes;
                host._applyMetricsTracker.RecordCancellation("live apply canceled while waiting for target readiness",
                    applicationBase);
                return null;
            }

            if (targetPrepared)
            {
                return new PlayerApplyCandidate(handlerForApply, liveApplyToken);
            }

            if (liveApplyToken.IsCancellationRequested)
            {
                result.RetryNowTypes |= selectedTypes;
            }
            else
            {
                result.RetryAfterTypes |= selectedTypes;
            }

            host._applyMetricsTracker.RecordDrop("target preparation failed", applicationBase);
            return null;
        }

        private async ValueTask<IAsyncDisposable?> AcquireApplicationLeaseAsync(PlayerRealizationPlan plan,
            PairPlayerRealizationResult result, CancellationToken liveApplyToken)
        {
            try
            {
                using (OperationTimingProfile.MeasureCurrent("apply.wait_pair_slot"))
                {
                    return await host._pairProcessingLimiter.AcquireApplicationAsync(liveApplyToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (liveApplyToken.IsCancellationRequested)
            {
                result.RetryNowTypes |= plan.ChangeSet.Get(ObjectKind.Player);
                host._applyMetricsTracker.RecordCancellation("live apply canceled while waiting for pair slot",
                    plan.ApplicationBase);
                return null;
            }
        }

        private async Task<bool> ConfirmPlayerApplyCandidateAsync(PlayerRealizationPlan plan,
            PlayerApplyCandidate candidate, PairPlayerRealizationResult result)
        {
            var selectedTypes = plan.ChangeSet.Get(ObjectKind.Player);
            bool targetStillReady;
            try
            {
                targetStillReady = host.IsCurrentPlayerHandler(candidate.Handler) &&
                                   await IsApplyTargetStillReadyAsync(candidate.Handler, candidate.Token)
                                       .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (candidate.Token.IsCancellationRequested)
            {
                result.RetryNowTypes |= selectedTypes;
                host._applyMetricsTracker.RecordCancellation("live apply canceled during final target readiness check",
                    plan.ApplicationBase);
                return false;
            }

            if (targetStillReady)
            {
                return true;
            }

            host.RecordFailure("Player target changed or resumed drawing before application", "TargetReadinessChanged");
            result.RetryAfterTypes |= selectedTypes;
            host._applyMetricsTracker.RecordDrop("target readiness changed after pair slot admission",
                plan.ApplicationBase);
            return false;
        }

        private void QueuePapMetadataPrewarm(IReadOnlyDictionary<(string GamePath, string? Hash), string> moddedPaths,
            CancellationToken token)
        {
            Dictionary<string, string>? papPathsByHash = null;
            foreach (var ((gamePath, hash), resolvedPath) in moddedPaths)
            {
                if (string.IsNullOrWhiteSpace(hash) ||
                    string.IsNullOrWhiteSpace(resolvedPath) ||
                    !AssetPathClassifier.IsPapPath(gamePath) ||
                    !File.Exists(resolvedPath))
                {
                    continue;
                }

                papPathsByHash ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                papPathsByHash.TryAdd(hash, resolvedPath);
            }

            if (papPathsByHash is null)
            {
                return;
            }

            _ = PrewarmPapMetadataAsync(papPathsByHash, token);
        }

        private async Task PrewarmPapMetadataAsync(IReadOnlyDictionary<string, string> papPathsByHash,
            CancellationToken token)
        {
            await Task.Yield();

            foreach (var (hash, papPath) in papPathsByHash)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    await host._papAnimationService.GetOrParsePapMetadataAsync(hash, papPath, token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    host.Logger.LogDebug(ex, "Best effort PAP metadata prewarm failed for {hash} at {path}", hash,
                        papPath);
                }
            }
        }

        private static CharacterSyncSnapshot ProjectUnavailablePulsar(CharacterSyncSnapshot preparedSnapshot)
        {
            var builder = new CharacterSyncBuilder(preparedSnapshot);
            builder.SetString(PairChangeType.Pulsar, ObjectKind.Player, string.Empty);
            return builder.Build();
        }

        private static PairPlayerApplySettlement ClassifyPlayerApplyReport(PlayerRealizationPlan plan,
            IReadOnlyList<PairIntegrationApplyStepReport> steps, bool redrawSucceeded)
        {
            var selectedPlayerTypes = plan.ChangeSet.Get(ObjectKind.Player);
            var plannedRedrawTypes = plan.RedrawPlan.GetChangesRequiringRedraw(ObjectKind.Player);
            var appliedTypes = PairChangeType.None;
            var deferredTypes = PairChangeType.None;
            var retryTypes = PairChangeType.None;

            foreach (var step in steps)
            {
                var playerTypes = step.Types & selectedPlayerTypes;
                if (playerTypes == PairChangeType.None)
                {
                    continue;
                }

                if (step.Result.Disposition == IntegrationApplyDisposition.DeferredOptional)
                {
                    deferredTypes |= playerTypes;
                    continue;
                }

                if (step.Result.Disposition == IntegrationApplyDisposition.Applied &&
                    (!step.RequiresSuccessfulRedraw(plannedRedrawTypes) || redrawSucceeded))
                {
                    appliedTypes |= playerTypes;
                }
                else
                {
                    retryTypes |= playerTypes;
                }
            }

            deferredTypes &= ~retryTypes;
            appliedTypes &= ~(retryTypes | deferredTypes);
            return new PairPlayerApplySettlement(appliedTypes, deferredTypes, retryTypes);
        }

        private async Task ApplyPreparedPlayerStateAsync(ActivePlayerRealization active, PlayerRealizationPlan plan,
            PreparedPlayerState prepared, GameObjectHandler handlerForApply,
            PairPlayerRealizationResult realizationResult, CancellationToken token)
        {
            var applicationBase = plan.ApplicationBase;
            var changeSet = plan.ChangeSet;
            var requiresPenumbraState = changeSet.RequiresModdedPathUpdate;
            List<PairIntegrationApplyStepReport> outcomes = [];
            var applyCompletedSuccessfully = false;
            var lifecycleGateAcquired = false;
            PairApplyTargetContext? targetContext = null;

            try
            {
                await host._integrationLifecycleGate.WaitAsync(token).ConfigureAwait(false);
                lifecycleGateAcquired = true;

                var selectedPlayerTypes = GetSelectedPlayerApplyTypes(changeSet);
                if (!TryCreatePlayerApplyTargetContext(active, plan, prepared.Snapshot, handlerForApply,
                        selectedPlayerTypes, outcomes, out targetContext, token))
                {
                    return;
                }

                host._pairRedrawManager.QueuePlannedRedraws(plan.RedrawPlan);
                host._pairRedrawManager.CaptureHardRedrawBaselineBeforePenumbraIfQueued(handlerForApply);

                if (requiresPenumbraState &&
                    !await ApplyPenumbraStageAsync(plan, prepared, targetContext!, selectedPlayerTypes, outcomes)
                        .ConfigureAwait(false))
                {
                    return;
                }

                var customizationTypes = selectedPlayerTypes & ~PairChangeType.ModdedPaths;
                if (customizationTypes != PairChangeType.None &&
                    !await ApplyCustomizationStageAsync(plan, prepared.PulsarPreparation, handlerForApply,
                            targetContext!, customizationTypes, outcomes)
                        .ConfigureAwait(false))
                {
                    return;
                }

                applyCompletedSuccessfully = true;
            }
            catch (OperationCanceledException)
            {
                host.Logger.LogTrace("[{applicationId}] Application cancelled for {handler}", applicationBase,
                    host.GetLogIdentifier());
                AddUnresolvedOutcome(changeSet, outcomes, "Application was canceled before convergence");
                host._applyMetricsTracker.RecordCancellation("application canceled", applicationBase);
            }
            catch (Exception ex)
            {
                host.Logger.LogWarning(ex, "[{applicationId}] Cancelled", applicationBase);
                AddUnresolvedOutcome(changeSet, outcomes, $"Application failed: {ex.Message}");
                host.RecordFailure($"Application failed: {ex.Message}", "Exception");
                host._applyMetricsTracker.RecordDrop("application exception", applicationBase);
            }
            finally
            {
                try
                {
                    await CompletePlayerApplyAsync(plan, prepared, handlerForApply, targetContext, outcomes,
                            applyCompletedSuccessfully, realizationResult, token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    if (lifecycleGateAcquired)
                    {
                        host._integrationLifecycleGate.Release();
                    }
                }
            }
        }

        private static PairChangeType GetSelectedPlayerApplyTypes(PairApplyChangeSet changeSet)
        {
            var playerChanges = changeSet.Get(ObjectKind.Player);
            return changeSet.RequiresModdedPathUpdate ? playerChanges | PairChangeType.ModdedPaths : playerChanges;
        }

        private bool TryCreatePlayerApplyTargetContext(ActivePlayerRealization active, PlayerRealizationPlan plan,
            CharacterSyncSnapshot preparedSnapshot, GameObjectHandler handlerForApply,
            PairChangeType selectedPlayerTypes, List<PairIntegrationApplyStepReport> outcomes,
            out PairApplyTargetContext? targetContext, CancellationToken token)
        {
            targetContext = null;
            if (selectedPlayerTypes == PairChangeType.None)
            {
                return true;
            }

            if (!host.TryCaptureCurrentPlayerRealization(handlerForApply, out var target) ||
                !reconciler.TryClaimTarget(active, target) ||
                !host.IsCurrentPlayerRealizationTarget(target))
            {
                AddApplyOutcome(outcomes, selectedPlayerTypes,
                    IntegrationApplyResult.Retry("Player target changed before integration apply"));
                host._applyMetricsTracker.RecordDrop("player target changed before integration apply",
                    plan.ApplicationBase);
                return false;
            }

            targetContext = new PairApplyTargetContext(plan.ApplicationBase, preparedSnapshot, selectedPlayerTypes,
                target, token, host, host._effectReceipts,
                string.IsNullOrWhiteSpace(handlerForApply.Name) ? host.PlayerName : handlerForApply.Name,
                host._penumbraSession);
            return true;
        }

        /// <summary>
        /// Penumbra must precede customization: a Glamourer race swap performed
        /// against the old collection can briefly select a vanilla skeleton.
        /// </summary>
        private async Task<bool> ApplyPenumbraStageAsync(PlayerRealizationPlan plan, PreparedPlayerState prepared,
            PairApplyTargetContext targetContext, PairChangeType selectedPlayerTypes,
            List<PairIntegrationApplyStepReport> outcomes)
        {
            IntegrationApplyResult penumbraResult;
            using (host._applyMetricsTracker.BeginStage(plan.ApplicationBase, PairApplyMetricStage.Penumbra))
            {
                penumbraResult = await host._penumbraIntegration
                    .ApplyModStateAsync(targetContext, prepared.ModdedPaths, host._animationPolicy, host.GetRuntimeKey())
                    .ConfigureAwait(false);
            }

            AddApplyOutcome(outcomes, PairChangeType.ModdedPaths, penumbraResult);
            if (host._penumbraSession.Current is { } penumbraSnapshot)
            {
                host.LastAppliedDataBytes = penumbraSnapshot.DiagnosticBytes;
            }

            if (penumbraResult.AllowsCharacterCommit)
            {
                return true;
            }

            var blockedTypes = selectedPlayerTypes & ~PairChangeType.ModdedPaths;
            if (blockedTypes != PairChangeType.None)
            {
                AddApplyOutcome(outcomes, blockedTypes,
                    IntegrationApplyResult.Retry("Customization was blocked by Penumbra apply failure"));
            }

            host._applyMetricsTracker.RecordDrop("penumbra stage stopped apply", plan.ApplicationBase);
            return false;
        }

        private async Task<bool> ApplyCustomizationStageAsync(PlayerRealizationPlan plan,
            PulsarPreparationResult pulsarPreparation, GameObjectHandler handlerForApply,
            PairApplyTargetContext targetContext, PairChangeType customizationTypes,
            List<PairIntegrationApplyStepReport> outcomes)
        {
            host._pairRedrawManager.CaptureHardRedrawBaselineBeforeCustomizationIfQueued(handlerForApply);
            PairIntegrationApplyReport? customizationOutcome;
            using (host._applyMetricsTracker.BeginStage(plan.ApplicationBase, PairApplyMetricStage.Customization))
            {
                customizationOutcome = await host
                    .ApplyPlayerCustomizationBatchAsync(targetContext, customizationTypes, pulsarPreparation)
                    .ConfigureAwait(false);
            }

            if (customizationOutcome is not { } outcome)
            {
                AddApplyOutcome(outcomes, customizationTypes,
                    IntegrationApplyResult.Retry("Player target changed during customization"));
                host._applyMetricsTracker.RecordDrop("customization apply failed", plan.ApplicationBase);
                return false;
            }

            var reportedTypes = PairChangeType.None;
            foreach (var step in outcome.Steps)
            {
                AddApplyOutcome(outcomes, step.Types, step.Result);
                reportedTypes |= step.Types;
            }

            var blockedTypes = customizationTypes & ~reportedTypes;
            if (blockedTypes != PairChangeType.None)
            {
                AddApplyOutcome(outcomes, blockedTypes,
                    IntegrationApplyResult.Retry("Customization field was blocked by an earlier pipeline step"));
            }

            return true;
        }

        private void AddUnresolvedOutcome(PairApplyChangeSet changeSet, List<PairIntegrationApplyStepReport> outcomes,
            string reason)
        {
            var unresolvedTypes = changeSet.Get(ObjectKind.Player) & ~GetReportedTypes(outcomes);
            if (unresolvedTypes != PairChangeType.None)
            {
                AddApplyOutcome(outcomes, unresolvedTypes, IntegrationApplyResult.Retry(reason));
            }
        }

        private void AddApplyOutcome(List<PairIntegrationApplyStepReport> outcomes, PairChangeType types,
            IntegrationApplyResult result)
        {
            outcomes.Add(new PairIntegrationApplyStepReport(types, result));
            if (result.Disposition == IntegrationApplyDisposition.Applied)
            {
                host._pairRedrawManager.QueueIntegrationRedraw(types, result.RedrawIntent);
            }
        }

        private static PairChangeType GetReportedTypes(IEnumerable<PairIntegrationApplyStepReport> outcomes)
        {
            return outcomes.Aggregate(PairChangeType.None, static (types, outcome) => types | outcome.Types);
        }

        private async Task CompletePlayerApplyAsync(PlayerRealizationPlan plan, PreparedPlayerState prepared,
            GameObjectHandler handlerForApply, PairApplyTargetContext? targetContext,
            IReadOnlyList<PairIntegrationApplyStepReport> outcomes, bool applyCompletedSuccessfully,
            PairPlayerRealizationResult realizationResult, CancellationToken token)
        {
            var redrawSucceeded = await CompletePlayerRedrawAsync(
                    plan, handlerForApply, targetContext, applyCompletedSuccessfully, token)
                .ConfigureAwait(false);

            try
            {
                var settlement = ClassifyPlayerApplyReport(plan, outcomes, redrawSucceeded);
                realizationResult.Merge(settlement);
                if (settlement.AppliedTypes != PairChangeType.None)
                {
                    realizationResult.AppliedTarget = targetContext?.Target;
                }

                if (!applyCompletedSuccessfully || !redrawSucceeded)
                {
                    return;
                }

                // Stash the snapshot builder for lazy building when the explorer is opened.
                host._pendingSnapshotBuilder = host._animationPolicy.LastSnapshotBuilder;
                host.LastAnimationValidationSnapshot = null;
                if (settlement.AppliedTypes == PairChangeType.None)
                {
                    return;
                }

                await CommitApplySuccessAsync(plan.ApplicationBase, prepared.Snapshot, prepared.PerformanceMeasurement)
                    .ConfigureAwait(false);
                if (prepared.PostApplyOptimization.HasWork)
                {
                    realizationResult.PostApplyOptimization = new PairPostApplyOptimizationWork(plan.ApplicationBase,
                        prepared.Snapshot, prepared.PostApplyOptimization);
                }
            }
            catch (Exception ex)
            {
                host.Logger.LogWarning(ex, "[{applicationId}] Apply completion failed for {handler}",
                    plan.ApplicationBase, host.GetLogIdentifier());
                host.RecordFailure("Apply completion failed", "ApplyCompletionFailed");
            }
        }

        private async Task<bool> CompletePlayerRedrawAsync(PlayerRealizationPlan plan, GameObjectHandler handlerForApply,
            PairApplyTargetContext? targetContext, bool applyCompletedSuccessfully, CancellationToken token)
        {
            var redrawSucceeded = false;
            try
            {
                var redrawProfile = applyCompletedSuccessfully
                    ? host._applyMetricsTracker.BeginStage(plan.ApplicationBase, PairApplyMetricStage.Redraw)
                    : default;
                using (redrawProfile)
                {
                    var redrawDecision = await host._pairRedrawManager.CompletePlayerScopeAsync(handlerForApply,
                            targetContext, host._ownedObjectSyncCoordinator, plan.ApplicationBase,
                            applyCompletedSuccessfully, applyCompletedSuccessfully ? token : CancellationToken.None)
                        .ConfigureAwait(false);
                    redrawSucceeded = applyCompletedSuccessfully;

                    if (applyCompletedSuccessfully &&
                        targetContext is not null &&
                        (plan.ForceReplay || redrawDecision != PairRedrawDecision.None))
                    {
                        await TryReapplyRetainedLivePoseAsync(targetContext, token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                host.Logger.LogTrace("[{applicationId}] Deferred redraw canceled for {handler}", plan.ApplicationBase,
                    host.GetLogIdentifier());
                host._applyMetricsTracker.RecordCancellation("deferred redraw canceled", plan.ApplicationBase);
            }
            catch (Exception ex)
            {
                host.Logger.LogWarning(ex, "[{applicationId}] Deferred redraw failed for {handler}",
                    plan.ApplicationBase, host.GetLogIdentifier());
                host.RecordFailure("Deferred redraw failed", "DeferredRedrawFailed");
            }

            return redrawSucceeded;
        }

        private async Task TryReapplyRetainedLivePoseAsync(PairApplyTargetContext targetContext, CancellationToken token)
        {
            try
            {
                var executed = await host._dalamudUtil.RunOnFrameworkAsync(
                        () => targetContext.ExecuteOnValidatedTarget(
                            target => host._ipcManager.LivePose.ReapplyRetainedPoseOnFrameworkThread(target.ObjectIndex),
                            token, out _), token)
                    .ConfigureAwait(false);
                if (!executed)
                {
                    host.Logger.LogDebug("[{applicationId}] Skipped LivePose restore because the player target changed",
                        targetContext.ApplicationId);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                host.Logger.LogWarning(exception,
                    "[{applicationId}] Failed to restore retained LivePose state for {handler}",
                    targetContext.ApplicationId, host.GetLogIdentifier());
            }
        }

        private async Task<bool> TryPrepareApplyTargetAsync(Guid applicationBase, GameObjectHandler handlerForApply,
            CancellationToken token)
        {
            host.Logger.LogTrace("[{applicationId}] Waiting for initial draw for {handler}", applicationBase,
                handlerForApply);
            bool ready;
            using (OperationTimingProfile.MeasureCurrent("apply.target_ready"))
            {
                ready = await host.WaitForPlayerReadyAsync(applicationBase, handlerForApply, token)
                    .ConfigureAwait(false);
            }

            if (!ready)
            {
                host.Logger.LogTrace(
                    "[BASE-{applicationId}] Timed out waiting for {handler} to become ready, caching data for later application",
                    applicationBase, host.GetLogIdentifier());
                host.RecordFailure("Actor not ready within timeout", "ActorReadyTimeout");
                return false;
            }

            token.ThrowIfCancellationRequested();
            return handlerForApply.Address != nint.Zero;
        }

        private async Task<bool> IsApplyTargetStillReadyAsync(GameObjectHandler handlerForApply, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (host._dalamudUtil.ShouldBlockPairApplyDuringLoadScreen)
            {
                return false;
            }

            var expectedAddress = handlerForApply.Address;
            var expectedObjectIndex = handlerForApply.ObjectIndex;
            if (expectedAddress == nint.Zero)
            {
                return false;
            }

            var runtime = await host._actorObjectService.TryGetObjectRuntimeStateAsync(expectedAddress)
                .WaitAsync(token)
                .ConfigureAwait(false);
            return runtime is { Success: true, State.IsReady: true } &&
                   runtime.State.Address == expectedAddress &&
                   runtime.State.ObjectIndex == expectedObjectIndex &&
                   handlerForApply.Address == expectedAddress &&
                   handlerForApply.ObjectIndex == expectedObjectIndex;
        }

        private async Task CommitApplySuccessAsync(Guid applicationId, CharacterSyncSnapshot desiredSnapshot,
            PlayerPerformanceMeasurement? preparedMeasurement)
        {
            using var commitProfile = host._applyMetricsTracker.BeginStage(applicationId, PairApplyMetricStage.Commit);
            var shouldRecomputeMetrics = !preparedMeasurement.HasValue && ShouldRecomputePerformanceMetrics();

            ResetMissingModCounts();

            if (preparedMeasurement is { } measurement)
            {
                measurement.CommitTo(host);
                Interlocked.Exchange(ref _performanceMetricsDirty, 0);
            }
            else if (shouldRecomputeMetrics)
            {
                var charaData = host._characterSyncAlgebra.ExportFull(desiredSnapshot);
                host._playerPerformanceService.ComputeAndAutoPauseOnVRAMUsageThresholds(host, charaData, [], true);
                await host._playerPerformanceService.CheckTriangleUsageThresholds(host, charaData).ConfigureAwait(false);
                Interlocked.Exchange(ref _performanceMetricsDirty, 0);
            }
            else
            {
                host.Logger.LogTrace(
                    "[{applicationId}] Skipping performance metric recompute for {handler}: unchanged mod inputs and no optimization updates",
                    applicationId, host.GetLogIdentifier());
            }

            if (preparedMeasurement.HasValue || shouldRecomputeMetrics)
            {
                host.NotifyPerformanceMetricsChanged();
            }

            LastSuccessfulApplyAt = DateTime.UtcNow;
            host.ClearFailureState();
            host.Logger.LogDebug("[{applicationId}] Application finished", applicationId);
        }

        public void ResetDiagnostics()
        {
            ResetMissingModCounts();
        }

        public void MarkPerformanceMetricsDirty()
        {
            Interlocked.Exchange(ref _performanceMetricsDirty, 1);
        }

        private void UpdateMissingModCounts(PairAssetResolutionResult result)
        {
            MissingCriticalMods = result.MissingCriticalMods;
            MissingNonCriticalMods = result.MissingNonCriticalMods;
            MissingForbiddenMods = result.MissingForbiddenMods;
            MissingInvalidMods = result.MissingInvalidMods;
        }

        private void ResetMissingModCounts()
        {
            MissingCriticalMods = 0;
            MissingNonCriticalMods = 0;
            MissingForbiddenMods = 0;
            MissingInvalidMods = 0;
        }

        private bool ShouldRecomputePerformanceMetrics()
        {
            return Volatile.Read(ref _performanceMetricsDirty) != 0 ||
                   host.LastAppliedApproximateVRAMBytes < 0 ||
                   host.LastAppliedApproximateEffectiveVRAMBytes < 0 ||
                   host.LastAppliedDataTris < 0 ||
                   host.LastAppliedApproximateEffectiveTris < 0;
        }
    }
}
