using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.Dto.Intoner.Snapshot;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;
using System.Threading.Channels;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Services.Intoner
{
    internal sealed record IntonerLayoutAutoPublication(
        IntonerLayoutPublicationBindingConfig Binding,
        long LocalRevision,
        string? Description)
    {
        internal IntonerLayoutPublicationTargetDto Target => Binding.Target;
        internal Guid LocalSavedLayoutId => Binding.LocalSavedLayoutId;
        internal long ExpectedServerPublicationRevision => Binding.LastPublication!.ServerPublicationRevision;
    }

    /// <summary>
    /// Automatically publishes edits to a linked Intoner layout. There's a three-second
    /// debounce period on outbound edits.
    /// </summary>
    internal sealed class IntonerLayoutAutoPublisher : BackgroundService
    {
        internal static ImmutableArray<IntonerLayoutAutoPublication> GetPendingPublications(
            IReadOnlyCollection<IntonerLayoutPublicationBindingConfig> bindings,
            IntonerApi.SavedObjectLayoutsSnapshot savedLayouts, IntonerLayoutCatalogSnapshot catalog)
        {
            var layouts = savedLayouts.Layouts.ToDictionary(layout => layout.Id);
            var pending = ImmutableArray.CreateBuilder<IntonerLayoutAutoPublication>();
            foreach (var binding in bindings)
            {
                if (binding.LastPublication is not { } previous ||
                    !layouts.TryGetValue(binding.LocalSavedLayoutId, out var local) ||
                    local.Revision <= previous.LocalRevision)
                {
                    continue;
                }

                if (!TryGetUnchangedPublication(catalog, binding.Target, previous, out var current))
                {
                    continue;
                }

                pending.Add(new IntonerLayoutAutoPublication(binding, local.Revision, current.Description));
            }

            return pending.OrderBy(candidate => candidate.Target.Kind)
                .ThenBy(candidate => candidate.Target.GroupGID ?? string.Empty, StringComparer.Ordinal)
                .ToImmutableArray();
        }

        private static bool TryGetUnchangedPublication(IntonerLayoutCatalogSnapshot catalog,
            IntonerLayoutPublicationTargetDto target, IntonerLayoutPublishedRevisionConfig previous,
            out IntonerLayoutSummaryDto current)
        {
            current = null!;
            return catalog.IsPublicationKnown(target) &&
                   TryGetCurrentPublication(catalog, target, out current, out var revision) &&
                   revision == previous.ServerPublicationRevision &&
                   string.Equals(current.LayoutRef.SnapshotSha256, previous.SnapshotSha256,
                       StringComparison.Ordinal);
        }

        private static bool TryGetCurrentPublication(IntonerLayoutCatalogSnapshot catalog,
            IntonerLayoutPublicationTargetDto target, out IntonerLayoutSummaryDto current, out long serverRevision)
        {
            if (target.Kind == IntonerLayoutPublicationTargetKind.Personal &&
                catalog.LastKnownOwnPersonalPublication is { } personal)
            {
                current = personal;
                serverRevision = catalog.LastKnownOwnPersonalPublicationRevision;
                return true;
            }

            if (target.Kind == IntonerLayoutPublicationTargetKind.Syncshell &&
                !string.IsNullOrWhiteSpace(target.GroupGID) &&
                catalog.LastKnownEntries.TryGetValue(
                    new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Syncshell, target.GroupGID),
                    out var entry) &&
                entry.Summary is { } summary)
            {
                current = summary;
                serverRevision = entry.PublicationRevision;
                return true;
            }

            current = null!;
            serverRevision = 0;
            return false;
        }

        public IntonerLayoutAutoPublisher(ILogger<IntonerLayoutAutoPublisher> logger,
            IApiConnectionSessionSource sessionSource, IIntonerIpcAdapter intoner, IntonerLayoutCatalogService catalog,
            IntonerLayoutConfigService configuration, IntonerLayoutPublisher publisher,
            IntonerLayoutSnapshotClient snapshotClient, LightlessMediator mediator)
            : this(logger, sessionSource, intoner, catalog, configuration, publisher,
                snapshotClient, mediator, TimeProvider.System)
        {
        }

        internal IntonerLayoutAutoPublisher(ILogger<IntonerLayoutAutoPublisher> logger,
            IApiConnectionSessionSource sessionSource, IIntonerIpcAdapter intoner, IntonerLayoutCatalogService catalog,
            IntonerLayoutConfigService configuration, IntonerLayoutPublisher publisher,
            IntonerLayoutSnapshotClient snapshotClient, LightlessMediator mediator, TimeProvider timeProvider)
        {
            _logger = logger;
            _sessionSource = sessionSource;
            _intoner = intoner;
            _catalog = catalog;
            _configuration = configuration;
            _publisher = publisher;
            _snapshotClient = snapshotClient;
            _mediator = mediator;
            _timeProvider = timeProvider;
        }

        private static readonly TimeSpan SavedLayoutChangeDebounceDelay = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);

        private readonly ILogger<IntonerLayoutAutoPublisher> _logger;
        private readonly IApiConnectionSessionSource _sessionSource;
        private readonly IIntonerIpcAdapter _intoner;
        private readonly IntonerLayoutCatalogService _catalog;
        private readonly IntonerLayoutConfigService _configuration;

        private readonly IntonerLayoutPublisher _publisher;
        private readonly IntonerLayoutSnapshotClient _snapshotClient;
        private readonly LightlessMediator _mediator;
        private readonly TimeProvider _timeProvider;

        private readonly Channel<bool> _requests = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true, SingleWriter = false,
        });

        private ApiConnectionSession? _session;
        private IDisposable? _catalogSubscription;
        private ApiConnectionSession? _finalFailureSession;
        private readonly HashSet<IntonerLayoutAutoPublication> _finalFailures = [];
        private long _lastSavedLayoutChangeTimestamp = -1;
        private long? _retryStartedAt;

        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            await base.StartAsync(cancellationToken).ConfigureAwait(false);
            _sessionSource.Subscribe(OnSessionChanged);
            _intoner.AvailabilityChanged += OnAvailabilityChanged;
            _intoner.SavedLayoutsChanged += OnSavedLayoutsChanged;
            _configuration.BindingsChanged += RequestRun;
            _catalogSubscription = _catalog.Subscribe(RequestRun);
            RequestRun();
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            _sessionSource.Unsubscribe(OnSessionChanged);
            _intoner.AvailabilityChanged -= OnAvailabilityChanged;
            _intoner.SavedLayoutsChanged -= OnSavedLayoutsChanged;
            _configuration.BindingsChanged -= RequestRun;
            Interlocked.Exchange(ref _catalogSubscription, null)?.Dispose();
            Volatile.Write(ref _session, null);
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }

        private void OnSessionChanged(ApiConnectionSession? session)
        {
            Volatile.Write(ref _session, session);
            RequestRun();
        }

        private void OnAvailabilityChanged(IntonerApi.IntonerApiAvailability _)
        {
            RequestRun();
        }

        private void OnSavedLayoutsChanged(IntonerApi.SavedObjectLayoutsChanged _)
        {
            MarkSavedLayoutsChanged();
        }

        private void MarkSavedLayoutsChanged()
        {
            Interlocked.Exchange(ref _lastSavedLayoutChangeTimestamp, _timeProvider.GetTimestamp());
            RequestRun();
        }

        private void RequestRun()
        {
            _requests.Writer.TryWrite(true);
        }

        protected override async Task ExecuteAsync(CancellationToken token)
        {
            try
            {
                while (_retryStartedAt is not null || await _requests.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    if (_retryStartedAt is { } retryStartedAt)
                    {
                        var remaining = RetryDelay - _timeProvider.GetElapsedTime(retryStartedAt);
                        if (remaining > TimeSpan.Zero)
                        {
                            await Task.Delay(remaining, _timeProvider, token).ConfigureAwait(false);
                        }

                        _retryStartedAt = null;
                    }

                    while (_requests.Reader.TryRead(out _))
                    {
                    }

                    await PublishPendingAsync(token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }

        private async Task PublishPendingAsync(CancellationToken token)
        {
            await WaitForSavedLayoutsToSettleAsync(token).ConfigureAwait(false);

            var session = Volatile.Read(ref _session);
            if (session is null || _snapshotClient.GetUnavailableReason(session) is not null)
            {
                return;
            }

            if (!ReferenceEquals(_finalFailureSession, session))
            {
                _finalFailureSession = session;
                _finalFailures.Clear();
            }

            var catalogSnapshot = _catalog.Current;
            if (!Equals(catalogSnapshot.Scope,
                    IntonerLayoutCatalogScope.ForSession(session.ServiceUri, session.Connection.User.UID)))
            {
                return;
            }

            var savedLayoutsCall = _intoner.GetSavedLayouts();
            if (!savedLayoutsCall.IsSuccess || savedLayoutsCall.Value is not { } savedLayouts)
            {
                return;
            }

            var bindings = _configuration.GetBindings(session.ServiceUri, session.Connection.User.UID);
            var candidates = GetPendingPublications(bindings, savedLayouts, catalogSnapshot);
            foreach (var candidate in candidates.Where(candidate => !_finalFailures.Contains(candidate)))
            {
                try
                {
                    var result = await _publisher.PublishAsync(session, candidate.Binding,
                        candidate.ExpectedServerPublicationRevision, candidate.Description, token).ConfigureAwait(false);
                    if (result.Status == IntonerLayoutPublicationMutationStatus.Success)
                    {
                        _logger.LogInformation(
                            "Automatically published Intoner layout {LayoutId} local revision {LocalRevision} to {TargetKind} {GroupGid}",
                            candidate.LocalSavedLayoutId, candidate.LocalRevision, candidate.Target.Kind,
                            candidate.Target.GroupGID);
                        continue;
                    }

                    _finalFailures.Add(candidate);
                    NotifyManualReview(result.Message);

                    _logger.LogWarning(
                        "Automatic Intoner publication of {LayoutId} to {TargetKind} {GroupGid} was rejected with {Status}: {Message}",
                        candidate.LocalSavedLayoutId, candidate.Target.Kind, candidate.Target.GroupGID, result.Status,
                        result.Message);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested ||
                                                         session.Lifetime.IsCancellationRequested ||
                                                         _snapshotClient.GetUnavailableReason(session) is not null)
                {
                    return;
                }
                catch (IntonerSavedLayoutChangedException exception)
                {
                    _logger.LogDebug(exception,
                        "Intoner layout {LayoutId} changed during automatic publication; waiting for edits to settle",
                        candidate.LocalSavedLayoutId);
                    MarkSavedLayoutsChanged();
                    return;
                }
                catch (Exception exception) when (exception is InvalidIntonerLayoutSnapshotException or IntonerLayoutSnapshotContractException)
                {
                    _finalFailures.Add(candidate);
                    NotifyManualReview(exception.Message);
                    _logger.LogWarning(exception, "Automatic Intoner publication of {LayoutId} failed validation",
                        candidate.LocalSavedLayoutId);
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception,
                        "Automatic Intoner publication of {LayoutId} to {TargetKind} {GroupGid} failed; retrying",
                        candidate.LocalSavedLayoutId, candidate.Target.Kind, candidate.Target.GroupGID);
                    _retryStartedAt ??= _timeProvider.GetTimestamp();
                }
            }
        }

        private async Task WaitForSavedLayoutsToSettleAsync(CancellationToken token)
        {
            while (true)
            {
                var changedAt = Volatile.Read(ref _lastSavedLayoutChangeTimestamp);
                if (changedAt == -1)
                {
                    return;
                }

                var remaining = SavedLayoutChangeDebounceDelay - _timeProvider.GetElapsedTime(changedAt);
                if (remaining <= TimeSpan.Zero)
                {
                    return;
                }

                await Task.Delay(remaining, _timeProvider, token).ConfigureAwait(false);
            }
        }

        private void NotifyManualReview(string message)
        {
            _mediator.Publish(new NotificationMessage("Intoner layout was not updated",
                string.IsNullOrWhiteSpace(message)
                    ? "Open Intoner layout sharing to review it."
                    : $"{message} Open Intoner layout sharing to review it.", NotificationType.Warning,
                TimeSpan.FromSeconds(15)));
        }
    }
}
