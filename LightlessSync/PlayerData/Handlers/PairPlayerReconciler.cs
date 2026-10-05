using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;
using Microsoft.Extensions.Logging;
using System.Threading.Channels;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

internal static class PlayerReconciliationSchedule
{
    private static readonly TimeSpan ZoningRecheckDelay = TimeSpan.FromMilliseconds(250);

    public static DateTimeOffset? RetryAtForRuntimeBlock(TimeSpan? remaining, DateTimeOffset observedAt)
    {
        if (remaining is null)
        {
            // If we're in tue middle of zoning, check back in a bit.
            return observedAt + ZoningRecheckDelay;
        }

        return remaining is { } delay && delay > TimeSpan.Zero ? observedAt + delay : null;
    }
}

internal sealed partial class PairHandler
{
    private enum PlayerRealizationPhase
    {
        Preparing,
        Applying
    }

    private sealed class ActivePlayerRealization(
        PlayerRealizationPlan plan,
        CharacterSyncSnapshot sourceDesiredSnapshot,
        CancellationTokenSource preparationCancellation) : IDisposable
    {
        public PlayerRealizationPlan Plan { get; } = plan;

        // Desired state used to create this realization attempt.
        public CharacterSyncSnapshot SourceDesiredSnapshot { get; } = sourceDesiredSnapshot;
        public CancellationTokenSource PreparationCancellation { get; } = preparationCancellation;
        public CancellationTokenSource? LiveApplyCancellation { get; private set; }
        public PairTarget? TargetAuthority { get; private set; }
        public PlayerRealizationPhase Phase { get; private set; } = PlayerRealizationPhase.Preparing;

        public CancellationToken BeginLiveApply()
        {
            if (Phase != PlayerRealizationPhase.Preparing)
            {
                throw new InvalidOperationException("The realization has already left preparation.");
            }

            LiveApplyCancellation = CancellationTokenSource.CreateLinkedTokenSource(PreparationCancellation.Token);
            Phase = PlayerRealizationPhase.Applying;
            return LiveApplyCancellation.Token;
        }

        public void ClaimTarget(PairTarget target)
        {
            TargetAuthority = target;
        }

        public void RevokeTarget()
        {
            TargetAuthority = null;
        }

        public void Dispose()
        {
            LiveApplyCancellation?.Dispose();
            PreparationCancellation.Dispose();
        }
    }

    private sealed class PairPlayerRealizationResult
    {
        /// <summary>
        /// A snapshot containing the character data that was successfully prepared.
        /// That includes which files were downloaded, for example.
        /// </summary>
        public CharacterSyncSnapshot? PreparedSnapshot { get; set; }

        /// <summary>Which types were applied successfully</summary>
        public PairChangeType AppliedTypes { get; set; }

        /// <summary>Which types have been deferred for later (example: missing optional plugin)</summary>
        public PairChangeType DeferredTypes { get; set; }

        /// <summary>Which types should be retried immediately (example: a first download failure)</summary>
        public PairChangeType RetryNowTypes { get; set; }

        /// <summary>Which types should be retried later (example: consecutive download failures)</summary>
        public PairChangeType RetryAfterTypes { get; set; }

        /// <summary>
        /// Which types require some external event to actually make forward progress.
        /// The easiest example is receiving data for a pair that isn't visible on screen.
        /// The data is not useful until the pair becomes visible.
        /// </summary>
        public PairChangeType WaitForWakeTypes { get; set; }

        /// <summary>Which target (for example, a player) data was applied to</summary>
        public PairTarget? AppliedTarget { get; set; }

        /// <summary>Optimization work that remains to be done after apply.</summary>
        public PairPostApplyOptimizationWork? PostApplyOptimization { get; set; }

        public void Merge(PairPlayerApplySettlement settlement)
        {
            AppliedTypes |= settlement.AppliedTypes;
            DeferredTypes |= settlement.DeferredTypes;
            RetryAfterTypes |= settlement.RetryTypes;
        }
    }

