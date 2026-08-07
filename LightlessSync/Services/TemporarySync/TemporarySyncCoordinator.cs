using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.User;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.TemporarySync;

public sealed class TemporarySyncCoordinator : MediatorSubscriberBase, IHostedService
{
    private readonly Lock _stateLock = new();
    private readonly ITemporarySyncTransport _transport;
    private readonly ITemporarySyncPairSink _pairSink;
    private readonly SourceRegistration[] _sources;
    private readonly PendingOperation[] _pendingOperations;
    private readonly TimeProvider _timeProvider;

    private CancellationToken _hostToken;
    private CancellationTokenSource? _connectionCts;
    private Task _worker = Task.CompletedTask;
    private long _connectionGeneration;
    private bool _connected;
    private int _workerRunning;

    public TemporarySyncCoordinator(
        ILogger<TemporarySyncCoordinator> logger,
        LightlessMediator mediator,
        ITemporarySyncTransport transport,
        ITemporarySyncPairSink pairSink,
        IEnumerable<ITemporarySyncSource> sources)
        : this(logger, mediator, transport, pairSink, sources, TimeProvider.System)
    {
    }

    internal TemporarySyncCoordinator(
        ILogger<TemporarySyncCoordinator> logger,
        LightlessMediator mediator,
        ITemporarySyncTransport transport,
        ITemporarySyncPairSink pairSink,
        IEnumerable<ITemporarySyncSource> sources,
        TimeProvider timeProvider) : base(logger, mediator)
    {
        _transport = transport;
        _pairSink = pairSink;
        _timeProvider = timeProvider;
        _sources = sources
            .Select(static source => new SourceRegistration(source, new TemporarySyncSourceState(source.Source)))
            .ToArray();
        _pendingOperations = new PendingOperation[_sources.Length];

        if (_sources.Select(static registration => registration.Source.Source).Distinct().Count() != _sources.Length)
        {
            throw new InvalidOperationException("Temporary sync sources must be unique");
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _hostToken = cancellationToken;
        foreach (SourceRegistration registration in _sources)
        {
            registration.Source.ObservationChanged += OnSourceObservationChanged;
        }

        Mediator.Subscribe<ConnectedMessage>(this, message => SetConnected(message.Connection));
        Mediator.Subscribe<DisconnectedMessage>(this, _ => SetDisconnected());
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => SetDisconnected());
        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => CaptureSources());

        if (_transport.IsConnected)
        {
            SetConnected(_transport.Capabilities);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (SourceRegistration registration in _sources)
        {
            registration.Source.ObservationChanged -= OnSourceObservationChanged;
        }

        UnsubscribeAll();
        SetDisconnected();

        try
        {
            await _worker.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // host shutdown owns the cancellation deadline
        }
    }

    private void SetConnected(ConnectionDto connection)
        => SetConnected(connection.ServerCapabilities.TemporarySync);

    private void SetConnected(TemporarySyncCapabilitiesDto capabilities)
    {
        CancellationTokenSource? previous;
        lock (_stateLock)
        {
            previous = _connectionCts;
            _connectionCts = CancellationTokenSource.CreateLinkedTokenSource(_hostToken);
            _connected = true;
            _connectionGeneration++;
            foreach (SourceRegistration registration in _sources)
            {
                registration.Capability = capabilities.Supported
                    ? capabilities.Sources.FirstOrDefault(capability =>
                        capability.Source == registration.Source.Source
                        && capability.MaxObservedPeers > 0
                        && capability.ClaimTtlSeconds > 0)
                    : null;
                registration.CaptureFailureLogged = false;
                registration.State.Reset();
                registration.SessionResetPending = true;
            }
        }

        CancelAndDispose(previous);
    }

    internal void SetDisconnected()
    {
        CancellationTokenSource? previous;
        lock (_stateLock)
        {
            previous = _connectionCts;
            _connectionCts = null;
            _connected = false;
            _connectionGeneration++;

            foreach (SourceRegistration registration in _sources)
            {
                registration.Capability = null;
                registration.CaptureFailureLogged = false;
                registration.State.Reset();
                registration.SessionResetPending = true;
            }
        }

        CancelAndDispose(previous);
    }

