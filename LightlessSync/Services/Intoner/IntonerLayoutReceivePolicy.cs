using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;

namespace LightlessSync.Services.Intoner
{
    /// <summary>
    /// Decides which layouts to load using subscriptions from the catalog, pair/syncshell membership,
    /// pause, and blacklist settings. Debounces incoming updates.
    /// </summary>
    internal sealed class IntonerLayoutReceivePolicy : MediatorSubscriberBase, IHostedService
    {
        private static readonly TimeSpan UpdateDebounceDelay = TimeSpan.FromSeconds(3);
        private readonly IntonerLayoutCatalogService _catalog;
        private readonly PairManager _pairs;
        private readonly BlacklistService _blacklist;
        private readonly IntonerLayoutCoordinator _coordinator;
        private readonly TimeProvider _timeProvider;

        private readonly Lock _policyLock = new();

        private readonly Dictionary<IntonerLayoutActivationKeyDto, IntonerLayoutDesiredState> _readyTargets = [];
        private Dictionary<IntonerLayoutActivationKeyDto, IntonerLayoutDesiredState> _waitingTargets = [];
        private IntonerLayoutCatalogScope? _scope;
        private bool _hasInitialCatalog;
        private CancellationTokenSource? _loadingDelayCts;
        private IDisposable? _catalogSubscription;
        private bool _stopped;

        public IntonerLayoutReceivePolicy(ILogger<IntonerLayoutReceivePolicy> logger, LightlessMediator mediator,
            IntonerLayoutCatalogService catalog, PairManager pairs, BlacklistService blacklist,
            IntonerLayoutCoordinator coordinator) : this(logger, mediator, catalog, pairs,
            blacklist, coordinator, TimeProvider.System)
        {
        }

        internal IntonerLayoutReceivePolicy(ILogger<IntonerLayoutReceivePolicy> logger, LightlessMediator mediator,
            IntonerLayoutCatalogService catalog, PairManager pairs,
            BlacklistService blacklist, IntonerLayoutCoordinator coordinator,
            TimeProvider timeProvider) : base(logger, mediator)
        {
            _catalog = catalog;
            _pairs = pairs;
            _blacklist = blacklist;
            _coordinator = coordinator;
            _timeProvider = timeProvider;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Mediator.Subscribe<PairDataChangedMessage>(this, _ => UpdatePolicy());
            Mediator.Subscribe<GroupCollectionChangedMessage>(this, _ => UpdatePolicy());
            Mediator.Subscribe<BlacklistChangedMessage>(this, _ => UpdatePolicy());
            _catalogSubscription = _catalog.Subscribe(UpdatePolicy, OnIntentCommitted);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            lock (_policyLock)
            {
                _stopped = true;
                CancelLoadingDelay();
            }

            Interlocked.Exchange(ref _catalogSubscription, null)?.Dispose();
            UnsubscribeAll();
            return Task.CompletedTask;
        }

        private void UpdatePolicy()
        {
            UpdatePolicy(null, null);
        }

        private void OnIntentCommitted(ApiConnectionSession session, IntonerLayoutCatalogEntryDto entry)
        {
            UpdatePolicy(session, entry);
        }

        private void UpdatePolicy(ApiConnectionSession? commandSession, IntonerLayoutCatalogEntryDto? confirmedSubscription,
            CancellationTokenSource? completedDelay = null)
        {
            lock (_policyLock)
            {
                if (completedDelay is not null && !ReferenceEquals(_loadingDelayCts, completedDelay))
                {
                    return;
                }

                var catalog = _catalog.Current;
                if (_stopped || catalog.Scope is null)
                {
                    return;
                }

                if (confirmedSubscription is not null &&
                    (!_catalog.IsCurrentSession(commandSession!) ||
                     !catalog.IsEntryKnown(confirmedSubscription.ActivationKey) ||
                     !catalog.LastKnownEntries.TryGetValue(confirmedSubscription.ActivationKey, out var current) ||
                     current.ReceiveIntent != confirmedSubscription.ReceiveIntent ||
                     current.Summary?.LayoutRef != confirmedSubscription.Summary?.LayoutRef))
                {
                    confirmedSubscription = null;
                }

                if (!Equals(_scope, catalog.Scope))
                {
                    CancelLoadingDelay();
                    _readyTargets.Clear();
                    _scope = catalog.Scope;
                    _hasInitialCatalog = false;
                }

                // Don't debounce the first catalog load. No delay on boot up.
                var isInitialCatalog = catalog.HasFullCatalog && !_hasInitialCatalog;
                _hasInitialCatalog |= catalog.HasFullCatalog;

                var entries = BuildDesiredEntries(catalog);
                ApplySettling(entries, isInitialCatalog, confirmedSubscription?.ActivationKey, completedDelay is not null);
                _coordinator.SubmitPolicy(new IntonerLayoutPolicySnapshot(catalog.Scope.SourceNamespace, entries.MoveToImmutable()));
            }
        }