    private readonly record struct PairPostApplyOptimizationWork(
        Guid ApplicationBase,
        CharacterSyncSnapshot AppliedSnapshot,
        PairPostApplyOptimization FollowUp);

    /// <summary>
    /// Tracks desired player data, applied fields, pending work, retries, and the current realization attempt.
    /// </summary>
    private sealed class PairPlayerReconciler
    {
        private readonly record struct PendingField(DateTimeOffset? NotBefore, bool ForceReplay)
        {
            public bool IsDue(DateTimeOffset now)
            {
                return NotBefore is { } deadline && deadline <= now;
            }
        }

        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

        private readonly PairHandler _host;
        private readonly PairPlayerApplyState _appliedState;
        private readonly PairPlayerRealizationRunner _runner;
        private readonly Lock _gate = new();

        private readonly Channel<byte> _signals = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.DropWrite
        });

        private readonly Dictionary<PairChangeType, PendingField> _pending = [];

        private PairEffectiveDesiredState? _desired;
        private ActivePlayerRealization? _active;

        public PairPlayerReconciler(PairHandler host)
        {
            _host = host;
            _appliedState = new PairPlayerApplyState(host._characterSyncAlgebra);
            _runner = new PairPlayerRealizationRunner(host, this);
            Completion = Task.Run(RunWorkerAsync);
        }

        public bool IsApplying
        {
            get
            {
                lock (_gate)
                {
                    return _active is not null;
                }
            }
        }

        public Task Completion { get; }

        public DateTime? LastApplyAttemptAt => _runner.LastApplyAttemptAt;
        public DateTime? LastSuccessfulApplyAt => _runner.LastSuccessfulApplyAt;
        public int MissingCriticalMods => _runner.MissingCriticalMods;
        public int MissingNonCriticalMods => _runner.MissingNonCriticalMods;
        public int MissingForbiddenMods => _runner.MissingForbiddenMods;
        public int MissingInvalidMods => _runner.MissingInvalidMods;

        private bool IsAcknowledgedFieldCurrent(CharacterSyncSnapshot appliedSnapshot, PairChangeType type)
        {
            lock (_gate)
            {
                return _appliedState.IsFieldCurrent(appliedSnapshot, type);
            }
        }

        public void SetDesired(PairEffectiveDesiredState desired, bool forceReplay)
        {
            CancellationTokenSource? cancellation = null;
            lock (_gate)
            {
                _desired = desired;
                if (forceReplay)
                {
                    _appliedState.Invalidate(desired.PlayerTypes);
                }

                MergeReadyUnsafe(desired.PlayerTypes, forceReplay);

                if (_active is { } active && IsSuperseded(active, desired.Snapshot))
                {
                    MergeReadyUnsafe(active.Plan.ChangeSet.Get(ObjectKind.Player), active.Plan.ForceReplay);
                    cancellation = active.Phase == PlayerRealizationPhase.Applying ? active.LiveApplyCancellation :
                        PreparationInputsChanged(active, desired.Snapshot) ? active.PreparationCancellation : null;
                }
            }

            Cancel(cancellation);
            Signal();
        }

        public void Wake(PairChangeType types, bool forceReplay = false)
        {
            if (types == PairChangeType.None || _host.IsHandlerDisposing())
            {
                return;
            }

            lock (_gate)
            {
                if (forceReplay)
                {
                    _appliedState.Invalidate(types);
                }

                MergeReadyUnsafe(types, forceReplay);
            }

            Signal();
        }

        public void InvalidateAndWake(PairChangeType types)
        {
            if (types == PairChangeType.None || _host.IsHandlerDisposing())
            {
                return;
            }

            lock (_gate)
            {
                _appliedState.Invalidate(types);
                MergeReadyUnsafe(types, false);
            }

            Signal();
        }

        public void NotifyRuntimeMayApply()
        {
            Signal();
        }

        public void ClearAcknowledged()
        {
            lock (_gate)
            {
                _appliedState.ClearApplied();
                _active?.RevokeTarget();
            }
        }

        public void ClearAll()
        {
            ActivePlayerRealization? active;
            lock (_gate)
            {
                _desired = null;
                _pending.Clear();
                _appliedState.ClearApplied();
                active = _active;
            }

            Cancel(active?.PreparationCancellation);
            Signal();
        }

        public void CancelActive(string reason)
        {
            ActivePlayerRealization? active;
            lock (_gate)
            {
                active = _active;
            }

            if (active is null)
            {
                return;
            }

            _host.LogDownloadCancellation(reason);
            Cancel(active.PreparationCancellation);
        }

        public void CancelLiveApply()
        {
            CancellationTokenSource? cancellation;
            lock (_gate)
            {
                cancellation = _active?.LiveApplyCancellation;
            }

            Cancel(cancellation);
        }

        public bool TryBeginLiveApply(ActivePlayerRealization active, out CancellationToken token)
        {
            bool signal;
            lock (_gate)
            {
                if (!ReferenceEquals(_active, active) || _desired is null || IsSuperseded(active, _desired.Snapshot))
                {
                    if (_desired is not null)
                    {
                        MergeReadyUnsafe(active.Plan.ChangeSet.Get(ObjectKind.Player), active.Plan.ForceReplay);
                    }

                    token = CancellationToken.None;
                    signal = true;
                }
                else
                {
                    token = active.BeginLiveApply();
                    return true;
                }
            }

            if (signal)
            {
                Signal();
            }

            return false;
        }

        public bool TryClaimTarget(ActivePlayerRealization active, PairTarget target)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_active, active) || active.Phase != PlayerRealizationPhase.Applying)
                {
                    return false;
                }

                active.ClaimTarget(target);
                _appliedState.BeginApply(active.Plan.ChangeSet.Get(ObjectKind.Player));
                return true;
            }
        }

        public void ResetDiagnostics()
        {
            _runner.ResetDiagnostics();
        }

        private async Task RunWorkerAsync()
        {
            var token = _host._disposeCancellationTokenSource.Token;
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (TryCreateAttempt(out var active, out var retryAt))
                    {
                        _host.NotifyPerformanceMetricsChanged();
                        PairPlayerRealizationResult result;
                        try
                        {
                            result = await _runner.RunAsync(active).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (active.PreparationCancellation.IsCancellationRequested)
                        {
                            result = new PairPlayerRealizationResult
                            {
                                WaitForWakeTypes = active.Plan.ChangeSet.Get(ObjectKind.Player)
                            };
                        }
                        catch (Exception exception)
                        {
                            _host.Logger.LogError(exception, "Player realization worker failed for {handler}",
                                _host.GetLogIdentifier());
                            result = new PairPlayerRealizationResult
                            {
                                RetryAfterTypes = active.Plan.ChangeSet.Get(ObjectKind.Player)
                            };
                        }

                        CompleteAttempt(active, result);
                        continue;
                    }

                    await WaitForSignalOrDeadlineAsync(retryAt, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        private bool TryCreateAttempt(out ActivePlayerRealization active, out DateTimeOffset? retryAt)
        {
            active = null!;
            retryAt = null;

            lock (_gate)
            {
                if (_active is not null || _desired is null)
                {
                    return false;
                }

                var now = DateTimeOffset.UtcNow;
                var due = _pending.Where(item => item.Value.IsDue(now)).ToArray();
                if (due.Length == 0)
                {
                    var deadlines = _pending.Values.Where(static item => item.NotBefore.HasValue)
                        .Select(static item => item.NotBefore!.Value)
                        .ToArray();
                    retryAt = deadlines.Length == 0 ? null : deadlines.Min();
                    return false;
                }

                if (!_host.CanStartPlayerReconciliation(out retryAt))
                {
                    return false;
                }

                var selectedTypes = PairChangeType.None;
                var forceReplay = false;
                foreach (var (type, pending) in due)
                {
                    _pending.Remove(type);
                    if (!_desired.PlayerTypes.Has(type))
                    {
                        continue;
                    }

                    if (_appliedState.ShouldAttempt(type, _desired.Snapshot, pending.ForceReplay))
                    {
                        selectedTypes |= type;
                        forceReplay |= pending.ForceReplay;
                    }
                }

                if (selectedTypes == PairChangeType.None)
                {
                    Signal();
                    return false;
                }

                var applicationBase = Guid.NewGuid();
                var realizationSnapshot = _desired.Snapshot;
                var acknowledged = _appliedState.CaptureAcknowledged();
                var acknowledgedSnapshot = _host.ProjectBlockedPapForDiff(acknowledged.Snapshot);
                var acknowledgedPatch = _host._characterSyncAlgebra.CreatePatch(acknowledgedSnapshot,
                    acknowledged.Patch.Fields);
                var changeSet = _host._applyChangeSetResolver.Resolve(acknowledgedPatch,
                    _host.ProjectBlockedPapForDiff(realizationSnapshot), selectedTypes, forceReplay);
                if (!changeSet.HasChanges)
                {
                    _host._applyMetricsTracker.RecordDrop("dispatch planner returned empty plan", applicationBase);
                    Signal();
                    return false;
                }

                var redrawPlan = PairRedrawPlan.Create(acknowledgedSnapshot, realizationSnapshot, changeSet,
                    acknowledged.UnsettledTypes);
                var plan = new PlayerRealizationPlan(applicationBase, forceReplay, realizationSnapshot, changeSet,
                    redrawPlan);
                active = new ActivePlayerRealization(plan, _desired.Snapshot, _host.CreateOperationCancellation());
                _appliedState.BeginAttempt();
                _active = active;
                return true;
            }
        }

        private void CompleteAttempt(ActivePlayerRealization active, PairPlayerRealizationResult result)
        {
            PairPostApplyOptimizationWork? postApplyOptimization = null;
            var recognized = false;
            lock (_gate)
            {
                if (ReferenceEquals(_active, active))
                {
                    recognized = true;
                    var canAccept = _desired is not null && !IsSuperseded(active, _desired.Snapshot);
                    if (canAccept)
                    {
                        if (result.AppliedTypes != PairChangeType.None && result.PreparedSnapshot is null)
                        {
                            _host.Logger.LogError(
                                "Player realization reported applied fields without a prepared snapshot for {handler}",
                                _host.GetLogIdentifier());
                            result.RetryAfterTypes |= result.AppliedTypes;
                            result.AppliedTypes = PairChangeType.None;
                            result.PostApplyOptimization = null;
                        }

                        if (result.AppliedTypes != PairChangeType.None &&
                            (result.AppliedTarget is not { } appliedTarget || active.TargetAuthority != appliedTarget))
                        {
                            result.RetryNowTypes |= result.AppliedTypes;
                            result.AppliedTypes = PairChangeType.None;
                            result.PostApplyOptimization = null;
                        }

                        var selectedTypes = active.Plan.ChangeSet.Get(ObjectKind.Player);
                        var invalidatedTypes = _appliedState.InvalidatedTypes & selectedTypes;
                        result.AppliedTypes &= ~invalidatedTypes;
                        result.DeferredTypes &= ~invalidatedTypes;
                        result.RetryNowTypes |= invalidatedTypes;
                        if (invalidatedTypes.Has(PairChangeType.ModdedPaths))
                            result.PostApplyOptimization = null;
                        var classifiedTypes = result.AppliedTypes |
                                              result.DeferredTypes |
                                              result.RetryNowTypes |
                                              result.RetryAfterTypes |
                                              result.WaitForWakeTypes;
                        result.RetryAfterTypes |= selectedTypes & ~classifiedTypes;

                        var settledTypes = result.AppliedTypes |
                                           result.RetryNowTypes |
                                           result.RetryAfterTypes |
                                           result.WaitForWakeTypes;
                        foreach (var type in result.DeferredTypes.EnumerateInOrder())
                        {
                            _appliedState.Defer(type, active.SourceDesiredSnapshot);
                        }

                        _appliedState.ForgetDeferred(settledTypes);
                        if (result.AppliedTypes != PairChangeType.None)
                        {
                            _appliedState.ApplySuccessfulFields(result.PreparedSnapshot!, result.AppliedTypes);
                            postApplyOptimization = result.PostApplyOptimization;
                        }

                        MergeReadyUnsafe(result.RetryNowTypes, active.Plan.ForceReplay);
                        MergeRetryUnsafe(result.RetryAfterTypes, active.Plan.ForceReplay,
                            DateTimeOffset.UtcNow + RetryDelay);
                        MergeWaitForWakeUnsafe(result.WaitForWakeTypes, active.Plan.ForceReplay);
                    }

                    _active = null;
                }
            }

            active.Dispose();
            if (!recognized)
            {
                return;
            }

            _host.NotifyPerformanceMetricsChanged();
            if (postApplyOptimization is { } work)
            {
                SchedulePostApplyOptimizationReapply(work);
            }

            Signal();
        }

        private void MergeReadyUnsafe(PairChangeType types, bool forceReplay)
        {
            MergePendingUnsafe(types, new PendingField(DateTimeOffset.MinValue, forceReplay));
        }

        private void MergeRetryUnsafe(PairChangeType types, bool forceReplay, DateTimeOffset retryAt)
        {
            MergePendingUnsafe(types, new PendingField(retryAt, forceReplay));
        }

        private void MergeWaitForWakeUnsafe(PairChangeType types, bool forceReplay)
        {
            MergePendingUnsafe(types, new PendingField(null, forceReplay));
        }

        private void MergePendingUnsafe(PairChangeType types, PendingField incoming)
        {
            foreach (var type in types.EnumerateInOrder())
            {
                _pending[type] = _pending.TryGetValue(type, out var current) ? Merge(current, incoming) : incoming;
            }
        }

        private static PendingField Merge(PendingField current, PendingField incoming)
        {
            return new PendingField(Earlier(current.NotBefore, incoming.NotBefore),
                current.ForceReplay || incoming.ForceReplay);
        }

        private static DateTimeOffset? Earlier(DateTimeOffset? left, DateTimeOffset? right)
        {
            if (left is null)
            {
                return right;
            }

            if (right is null)
            {
                return left;
            }

            return left <= right ? left : right;
        }

        private bool IsSuperseded(ActivePlayerRealization active, CharacterSyncSnapshot latestDesired)
        {
            return _host._characterSyncAlgebra.HasPlayerRealizationDifference(active.SourceDesiredSnapshot, latestDesired,
                GetRealizationDependencies(active.Plan.ChangeSet));
        }

        private bool PreparationInputsChanged(ActivePlayerRealization active, CharacterSyncSnapshot latestDesired)
        {
            var dependencies = GetRealizationDependencies(active.Plan.ChangeSet);
            var modFilesChanged = dependencies.Has(PairChangeType.ModdedPaths) &&
                                  _host._characterSyncAlgebra.HasPlayerRealizationDifference(active.SourceDesiredSnapshot,
                                      latestDesired, PairChangeType.ModdedPaths);
            var pulsarFilesChanged = dependencies.Has(PairChangeType.Pulsar) &&
                                     !HaveSamePulsarFiles(active.SourceDesiredSnapshot, latestDesired);
            return modFilesChanged || pulsarFilesChanged;
        }

        private static bool HaveSamePulsarFiles(CharacterSyncSnapshot attempted, CharacterSyncSnapshot latest)
        {
            var attemptedValue = attempted.GetString(PairChangeType.Pulsar, ObjectKind.Player);
            var latestValue = latest.GetString(PairChangeType.Pulsar, ObjectKind.Player);
            if (!PulsarIntegration.TryDecode(attemptedValue, out var attemptedData) ||
                !PulsarIntegration.TryDecode(latestValue, out var latestData))
            {
                return false;
            }

            return SameHash(attemptedData?.CurrentHash, latestData?.CurrentHash) &&
                   SameHash(PulsarIntegration.GetPrefetchHash(attemptedData),
                       PulsarIntegration.GetPrefetchHash(latestData));
        }

        private static bool SameHash(string? left, string? right)
        {
            return string.Equals(left ?? string.Empty, right ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        private static PairChangeType GetRealizationDependencies(PairApplyChangeSet changeSet)
        {
            return changeSet.Get(ObjectKind.Player) |
                   (changeSet.RequiresModdedPathUpdate
                       ? PairChangeType.ModdedPaths | PairChangeType.Manipulation
                       : PairChangeType.None);
        }

        private async Task WaitForSignalOrDeadlineAsync(DateTimeOffset? retryAt, CancellationToken token)
        {
            if (retryAt is null)
            {
                await _signals.Reader.ReadAsync(token).ConfigureAwait(false);
                return;
            }

            var delay = retryAt.Value - DateTimeOffset.UtcNow;
            if (delay <= TimeSpan.Zero)
            {
                return;
            }

            using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var signal = _signals.Reader.ReadAsync(waitCancellation.Token).AsTask();
            var deadline = Task.Delay(delay, waitCancellation.Token);
            var completed = await Task.WhenAny(signal, deadline).ConfigureAwait(false);
            await waitCancellation.CancelAsync().ConfigureAwait(false);
            await completed.ConfigureAwait(false);
        }

        private void Signal()
        {
            _signals.Writer.TryWrite(0);
        }

        private static void Cancel(CancellationTokenSource? cancellation)
        {
            if (cancellation is null)
            {
                return;
            }

            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private void SchedulePostApplyOptimizationReapply(PairPostApplyOptimizationWork work)
        {
            if (!work.FollowUp.HasWork)
            {
                return;
            }

            _ = WaitForOptimizationAndReapplyAsync(work.ApplicationBase, work.FollowUp.TextureWork,
                work.FollowUp.ModelWork, work.AppliedSnapshot, _host._disposeCancellationTokenSource.Token);
        }

        private async Task WaitForOptimizationAndReapplyAsync(Guid applicationBase,
            IReadOnlyList<PairAssetOptimizationWork> textureWork, IReadOnlyList<PairAssetOptimizationWork> modelWork,
            CharacterSyncSnapshot appliedSnapshot, CancellationToken token)
        {
            try
            {
                await Task.WhenAll(
                        _host._textureDownscaleService.WaitForPendingJobsAsync(
                            textureWork.Select(static work => work.Hash),
                            token),
                        _host._modelDecimationService.WaitForPendingJobsAsync(modelWork.Select(static work => work.Hash),
                            token))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _host.Logger.LogDebug(ex, "[BASE-{appBase}] Failed waiting for optimization completion for {handler}",
                    applicationBase, _host.GetLogIdentifier());
                return;
            }

            var completedTextureHashes = textureWork
                .Where(item => _host._textureDownscaleService.GetOutputVersion(item.Hash) > item.OutputVersion)
                .Select(static item => item.Hash)
                .ToArray();
            var completedModelHashes = modelWork
                .Where(item => _host._modelDecimationService.GetOutputVersion(item.Hash) > item.OutputVersion)
                .Select(static item => item.Hash)
                .ToArray();
            if (completedTextureHashes.Length == 0 && completedModelHashes.Length == 0)
            {
                return;
            }

            _runner.MarkPerformanceMetricsDirty();

            if (token.IsCancellationRequested)
            {
                return;
            }

            if (!IsAcknowledgedFieldCurrent(appliedSnapshot, PairChangeType.ModdedPaths))
            {
                return;
            }

            var redrawDecision = PairPostApplyOptimization.GetReplayRedrawDecision(
                completedTextureHashes.Length, completedModelHashes.Length);
            _host.Logger.LogTrace(
                "[BASE-{appBase}] Optimization finished for current mod state on {handler}; scheduling reapply",
                applicationBase, _host.GetLogIdentifier());
            _host._pairRedrawManager.QueueNextApplyPlayerRedraw(redrawDecision);
            Wake(PairChangeType.ModdedPaths, true);
        }
    }
}