    internal void CaptureSources()
    {
        long generation;
        lock (_stateLock)
        {
            if (!_connected || _connectionCts == null)
            {
                return;
            }

            generation = _connectionGeneration;
            bool hasWork = false;
            foreach (SourceRegistration registration in _sources)
            {
                if (registration.SessionResetPending
                    || registration.State.HasPendingWork
                    || (registration.Capability != null && registration.Source.IsEnabled))
                {
                    hasWork = true;
                    break;
                }
            }

            if (!hasWork)
            {
                return;
            }
        }

        if (Interlocked.Exchange(ref _workerRunning, 1) != 0)
        {
            return;
        }

        bool workerStarted = false;
        try
        {
            int operationCount = 0;
            foreach (SourceRegistration registration in _sources)
            {
                ITemporarySyncSource source = registration.Source;
                bool sessionResetPending;
                lock (_stateLock)
                {
                    if (!_connected || generation != _connectionGeneration)
                    {
                        return;
                    }

                    sessionResetPending = registration.SessionResetPending;
                    registration.SessionResetPending = false;
                }

                try
                {
                    if (sessionResetPending)
                    {
                        source.ResetSession();
                    }
                }
                catch (Exception ex)
                {
                    lock (_stateLock)
                    {
                        registration.SessionResetPending |= sessionResetPending;
                    }

                    if (!registration.CaptureFailureLogged)
                    {
                        Logger.LogWarning(ex, "Failed to prepare temporary sync source {source}", source.Source);
                        registration.CaptureFailureLogged = true;
                    }

                    continue;
                }

                if (sessionResetPending)
                {
                    registration.CaptureFailureLogged = false;
                }

                bool enabled = source.IsEnabled;
                TemporarySyncObservation observation = TemporarySyncObservation.Unavailable;
                if (enabled && registration.Capability != null)
                {
                    try
                    {
                        observation = source.Capture();
                        registration.CaptureFailureLogged = false;
                    }
                    catch (Exception ex)
                    {
                        if (!registration.CaptureFailureLogged)
                        {
                            Logger.LogWarning(ex, "Failed to read temporary sync source {source}", source.Source);
                            registration.CaptureFailureLogged = true;
                        }
                    }
                }

                TemporarySyncOperation operation;
                lock (_stateLock)
                {
                    if (!_connected || generation != _connectionGeneration)
                    {
                        return;
                    }

                    operation = registration.State.Plan(
                        enabled,
                        observation,
                        registration.Capability,
                        _timeProvider.GetUtcNow());
                }

                if (operation.Kind != TemporarySyncOperationKind.None)
                {
                    _pendingOperations[operationCount++] = new PendingOperation(registration, operation);
                }
            }

            if (operationCount == 0)
            {
                return;
            }

            _worker = ProcessOperationsAsync(generation, operationCount);
            workerStarted = true;
        }
        finally
        {
            if (!workerStarted)
            {
                Interlocked.Exchange(ref _workerRunning, 0);
            }
        }
    }