        private ImmutableArray<IntonerLayoutPolicyEntry>.Builder BuildDesiredEntries(IntonerLayoutCatalogSnapshot catalog)
        {
            var (pairsByUid, groupPermissionsByGid) = _pairs.GetPermissionSnapshot();
            var activationKeys = catalog.LastKnownEntries.Keys
                .Concat(pairsByUid.Keys.Select(static uid =>
                    new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Pair, uid)))
                .Concat(groupPermissionsByGid.Keys.Select(static gid =>
                    new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Syncshell, gid)))
                .Distinct()
                .OrderBy(static key => key.Kind)
                .ThenBy(static key => key.Id, StringComparer.Ordinal)
                .ToArray();
            var entries = ImmutableArray.CreateBuilder<IntonerLayoutPolicyEntry>(activationKeys.Length);
            foreach (var key in activationKeys)
            {
                catalog.LastKnownEntries.TryGetValue(key, out var catalogEntry);
                var entryKnown = catalog.IsEntryKnown(key);
                var desired = key.Kind switch
                {
                    IntonerLayoutActivationKind.Pair => GetPairDesiredState(
                        pairsByUid.GetValueOrDefault(key.Id), _blacklist.IsBlacklisted(key.Id), entryKnown,
                        catalogEntry),
                    IntonerLayoutActivationKind.Syncshell => GetSyncshellDesiredState(key, groupPermissionsByGid, entryKnown,
                        catalogEntry),
                    _ => throw new InvalidDataException($"Unknown Intoner activation kind {key.Kind}."),
                };

                entries.Add(new IntonerLayoutPolicyEntry(key, desired, catalogEntry?.Summary,
                    catalogEntry?.ReceiveIntent ?? false));
            }

            return entries;
        }

        private void ApplySettling(ImmutableArray<IntonerLayoutPolicyEntry>.Builder entries, bool isInitialCatalog,
            IntonerLayoutActivationKeyDto? confirmedSubscription, bool delayCompleted)
        {
            Dictionary<IntonerLayoutActivationKeyDto, IntonerLayoutDesiredState> waitingTargets = [];
            foreach (var entry in entries)
            {
                if (entry.Desired.Kind != IntonerLayoutDesiredKind.Want)
                {
                    continue;
                }

                if (isInitialCatalog || confirmedSubscription == entry.ActivationKey)
                {
                    _readyTargets[entry.ActivationKey] = entry.Desired;
                }

                if (_readyTargets.GetValueOrDefault(entry.ActivationKey) != entry.Desired)
                {
                    waitingTargets.Add(entry.ActivationKey, entry.Desired);
                }
            }

            foreach (var key in _readyTargets.Keys.Except(entries.Select(entry => entry.ActivationKey)).ToArray())
            {
                _readyTargets.Remove(key);
            }

            if (waitingTargets.Count == 0)
            {
                CancelLoadingDelay();
            }
            else
            {
                var restart = waitingTargets.Any(item => _waitingTargets.GetValueOrDefault(item.Key) != item.Value);
                if (delayCompleted && !restart)
                {
                    foreach (var entry in waitingTargets)
                    {
                        _readyTargets[entry.Key] = entry.Value;
                    }

                    CancelLoadingDelay();
                }
                else
                {
                    if (restart)
                    {
                        CancelLoadingDelay();
                    }

                    _waitingTargets = waitingTargets;
                    if (restart)
                    {
                        _loadingDelayCts = new CancellationTokenSource();
                        _ = WaitForUpdatesAsync(_loadingDelayCts);
                    }
                }
            }

            for (var i = 0; i < entries.Count; i++)
            {
                if (_waitingTargets.ContainsKey(entries[i].ActivationKey))
                {
                    entries[i] = entries[i] with { Desired = IntonerLayoutDesiredState.Unknown };
                }
            }
        }

        private async Task WaitForUpdatesAsync(CancellationTokenSource attempt)
        {
            var token = attempt.Token;
            try
            {
                await Task.Delay(UpdateDebounceDelay, _timeProvider, token).ConfigureAwait(false);
                UpdatePolicy(null, null, attempt);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }

        private void CancelLoadingDelay()
        {
            var loadingDelay = _loadingDelayCts;
            _loadingDelayCts = null;
            _waitingTargets.Clear();
            loadingDelay?.Cancel();
            loadingDelay?.Dispose();
        }

        internal static IntonerLayoutDesiredState DeriveDesiredState(bool eligible, bool catalogEntryKnown,
            IntonerLayoutCatalogEntryDto? entry)
        {
            if (!eligible)
            {
                return IntonerLayoutDesiredState.WantNone;
            }

            if (!catalogEntryKnown)
            {
                return IntonerLayoutDesiredState.Unknown;
            }

            if (entry is not { ReceiveIntent: true, Summary: { } summary } ||
                summary.Availability == IntonerLayoutPublicationAvailability.Disabled)
            {
                return IntonerLayoutDesiredState.WantNone;
            }

            return summary.Availability == IntonerLayoutPublicationAvailability.Available
                ? IntonerLayoutDesiredState.Want(summary.LayoutRef)
                : IntonerLayoutDesiredState.Unknown;
        }

        internal static IntonerLayoutDesiredState GetPairDesiredState(Pair? pair, bool isBlacklisted, bool catalogEntryKnown,
            IntonerLayoutCatalogEntryDto? catalogEntry)
        {
            var eligible = pair is { IsPaired: true } && !isBlacklisted && !pair.IsEffectivelyPaused;
            return DeriveDesiredState(eligible, catalogEntryKnown, catalogEntry);
        }

        private static IntonerLayoutDesiredState GetSyncshellDesiredState(IntonerLayoutActivationKeyDto key,
            IReadOnlyDictionary<string, GroupUserPreferredPermissions> groupPermissionsByGid,
            bool catalogEntryKnown, IntonerLayoutCatalogEntryDto? catalogEntry)
        {
            var eligible = groupPermissionsByGid.TryGetValue(key.Id, out var permissions) && !permissions.IsPaused();
            return DeriveDesiredState(eligible, catalogEntryKnown, catalogEntry);
        }
    }
}
