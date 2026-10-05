using LightlessSync.API.Dto.Intoner;
using LightlessSync.FileCache;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;
using System.Threading.Channels;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Services.Intoner
{
    internal sealed record IntonerLayoutPolicyEntry(
        IntonerLayoutActivationKeyDto ActivationKey,
        IntonerLayoutDesiredState Desired,
        IntonerLayoutSummaryDto? Summary,
        bool ReceiveIntent);

    /// <summary>
    /// Complete set of layouts to be installed. Once a layout is removed from this,
    /// it's uninstalled.
    /// </summary>
    internal sealed record IntonerLayoutPolicySnapshot(
        string SourceNamespace,
        ImmutableArray<IntonerLayoutPolicyEntry> Entries);

    /// <summary>
    /// Loads and unloads Intoner sources through a reconcile loop. The IntonerLayoutReceivePolicy
    /// tells this coordinator which layouts are desired. Background tasks in this coordinator
    /// prepare them for installation (ex: downloading files). Afterward, they're installed.
    /// </summary>
    internal sealed partial class IntonerLayoutCoordinator : BackgroundService
    {
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
        private const int MaximumCommandsPerPass = 256;
        private const string SourcePrefix = "Lightless.Intoner/v1/";

        private abstract record Command;

        private sealed record ControlWakeCommand : Command;

        // Used for tests, exclusively.
        private sealed record BarrierCommand(TaskCompletionSource Completion) : Command;

        private sealed record PreparationCommand(
            InstallationIdentity Identity,
            CancellationToken Attempt,
            IntonerLayoutPreparationResult Result) : Command;

        private sealed record InstallationFailure(string Message, long? RetryAt);

        // Used to dedupe multiple layouts with identical content, in case someone subscribes to the same
        // layout multiple times, for whatever reason.
        private readonly record struct IntonerLayoutInstallKey(string Value)
        {
            internal static IntonerLayoutInstallKey From(IntonerLayoutRefDto layout)
            {
                return new IntonerLayoutInstallKey(layout.SnapshotSha256.ToLowerInvariant());
            }
        }

        private readonly record struct InstallationIdentity(string SourceNamespace, IntonerLayoutInstallKey LayoutKey);

        private sealed class ActivationState(IntonerLayoutPolicyEntry entry)
        {
            internal IntonerLayoutPolicyEntry Entry { get; set; } = entry;

            internal IntonerLayoutInstallKey? RetainedKey { get; set; }
        }

        private readonly ILogger<IntonerLayoutCoordinator> _logger;
        private readonly LightlessMediator _mediator;
        private readonly IIntonerIpcAdapter _intoner;
        private readonly IIntonerLayoutPreparer _preparer;
        private readonly IManagedCachePathLeaseProvider _managedCacheLeases;
        private readonly TimeSpan _retryDelay;
        private readonly TimeProvider _time;
        private readonly Lock _controlMailboxLock = new();
        private readonly RuntimeScopeWorkTracker _preparationWork = new();
        private Task? _shutdownTask;

        private readonly Channel<Command> _commands = Channel.CreateUnbounded<Command>(
            new UnboundedChannelOptions
            {
                SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false,
            });

        private readonly Dictionary<InstallationIdentity, InstallationState> _states = [];
        private readonly Dictionary<IntonerLayoutActivationKeyDto, ActivationState> _activations = [];
        private IntonerLayoutPolicySnapshot? _pendingPolicy;
        private IntonerApi.IntonerApiAvailability? _pendingAvailability;
        private bool _sceneObservationPending;
        private bool _refreshPending;
        private bool _controlWakeQueued;
        private volatile bool _stopping;
        private string? _currentSourceNamespace;
        private Guid? _observedHost;
        private bool _hostObservationCurrent;
        private string? _observationProblem;
        private long? _observationRetryAt;
        private IntonerApi.IntonerApiAvailability _availability = new(IntonerApi.IntonerApiConnectionStatus.Unavailable);
        private IntonerLayoutCoordinatorSnapshot _snapshot = IntonerLayoutCoordinatorSnapshot.Initial;

        public IntonerLayoutCoordinator(ILogger<IntonerLayoutCoordinator> logger, LightlessMediator mediator,
            IIntonerIpcAdapter intoner, IIntonerLayoutPreparer preparer,
            IManagedCachePathLeaseProvider managedCacheLeases) : this(logger, mediator, intoner, preparer,
            managedCacheLeases, RetryDelay)
        {
        }

        internal IntonerLayoutCoordinator(ILogger<IntonerLayoutCoordinator> logger, LightlessMediator mediator,
            IIntonerIpcAdapter intoner, IIntonerLayoutPreparer preparer, IManagedCachePathLeaseProvider managedCacheLeases,
            TimeSpan retryDelay, TimeProvider? timeProvider = null)
        {
            if (retryDelay <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(retryDelay));
            }

            _logger = logger;
            _mediator = mediator;
            _intoner = intoner;
            _preparer = preparer;
            _managedCacheLeases = managedCacheLeases;
            _retryDelay = retryDelay;
            _time = timeProvider ?? TimeProvider.System;
        }

        internal IntonerLayoutCoordinatorSnapshot Current => Volatile.Read(ref _snapshot);

        internal Task DrainForTestsAsync()
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_commands.Writer.TryWrite(new BarrierCommand(completion)))
            {
                completion.SetException(new ObjectDisposedException(nameof(IntonerLayoutCoordinator)));
            }

            return completion.Task;
        }

        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            await base.StartAsync(cancellationToken).ConfigureAwait(false);
            _intoner.AvailabilityChanged += OnAvailabilityChanged;
            _intoner.SceneChanged += OnSceneChanged;
            QueueAvailability(_intoner.RefreshAvailability());
        }

        public override Task StopAsync(CancellationToken cancellationToken)
        {
            lock (_controlMailboxLock)
            {
                if (_shutdownTask is not null)
                {
                    return _shutdownTask;
                }

                _intoner.AvailabilityChanged -= OnAvailabilityChanged;
                _intoner.SceneChanged -= OnSceneChanged;
                _stopping = true;
                _commands.Writer.TryComplete();
                Task preparations = _preparationWork.ShutdownAsync();
                return _shutdownTask = Task.Run(() => StopCoreAsync(preparations, cancellationToken));
            }
        }

        private Task StopCoreAsync(Task preparations, CancellationToken cancellationToken)
        {
            return ShutdownSequence.RunAsync(
                () => base.StopAsync(cancellationToken),
                () => ExecuteTask ?? Task.CompletedTask,
                () => preparations,
                () =>
                {
                    _preparationWork.Dispose();
                    return Task.CompletedTask;
                });
        }

        public override void Dispose()
        {
            try
            {
                StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            }
            finally
            {
                base.Dispose();
            }
        }

        internal void SubmitPolicy(IntonerLayoutPolicySnapshot snapshot)
        {
            lock (_controlMailboxLock)
            {
                if (_stopping)
                {
                    return;
                }

                _pendingPolicy = snapshot;
                QueueControlWakeUnderLock();
            }
        }

        private void OnAvailabilityChanged(IntonerApi.IntonerApiAvailability availability)
        {
            QueueAvailability(availability);
        }

        private void OnSceneChanged(IntonerApi.ObjectSceneChanged _)
        {
            lock (_controlMailboxLock)
            {
                if (_stopping)
                {
                    return;
                }

                _sceneObservationPending = true;
                QueueControlWakeUnderLock();
            }
        }

        private void QueueAvailability(IntonerApi.IntonerApiAvailability availability)
        {
            lock (_controlMailboxLock)
            {
                if (_stopping)
                {
                    return;
                }

                _pendingAvailability = availability;
                QueueControlWakeUnderLock();
            }
        }

        internal void QueueRefresh()
        {
            lock (_controlMailboxLock)
            {
                if (_stopping)
                {
                    return;
                }

                _refreshPending = true;
                QueueControlWakeUnderLock();
            }
        }

        private void QueueControlWakeUnderLock()
        {
            if (!_controlWakeQueued)
            {
                _controlWakeQueued = true;
                _commands.Writer.TryWrite(new ControlWakeCommand());
            }
        }

        protected override async Task ExecuteAsync(CancellationToken cancellationToken)
        {
            List<TaskCompletionSource> barriers = [];
            try
            {
                while (!_stopping && await WaitForWorkAsync(cancellationToken).ConfigureAwait(false))
                {
                    var observeRuntime = false;
                    var processed = 0;
                    while (!_stopping &&
                           !cancellationToken.IsCancellationRequested &&
                           processed++ < MaximumCommandsPerPass &&
                           _commands.Reader.TryRead(out var command))
                    {
                        if (command is ControlWakeCommand)
                        {
                            observeRuntime |= ApplyPendingUpdates();
                        }
                        else if (command is BarrierCommand barrier)
                        {
                            barriers.Add(barrier.Completion);
                        }
                        else if (command is PreparationCommand preparation)
                        {
                            try
                            {
                                ApplyPreparation(preparation);
                            }
                            catch
                            {
                                DisposePreparation(preparation.Result);
                                throw;
                            }
                        }
                    }

                    if (_stopping)
                    {
                        break;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    observeRuntime |= RetryDueWork();
                    ReconcileAll(cancellationToken);
                    if (observeRuntime && !_stopping)
                    {
                        ObserveRuntime();
                    }

                    if (_stopping)
                    {
                        break;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    PublishSnapshot();
                    foreach (var barrier in barriers)
                    {
                        barrier.TrySetResult();
                    }

                    barriers.Clear();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Intoner layout reconciliation stopped unexpectedly");
            }
            finally
            {
                foreach (var barrier in barriers)
                {
                    barrier.TrySetCanceled();
                }

                lock (_controlMailboxLock)
                {
                    _stopping = true;
                    _commands.Writer.TryComplete();
                }

                try
                {
                    List<Func<Task>> cleanupSteps = [];
                    foreach (var state in _states.Values)
                    {
                        cleanupSteps.Add(() =>
                        {
                            state.CancelPreparation();
                            return Task.CompletedTask;
                        });
                    }

                    cleanupSteps.Add(() =>
                    {
                        RemoveOwnedSourcesOnShutdown();
                        return Task.CompletedTask;
                    });
                    await ShutdownSequence.RunAsync(cleanupSteps.ToArray()).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not clean up Intoner sources during shutdown");
                }
                finally
                {
                    while (_commands.Reader.TryRead(out var pending))
                    {
                        if (pending is PreparationCommand preparation)
                        {
                            DisposePreparation(preparation.Result);
                        }
                        else if (pending is BarrierCommand barrier)
                        {
                            barrier.Completion.TrySetCanceled();
                        }
                    }

                    foreach (var state in _states.Values)
                    {
                        state.Dispose();
                    }

                    _states.Clear();
                }
            }
        }

        private async Task<bool> WaitForWorkAsync(CancellationToken cancellationToken)
        {
            var retryAt = _states.Values.Select(static state => state.Failure?.RetryAt).Append(_observationRetryAt).Min();
            if (retryAt is null)
            {
                return await _commands.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
            }

            var delay = _time.GetElapsedTime(_time.GetTimestamp(), retryAt.Value);
            if (delay <= TimeSpan.Zero)
            {
                return true;
            }

            using var deadline = new CancellationTokenSource(delay, _time);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            if (_time.GetTimestamp() >= retryAt.Value)
            {
                return true;
            }

            try
            {
                return await _commands.Reader.WaitToReadAsync(wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return true;
            }
        }

        private bool RetryDueWork()
        {
            var now = _time.GetTimestamp();
            foreach (var state in _states.Values)
            {
                state.RetryIfDue(now);
            }

            if (_observationRetryAt is not { } retryAt || retryAt > now)
            {
                return false;
            }

            _observationRetryAt = null;
            RefreshAvailability();
            return true;
        }

        private bool ApplyPendingUpdates()
        {
            IntonerLayoutPolicySnapshot? policy;
            IntonerApi.IntonerApiAvailability? availability;
            bool refresh;
            bool observeRuntime;
            lock (_controlMailboxLock)
            {
                policy = _pendingPolicy;
                availability = _pendingAvailability;
                refresh = _refreshPending;
                observeRuntime = _sceneObservationPending || refresh;
                _pendingPolicy = null;
                _pendingAvailability = null;
                _refreshPending = false;
                _sceneObservationPending = false;
                _controlWakeQueued = false;
            }

            if (availability is not null)
            {
                ApplyAvailability(availability);
            }

            if (refresh)
            {
                RefreshAvailability();
            }

            if (policy is not null)
            {
                ApplyPolicy(policy);
            }

            return observeRuntime;
        }

        private void ApplyPolicy(IntonerLayoutPolicySnapshot policy)
        {
            if (!string.Equals(_currentSourceNamespace, policy.SourceNamespace, StringComparison.Ordinal))
            {
                _currentSourceNamespace = policy.SourceNamespace;
                _activations.Clear();
            }

            var present = policy.Entries.Select(static entry => entry.ActivationKey).ToHashSet();
            foreach (var key in _activations.Keys.Where(key => !present.Contains(key)).ToArray())
            {
                _activations.Remove(key);
            }

            foreach (var entry in policy.Entries)
            {
                if (!_activations.TryGetValue(entry.ActivationKey, out var activation))
                {
                    activation = new ActivationState(entry);
                    _activations.Add(entry.ActivationKey, activation);
                }

                activation.Entry = entry;
                if (entry.Desired.Kind == IntonerLayoutDesiredKind.WantNone)
                {
                    activation.RetainedKey = null;
                }
                else if (entry.Desired.Kind == IntonerLayoutDesiredKind.Unknown &&
                         activation.RetainedKey is null &&
                         entry.Summary is not null)
                {
                    activation.RetainedKey = IntonerLayoutInstallKey.From(entry.Summary.LayoutRef);
                }
            }
        }

        private bool UpdateWantedLayouts()
        {
            if (_currentSourceNamespace is not { } sourceNamespace)
            {
                return false;
            }

            var changed = false;
            var wanted = new Dictionary<IntonerLayoutInstallKey, IntonerLayoutPolicyEntry>();
            var retained = new HashSet<IntonerLayoutInstallKey>();
            var hasUnmappedUnknown = false;
            foreach (var activation in _activations.Values)
            {
                var entry = activation.Entry;
                if (entry.Desired is { Kind: IntonerLayoutDesiredKind.Want, LayoutRef: not null } &&
                    entry.Summary is not null)
                {
                    var key = IntonerLayoutInstallKey.From(entry.Desired.LayoutRef);
                    wanted.TryAdd(key, entry);
                    var state = _states.GetValueOrDefault(new InstallationIdentity(sourceNamespace, key));
                    if (state?.Installed is not null &&
                        (activation.RetainedKey is null ||
                         LayoutInstallKeysEqual(state.Installed.AppliedLayout, entry.Desired.LayoutRef)))
                    {
                        activation.RetainedKey = key;
                    }
                }

                if (activation.RetainedKey is { } retainedKey)
                {
                    retained.Add(retainedKey);
                }
                else if (entry.Desired.Kind == IntonerLayoutDesiredKind.Unknown)
                {
                    hasUnmappedUnknown = true;
                }
            }

            foreach (var (key, entry) in wanted)
            {
                changed |= GetOrCreate(new InstallationIdentity(sourceNamespace, key))
                    .SetDesired(entry.Desired, entry.Summary, entry.ActivationKey);
            }

            foreach (var state in _states.Values)
            {
                var inScope = string.Equals(state.Identity.SourceNamespace, sourceNamespace, StringComparison.Ordinal);
                var key = state.Identity.LayoutKey;
                if (inScope && wanted.ContainsKey(key))
                {
                    continue;
                }

                var preserve = inScope && (retained.Contains(key) || (hasUnmappedUnknown && state.Installed is not null));
                changed |= state.SetDesired(
                    preserve ? IntonerLayoutDesiredState.Unknown : IntonerLayoutDesiredState.WantNone, state.Summary,
                    state.RequestedBy);
            }

            return changed;
        }

        private void RefreshAvailability()
        {
            try
            {
                ApplyAvailability(_intoner.RefreshAvailability());
                if (CanMutate)
                {
                    _hostObservationCurrent = false;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not refresh Intoner availability");
            }
        }

        private void ApplyAvailability(IntonerApi.IntonerApiAvailability availability)
        {
            var hostChanged = _availability.Info?.InstanceId != availability.Info?.InstanceId;
            _availability = availability;
            if (!CanMutate || hostChanged)
            {
                _hostObservationCurrent = false;
            }
        }

        private void ApplyPreparation(PreparationCommand completion)
        {
            if (!_states.TryGetValue(completion.Identity, out var state) ||
                !state.TryCompletePreparation(completion.Attempt))
            {
                DisposePreparation(completion.Result);
                return;
            }

            switch (completion.Result)
            {
                case IntonerLayoutPreparationResult.Success success:
                    state.SetPreparedLayout(success.Layout);
                    break;
                case IntonerLayoutPreparationResult.Failure failure:
                    RecordFailure(state, failure.Message, failure.Retryable);
                    break;
            }
        }

        private void ReconcileAll(CancellationToken cancellationToken)
        {
            if (CanMutate && !_hostObservationCurrent && !TryObserveOwnedSources())
            {
                return;
            }

            UpdateWantedLayouts();
            foreach (var state in _states.Values.ToArray())
            {
                if (_stopping)
                {
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    Reconcile(state, cancellationToken);
                }
                catch (Exception ex)
                {
                    RecordFailure(state, $"Intoner reconciliation failed: {ex.Message}", true);
                    _logger.LogError(ex, "Intoner layout reconciliation failed for {SourceId}", state.SourceId);
                }
            }

            if (UpdateWantedLayouts())
            {
                _commands.Writer.TryWrite(new ControlWakeCommand());
            }

            foreach (var state in _states.Values.Where(static state => state.CanForget).ToArray())
            {
                _states.Remove(state.Identity);
            }
        }

        private void Reconcile(InstallationState state, CancellationToken cancellationToken)
        {
            if (state.Desired.Kind == IntonerLayoutDesiredKind.Unknown || !CanMutate || !_hostObservationCurrent)
            {
                state.CancelPreparation();
                return;
            }

            if (state.Desired.Kind == IntonerLayoutDesiredKind.WantNone)
            {
                ReconcileRemoval(state);
                return;
            }

            ReconcileWantedLayout(state, cancellationToken);
        }

        private void ReconcileRemoval(InstallationState state)
        {
            state.DiscardPreparation();
            if (state.Installed is null)
            {
                state.ConfirmAbsent();
                return;
            }

            if (state.Failure is null)
            {
                Remove(state);
            }
        }

        private void ReconcileWantedLayout(InstallationState state, CancellationToken cancellationToken)
        {
            var desiredRef = state.Desired.LayoutRef!;
            if (state.Installed is not null && LayoutInstallKeysEqual(state.Installed.AppliedLayout, desiredRef))
            {
                state.ClearFailure();
                return;
            }

            if (state.Failure is not null)
            {
                return;
            }

            if (state.Prepared is null || !LayoutInstallKeysEqual(state.Prepared.LayoutRef, desiredRef))
            {
                StartPreparation(state, cancellationToken);
                return;
            }

            if (state.Installed is { CanAdopt: true } installed && installed.Matches(state.Prepared))
            {
                state.AcceptPreparedLayout(installed.Source);
                return;
            }

            ApplyPreparedLayout(state);
        }

        private void StartPreparation(InstallationState state, CancellationToken cancellationToken)
        {
            lock (_controlMailboxLock)
            {
                if (_stopping || state.IsPreparing || state.Summary is null)
                {
                    return;
                }

                var identity = state.Identity;
                var summary = state.Summary;
                var requestedBy = state.RequestedBy ??
                                  throw new InvalidOperationException("A wanted Intoner layout has no requesting activation.");
                var attempt = state.BeginPreparation(cancellationToken);
                _preparationWork.TryRun(
                    token => PrepareAndReportAsync(identity, requestedBy, summary, attempt, token), attempt, out _);
            }
        }

        private async Task PrepareAndReportAsync(InstallationIdentity identity, IntonerLayoutActivationKeyDto requestedBy,
            IntonerLayoutSummaryDto summary, CancellationToken attempt, CancellationToken cancellationToken)
        {
            IntonerLayoutPreparationResult result;
            try
            {
                result = await _preparer.PrepareAsync(requestedBy, summary, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Intoner layout preparation failed unexpectedly");
                result = new IntonerLayoutPreparationResult.Failure(ex.Message, true);
            }

            if (!_commands.Writer.TryWrite(new PreparationCommand(identity, attempt, result)))
            {
                DisposePreparation(result);
            }
        }

        private static void DisposePreparation(IntonerLayoutPreparationResult result)
        {
            if (result is IntonerLayoutPreparationResult.Success success)
            {
                success.Layout.Dispose();
            }
        }

        private void ApplyPreparedLayout(InstallationState state)
        {
            var request = state.CreateApplyRequest();
            var call = _intoner.ApplyTemporarySource(request);
            if (!call.IsSuccess || call.Value is null)
            {
                HandleIpcFailure(state, call.Status, call.Availability, call.Message);
                return;
            }

            var receipt = call.Value;
            if (receipt.IsAccepted || receipt.Status == IntonerApi.TemporarySourceMutationStatus.AlreadyApplied)
            {
                state.AcceptApply(request, receipt);
                return;
            }

            HandleRejectedMutation(state, receipt);
        }

        private void Remove(InstallationState state)
        {
            var call = _intoner.RemoveTemporarySource(state.CreateRemoveRequest());
            if (!call.IsSuccess || call.Value is null)
            {
                HandleIpcFailure(state, call.Status, call.Availability, call.Message);
                return;
            }

            var receipt = call.Value;
            if (receipt.IsAccepted || receipt.Status == IntonerApi.TemporarySourceMutationStatus.AlreadyApplied)
            {
                state.AcceptRemoval(receipt);
                return;
            }

            HandleRejectedMutation(state, receipt);
        }

        private void HandleRejectedMutation(InstallationState state, IntonerApi.TemporarySourceMutationResult receipt)
        {
            var message = string.IsNullOrWhiteSpace(receipt.Message)
                ? $"Intoner rejected the source mutation ({receipt.Status})."
                : receipt.Message;
            if (receipt.Status is IntonerApi.TemporarySourceMutationStatus.StaleRevision
                or IntonerApi.TemporarySourceMutationStatus.SourceMismatch
                or IntonerApi.TemporarySourceMutationStatus.ObjectNotFound)
            {
                _hostObservationCurrent = false;
                _observationProblem = message;
                ScheduleObservationRetry();
                return;
            }

            RecordFailure(state, message, false);
        }

        private void HandleIpcFailure(InstallationState state, IntonerIpcCallStatus status,
            IntonerApi.IntonerApiAvailability availability, string message)
        {
            message = string.IsNullOrWhiteSpace(message) ? "Intoner is unavailable." : message;
            if (status == IntonerIpcCallStatus.Unavailable)
            {
                _availability = availability;
                _hostObservationCurrent = false;
                _observationProblem = message;
                return;
            }

            if (status == IntonerIpcCallStatus.InvalidRequest)
            {
                RecordFailure(state, message, false);
                return;
            }

            _availability = availability;
            _hostObservationCurrent = false;
            RecordFailure(state, message, true);
        }

        private bool TryObserveOwnedSources()
        {
            try
            {
                return ObserveOwnedSources();
            }
            catch (Exception ex)
            {
                MarkOwnedSourceObservationFailed(ex);
                return false;
            }
        }

        private bool ObserveOwnedSources()
        {
            var call = _intoner.GetOwnedTemporarySources();
            if (!call.IsSuccess || call.Value is null || call.Availability.Info?.InstanceId is not { } host)
            {
                _availability = call.Availability;
                MarkOwnedSourceObservationUnavailable(string.IsNullOrWhiteSpace(call.Message)
                    ? "Intoner-owned temporary sources could not be observed."
                    : call.Message);
                return false;
            }

            var hostChanged = _observedHost != host;
            var observed = new HashSet<InstallationIdentity>();
            foreach (var source in call.Value)
            {
                if (!TryParseSourceId(source.SourceId, out var identity))
                {
                    continue;
                }

                observed.Add(identity);
                var state = GetOrCreate(identity);
                state.ObserveInstalled(ObservedIntonerLayout.Recover(source, state.Installed, hostChanged,
                    _managedCacheLeases));
                if (!state.Installed!.CanAdopt)
                {
                    ScheduleObservationRetry();
                }
            }

            foreach (var state in _states.Values.Where(state => !observed.Contains(state.Identity)))
            {
                state.ObserveAbsent(hostChanged);
            }

            _observedHost = host;
            _availability = call.Availability;
            _hostObservationCurrent = true;
            _observationProblem = null;
            return true;
        }

        private void MarkOwnedSourceObservationFailed(Exception exception)
        {
            _logger.LogWarning(exception, "Could not observe Lightless-owned Intoner temporary sources");
            MarkOwnedSourceObservationUnavailable(
                $"Lightless-owned Intoner sources could not be observed: {exception.Message}");
        }

        private void MarkOwnedSourceObservationUnavailable(string message)
        {
            _hostObservationCurrent = false;
            _observationProblem = message;
            ScheduleObservationRetry();
        }

        private void ScheduleObservationRetry()
        {
            _observationRetryAt ??= NextRetryAt();
        }

        private long NextRetryAt()
        {
            return _time.GetTimestamp() + (long)Math.Ceiling(_retryDelay.TotalSeconds * _time.TimestampFrequency);
        }

        private void ObserveRuntime()
        {
            if (!CanMutate || !_hostObservationCurrent)
            {
                return;
            }

            IntonerIpcCallResult<IntonerApi.ObjectSceneSnapshot> call;
            try
            {
                call = _intoner.GetSceneRuntime();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not observe Intoner runtime state");
                return;
            }

            if (!call.IsSuccess || call.Value is null)
            {
                return;
            }

            var runtimeByObject = new Dictionary<Guid, IntonerApi.RuntimeObjectState>();
            foreach (var runtime in call.Value.RuntimeStates)
            {
                runtimeByObject[runtime.Id] = runtime;
            }

            foreach (var state in _states.Values)
            {
                if (state.Installed is not { } installed)
                {
                    state.SetRuntime(IntonerLayoutRuntimeState.NotInstalled, null);
                    continue;
                }

                bool? affectsCurrentLocation = installed.AppliedLayout is null
                    ? null
                    : installed.Source.Objects.Any(item =>
                        item.CreatedIn.WorldId == call.Value.CurrentLocation.WorldId &&
                        item.CreatedIn.TerritoryId == call.Value.CurrentLocation.TerritoryId &&
                        item.CreatedIn.DivisionId == call.Value.CurrentLocation.DivisionId &&
                        item.CreatedIn.WardId == call.Value.CurrentLocation.WardId &&
                        item.CreatedIn.HouseId == call.Value.CurrentLocation.HouseId &&
                        item.CreatedIn.RoomId == call.Value.CurrentLocation.RoomId);

                var sceneSource = call.Value.LoadedLayouts.FirstOrDefault(source =>
                    source.Type == IntonerApi.LoadedObjectLayoutType.Temporary &&
                    source.SourceSessionId == installed.Source.SessionId &&
                    source.Revision == installed.Source.Revision);
                var runtime = (sceneSource?.Objects.Select(static item => item.Id) ?? [])
                    .Select(runtimeByObject.GetValueOrDefault)
                    .OfType<IntonerApi.RuntimeObjectState>()
                    .ToArray();
                state.SetRuntime(DeriveRuntime(runtime), affectsCurrentLocation);
            }
        }

        private void RecordFailure(InstallationState state, string message, bool retry)
        {
            state.RecordFailure(message, retry ? NextRetryAt() : null);
        }

        private InstallationState GetOrCreate(InstallationIdentity identity)
        {
            if (_states.TryGetValue(identity, out var state))
            {
                return state;
            }

            state = new InstallationState { Identity = identity };
            _states.Add(identity, state);
            return state;
        }

        private bool CanMutate =>
            _availability.IsAvailable && _availability.Info!.Supports(IntonerApi.ObjectApiCapabilities.TemporarySources);

        private void RemoveOwnedSourcesOnShutdown()
        {
            var sources = _intoner.GetOwnedTemporarySources();
            if (!sources.IsSuccess || sources.Value is null)
            {
                _logger.LogDebug("Could not query Intoner sources during shutdown: {Message}", sources.Message);
                return;
            }

            foreach (var source in sources.Value)
            {
                if (!TryParseSourceId(source.SourceId, out _))
                {
                    continue;
                }

                try
                {
                    var result = _intoner.RemoveTemporarySource(new IntonerApi.TemporarySourceRemoveRequest(
                        source.SourceId, source.SessionId, source.Revision + 1));
                    if (!result.IsSuccess ||
                        result.Value is null ||
                        (!result.Value.IsAccepted &&
                         result.Value.Status != IntonerApi.TemporarySourceMutationStatus.AlreadyApplied))
                    {
                        _logger.LogDebug("Could not remove Intoner source {SourceId} during shutdown: {Message}",
                            source.SourceId, result.Value?.Message ?? result.Message);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not remove Intoner source {SourceId} during shutdown", source.SourceId);
                }
            }
        }

        private static string CreateSourceId(InstallationIdentity identity)
        {
            return string.Concat(SourcePrefix, identity.SourceNamespace, "/l/", identity.LayoutKey.Value);
        }

        private static bool TryParseSourceId(string sourceId, out InstallationIdentity identity)
        {
            identity = default;
            if (!sourceId.StartsWith(SourcePrefix, StringComparison.Ordinal))
            {
                return false;
            }

            var components = sourceId[SourcePrefix.Length..].Split('/');
            if (components.Length != 3 ||
                components[0].Length != 64 ||
                components[0].Any(static character => !Uri.IsHexDigit(character)) ||
                !string.Equals(components[1], "l", StringComparison.Ordinal) ||
                components[2].Length != 64 ||
                components[2].Any(static character => !Uri.IsHexDigit(character)))
            {
                return false;
            }

            identity = new InstallationIdentity(components[0].ToLowerInvariant(),
                new IntonerLayoutInstallKey(components[2].ToLowerInvariant()));
            return true;
        }

        private static bool LayoutInstallKeysEqual(IntonerLayoutRefDto? left, IntonerLayoutRefDto? right)
        {
            return ReferenceEquals(left, right) ||
                   (left is not null &&
                    right is not null &&
                    IntonerLayoutInstallKey.From(left) == IntonerLayoutInstallKey.From(right));
        }
    }
}