    private async Task ProcessOperationsAsync(long generation, int operationCount)
    {
        try
        {
            for (int i = 0; i < operationCount; i++)
            {
                PendingOperation pending = _pendingOperations[i];
                CancellationToken cancellationToken;
                lock (_stateLock)
                {
                    if (!_connected || generation != _connectionGeneration || _connectionCts == null)
                    {
                        return;
                    }

                    cancellationToken = _connectionCts.Token;
                }

                try
                {
                    IReadOnlyList<TemporarySyncPairDto> pairs = pending.Operation.Kind == TemporarySyncOperationKind.Replace
                        ? await _transport.ReplaceClaimsAsync(
                            pending.Operation.Source,
                            pending.Operation.Revision,
                            pending.Operation.ObservedHashedCids,
                            cancellationToken).ConfigureAwait(false)
                        : await _transport.ClearClaimsAsync(
                            pending.Operation.Source,
                            cancellationToken).ConfigureAwait(false);

                    bool applySnapshot;
                    lock (_stateLock)
                    {
                        applySnapshot = _connected && generation == _connectionGeneration;
                        if (applySnapshot)
                        {
                            applySnapshot = pending.Registration.State.Commit(
                                pending.Operation,
                                _timeProvider.GetUtcNow());
                        }
                    }

                    if (applySnapshot)
                    {
                        _pairSink.Reconcile(pairs, () => IsCurrentGeneration(generation));
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    lock (_stateLock)
                    {
                        if (_connected && generation == _connectionGeneration)
                        {
                            pending.Registration.State.RecordFailure(
                                pending.Operation,
                                _timeProvider.GetUtcNow());
                        }
                    }

                    Logger.LogWarning(ex, "Failed to update temporary sync source {source}", pending.Operation.Source);
                }
            }
        }
        finally
        {
            Array.Clear(_pendingOperations, 0, operationCount);
            Interlocked.Exchange(ref _workerRunning, 0);
        }
    }

    private bool IsCurrentGeneration(long generation)
    {
        lock (_stateLock)
        {
            return _connected && generation == _connectionGeneration;
        }
    }

    private void OnSourceObservationChanged(ITemporarySyncSource source)
    {
        lock (_stateLock)
        {
            SourceRegistration registration = GetRegistration(source.Source);
            registration.State.BeginTransition(
                _timeProvider.GetUtcNow(),
                registration.Capability?.ClaimTtlSeconds ?? 0);
        }

        Logger.LogTrace("Changed temporary sync source observation {source}", source.Source);
    }

    private SourceRegistration GetRegistration(TemporarySyncSource source)
    {
        foreach (SourceRegistration registration in _sources)
        {
            if (registration.Source.Source == source)
            {
                return registration;
            }
        }

        throw new InvalidOperationException($"Temporary sync source {source} is not registered");
    }

    private static void CancelAndDispose(CancellationTokenSource? cancellationTokenSource)
    {
        if (cancellationTokenSource == null)
        {
            return;
        }

        cancellationTokenSource.Cancel();
        cancellationTokenSource.Dispose();
    }

    private sealed class SourceRegistration(ITemporarySyncSource source, TemporarySyncSourceState state)
    {
        public ITemporarySyncSource Source { get; } = source;
        public TemporarySyncSourceState State { get; } = state;
        public TemporarySyncSourceCapabilitiesDto? Capability { get; set; }
        public bool CaptureFailureLogged { get; set; }
        public bool SessionResetPending { get; set; }
    }

    private readonly record struct PendingOperation(
        SourceRegistration Registration,
        TemporarySyncOperation Operation);
}

/// <summary> provides observations for one temporary sync source </summary>
public interface ITemporarySyncSource
{
    /// <summary> signals that the current observation must be captured again without immediately revoking committed claims </summary>
    event Action<ITemporarySyncSource>? ObservationChanged;

    /// <summary> gets the server source represented by this provider </summary>
    TemporarySyncSource Source { get; }

    /// <summary> gets whether the local user enabled this source </summary>
    bool IsEnabled { get; }

    /// <summary> captures the current source observation on the framework thread </summary>
    /// <returns>a stable, sorted peer snapshot, or unavailable when state cannot be read safely</returns>
    TemporarySyncObservation Capture();

    /// <summary> resets source caches for a new server session </summary>
    void ResetSession();
}

/// <summary> describes whether a temporary sync source produced an authoritative observation </summary>
public enum TemporarySyncObservationStatus : byte
{
    Unavailable,
    Ready,
}

/// <summary> contains the hashed peers currently observed by a temporary sync source </summary>
public readonly record struct TemporarySyncObservation(
    TemporarySyncObservationStatus Status,
    IReadOnlyList<string> ObservedHashedCids)
{
    public static TemporarySyncObservation Unavailable { get; } =
        new(TemporarySyncObservationStatus.Unavailable, Array.Empty<string>());

    public static TemporarySyncObservation Ready(IReadOnlyList<string> observedHashedCids)
        => new(TemporarySyncObservationStatus.Ready, observedHashedCids);
}
