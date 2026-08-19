using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Plugin.Services;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.User;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Services.TemporarySync;
using LightlessSync.Utils;
using LightlessSync.UtilsEnum.Enum;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Threading.Channels;

namespace LightlessSync.PlayerData.Pairs;

public sealed class PairManager : DisposableMediatorSubscriberBase
{
    private sealed record GroupCollectionEntry(
        GroupFullInfoDto GroupInfo,
        List<Pair> Pairs,
        Dictionary<string, GroupPairUserInfo> PairUserInfos);

    private sealed record PairRegistryState(
        Dictionary<string, Pair> PairsByUid,
        List<Pair> AllPairs,
        List<Pair> DirectPairs,
        Dictionary<GroupFullInfoDto, List<Pair>> GroupPairs,
        Dictionary<Pair, List<GroupFullInfoDto>> PairsWithGroups,
        Dictionary<string, GroupCollectionEntry> GroupsByGid);

    private sealed record BootstrapPreparation(
        Dictionary<string, GroupFullInfoDto> GroupsByGid,
        Dictionary<string, UserFullPairDto> UserPairsByUid,
        Dictionary<string, OnlineUserIdentDto> OnlineByUid,
        Dictionary<string, Pair> PreparedPairsByUid);

    private sealed record BootstrapCommitResult(
        List<Pair> PairsToFlush,
        List<Pair> PairsToFinalizeOffline,
        List<Pair> PairsToRevoke,
        List<(Pair Pair, OnlineUserIdentDto OnlinePair)> OnlinePairs,
        List<string> MissingOnlinePairUids);

    private sealed record PendingPresenceState(
        OnlineUserIdentDto? OnlineDto,
        bool IsOnline,
        bool SendNotification)
    {
        public static PendingPresenceState CreateOnline(OnlineUserIdentDto dto, bool sendNotification)
            => new(dto, true, sendNotification);

        public static PendingPresenceState CreateOffline()
            => new(null, false, false);
    }

    private sealed class PairRuntimeRegistry
    {
        private sealed class RuntimeEntry
        {
            public RuntimeEntry(Pair pair, string onlineIdent)
            {
                Pair = pair;
                OnlineIdent = onlineIdent;
            }

            public Pair Pair { get; set; }
            public string OnlineIdent { get; set; }
            public DateTime? RuntimeActivatedAt { get; set; }
        }

        private readonly Lock _lock = new();
        private readonly Dictionary<string, RuntimeEntry> _entriesByUid = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Pair> _onlinePairsByIdent = new(StringComparer.Ordinal);
        private Dictionary<string, Pair> _onlinePairsByIdentSnapshot = new(StringComparer.Ordinal);
        private Pair[] _activePairsSnapshot = Array.Empty<Pair>();

        public Pair[] ActivePairsSnapshot
            => Volatile.Read(ref _activePairsSnapshot);

        public void Clear()
        {
            lock (_lock)
            {
                _entriesByUid.Clear();
                _onlinePairsByIdent.Clear();
                RefreshSnapshotsUnsafe();
            }
        }

        public void RegisterOnline(Pair pair, string previousIdent, string currentIdent)
        {
            lock (_lock)
            {
                RegisterOnlineUnsafe(pair, previousIdent, currentIdent);
                RefreshSnapshotsUnsafe();
            }
        }

        public void RegisterOnlineBatch(IReadOnlyList<(Pair Pair, string PreviousIdent, string CurrentIdent)> registrations)
        {
            if (registrations.Count == 0)
            {
                return;
            }

            lock (_lock)
            {
                foreach (var (pair, previousIdent, currentIdent) in registrations)
                {
                    RegisterOnlineUnsafe(pair, previousIdent, currentIdent);
                }

                RefreshSnapshotsUnsafe();
            }
        }

        public void MarkOffline(Pair pair, string previousIdent)
        {
            lock (_lock)
            {
                var uid = pair.UserData.UID;
                if (_entriesByUid.Remove(uid, out var entry))
                {
                    RemoveIdentMappingUnsafe(uid, previousIdent);
                    RemoveIdentMappingUnsafe(uid, entry.OnlineIdent);
                    RefreshSnapshotsUnsafe();
                    return;
                }

                if (!string.IsNullOrWhiteSpace(previousIdent))
                {
                    RemoveIdentMappingUnsafe(uid, previousIdent);
                    RefreshSnapshotsUnsafe();
                }
            }
        }

        public bool TryGetOnlinePairByIdent(string ident, out Pair pair)
            => Volatile.Read(ref _onlinePairsByIdentSnapshot).TryGetValue(ident, out pair!);

        public bool SetRuntimeActive(Pair pair, DateTime activatedAt)
        {
            lock (_lock)
            {
                var uid = pair.UserData.UID;
                if (!_entriesByUid.TryGetValue(uid, out var entry))
                {
                    entry = new RuntimeEntry(pair, NormalizeIdent(pair.Ident));
                    _entriesByUid[uid] = entry;
                }
                else
                {
                    entry.Pair = pair;
                    if (!string.Equals(entry.OnlineIdent, pair.Ident, StringComparison.Ordinal))
                    {
                        RemoveIdentMappingUnsafe(uid, entry.OnlineIdent);
                        entry.OnlineIdent = NormalizeIdent(pair.Ident);
                    }
                }

                AddIdentMappingUnsafe(entry.OnlineIdent, pair);

                var wasActive = entry.RuntimeActivatedAt.HasValue;
                entry.RuntimeActivatedAt = activatedAt;
                RefreshSnapshotsUnsafe();
                return wasActive;
            }
        }

        public bool ClearRuntime(Pair pair)
        {
            lock (_lock)
            {
                if (!_entriesByUid.TryGetValue(pair.UserData.UID, out var entry)
                    || !entry.RuntimeActivatedAt.HasValue)
                {
                    return false;
                }

                entry.RuntimeActivatedAt = null;
                if (string.IsNullOrWhiteSpace(entry.OnlineIdent))
                {
                    _entriesByUid.Remove(pair.UserData.UID);
                }

                RefreshSnapshotsUnsafe();
                return true;
            }
        }

        public bool TryGetRuntimeActivatedAt(string uid, out DateTime activatedAt)
        {
            lock (_lock)
            {
                activatedAt = default;
                if (!_entriesByUid.TryGetValue(uid, out var entry) || !entry.RuntimeActivatedAt.HasValue)
                {
                    return false;
                }

                activatedAt = entry.RuntimeActivatedAt.Value;
                return true;
            }
        }

        private static string NormalizeIdent(string? ident)
            => string.IsNullOrWhiteSpace(ident) ? string.Empty : ident;

        private void RegisterOnlineUnsafe(Pair pair, string previousIdent, string currentIdent)
        {
            var uid = pair.UserData.UID;
            if (!_entriesByUid.TryGetValue(uid, out var entry))
            {
                entry = new RuntimeEntry(pair, string.Empty);
                _entriesByUid[uid] = entry;
            }

            entry.Pair = pair;
            RemoveIdentMappingUnsafe(uid, previousIdent);
            RemoveIdentMappingUnsafe(uid, entry.OnlineIdent);

            entry.OnlineIdent = NormalizeIdent(currentIdent);
            AddIdentMappingUnsafe(entry.OnlineIdent, pair);
        }

        private void AddIdentMappingUnsafe(string ident, Pair pair)
        {
            if (string.IsNullOrWhiteSpace(ident))
            {
                return;
            }

            _onlinePairsByIdent[ident] = pair;
        }

        private void RemoveIdentMappingUnsafe(string uid, string? ident)
        {
            if (string.IsNullOrWhiteSpace(ident))
            {
                return;
            }

            if (_onlinePairsByIdent.TryGetValue(ident, out var existingPair)
                && string.Equals(existingPair.UserData.UID, uid, StringComparison.Ordinal))
            {
                _onlinePairsByIdent.Remove(ident);
            }
        }

        private void RefreshSnapshotsUnsafe()
        {
            Volatile.Write(
                ref _onlinePairsByIdentSnapshot,
                _onlinePairsByIdent.Count == 0
                    ? new Dictionary<string, Pair>(StringComparer.Ordinal)
                    : new Dictionary<string, Pair>(_onlinePairsByIdent, StringComparer.Ordinal));
            Volatile.Write(
                ref _activePairsSnapshot,
                _entriesByUid.Values
                    .Where(static entry => entry.RuntimeActivatedAt.HasValue)
                    .Select(static entry => entry.Pair)
                    .ToArray());
        }
    }

    private readonly PairFactory _pairFactory;
    private readonly PendingInboundUpdateBuffer _pendingInboundUpdates;
    private readonly LightlessConfigService _configService;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly ActorObjectService _actorObjectService;
    private readonly IContextMenu _contextMenu;
    private readonly BlacklistService? _blacklist;
    private readonly PairRuntimeRegistry _runtimeRegistry = new();
    private readonly Lock _registryStateLock = new();
    private readonly Lock _pendingOnlineLock = new();
    private readonly Lock _lastAddedUserLock = new();
    private readonly Lock _snapshotRefreshTaskLock = new();
    private readonly CancellationTokenSource _snapshotRefreshCts = new();
    private readonly CancellationTokenSource _heightThresholdPolicyCts = new();
    private readonly Channel<byte> _heightThresholdPolicySignal = Channel.CreateBounded<byte>(
        new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
    private readonly PairSessionCleanupCoordinator _sessionCleanup = new();
    private readonly PairRevocationCleanupCoordinator _revocationCleanup;
    private readonly ConcurrentQueue<string> _pendingFrameworkRuntimeActivations = new();
    private readonly ConcurrentDictionary<string, byte> _pendingFrameworkRuntimeActivationSet = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingPresenceState> _pendingPresenceByUid = new(StringComparer.Ordinal);
    private bool _bufferOnlineDuringBootstrap;
    private PairRegistryState _registryState;
    private Pair? _lastAddedUser;
    private long _lastAddedUserSequence;
    private long _snapshotRefreshVersion;
    private Task? _snapshotRefreshTask;
    private readonly Task _heightThresholdPolicyTask;
    private int _snapshotRefreshScheduled;
    private int _pendingGroupCollectionChanged;

    private DateTime _nextRuntimeCleanupAt = DateTime.UtcNow;
    private static readonly TimeSpan RuntimeCleanupInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RuntimeIdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RuntimeUnrenderedIdleTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SnapshotRefreshDebounceDelay = TimeSpan.FromMilliseconds(33);
    private static readonly TimeSpan HeightThresholdPolicyReevaluationDelay = TimeSpan.FromMilliseconds(500);
    private const int BootstrapPreparationParallelism = 4;
    private const int PairCleanupParallelism = 4;
    private const int RuntimeActivationsPerDelayedUpdate = 2;
    private static readonly int ReapplyParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8);

    public PairManager(
        ILogger<PairManager> logger,
        PairFactory pairFactory,
        LightlessConfigService configService,
        ServerConfigurationManager serverConfigurationManager,
        ActorObjectService actorObjectService,
        IContextMenu contextMenu,
        LightlessMediator mediator,
        BlacklistService? blacklist = null) : base(logger, mediator)
    {
        _pairFactory = pairFactory;
        _pendingInboundUpdates = new PendingInboundUpdateBuffer(logger);
        _configService = configService;
        _serverConfigurationManager = serverConfigurationManager;
        _actorObjectService = actorObjectService;
        _contextMenu = contextMenu;
        _blacklist = blacklist;
        _revocationCleanup = new PairRevocationCleanupCoordinator(logger, PairCleanupParallelism);

        SubscribeMediatorMessages();
        _registryState = CreateEmptyRegistryState();
        _heightThresholdPolicyTask = ProcessHeightThresholdPolicyChangesAsync(_heightThresholdPolicyCts.Token);

        _contextMenu.OnMenuOpened += DalamudContextMenuOnMenuOpened;
    }

    private void SubscribeMediatorMessages()
    {
        Mediator.Subscribe<DisconnectedMessage>(this, HandleSessionUnavailable);
        Mediator.Subscribe<CutsceneEndMessage>(this, _ => QueueReapplyPairData());
        Mediator.Subscribe<GlobalModFilterChangedMessage>(this, _ => QueueReapplyPairData());
        Mediator.Subscribe<ActorAddressTrackedMessage>(this, HandleActorAddressTracked);
        Mediator.Subscribe<ActorAddressUntrackedMessage>(this, HandleActorAddressUntracked);
        Mediator.Subscribe<ActorAddressReplacedMessage>(this, HandleActorAddressReplaced);
        Mediator.Subscribe<OwnedObjectSlotChangedMessage>(this, HandleOwnedObjectSlotChanged);
        Mediator.Subscribe<DrawObjectLinkedMessage>(this, msg => TryActivatePairRuntimeByAddress(msg.GameObject));
        Mediator.Subscribe<DrawObjectUnlinkedMessage>(this, msg => TryReleasePairRuntimeByAddress(msg.GameObject));
        Mediator.Subscribe<FrameworkUpdateMessage>(this, _ => HandleFrameworkUpdate());
        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => HandleDelayedFrameworkUpdate());
        Mediator.Subscribe<HeightThresholdPolicyChangedMessage>(this, _ => QueueHeightThresholdPolicyReevaluation());
        SubscribeRuntimeMessages();
    }

    private void SubscribeRuntimeMessages()
    {
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => RouteActivePairHandlers(static handler => handler.RouteZoneSwitchStart()));
        Mediator.Subscribe<ZoneSwitchEndMessage>(this, _ => RouteActivePairHandlers(static handler => handler.RouteZoneSwitchEnd()));
        Mediator.Subscribe<PenumbraInitializedMessage>(this, _ => RouteActivePairHandlers(static handler => handler.RoutePenumbraInitialized()));
        Mediator.Subscribe<ClassJobChangedMessage>(this, msg => RouteActivePairHandlers(handler => handler.RouteClassJobChanged(msg)));
        Mediator.Subscribe<CombatStartMessage>(this, _ => RouteActivePairHandlers(static handler => handler.RouteCombatOrPerformanceStart()));
        Mediator.Subscribe<PerformanceStartMessage>(this, _ => RouteActivePairHandlers(static handler => handler.RouteCombatOrPerformanceStart()));
        Mediator.Subscribe<CombatEndMessage>(this, _ => RouteActivePairHandlers(static handler => handler.RouteCombatOrPerformanceEnd()));
        Mediator.Subscribe<PerformanceEndMessage>(this, _ => RouteActivePairHandlers(static handler => handler.RouteCombatOrPerformanceEnd()));
        Mediator.Subscribe<CutsceneStartMessage>(this, _ => RouteActivePairHandlers(static handler => handler.RouteDisableSync()));
        Mediator.Subscribe<CutsceneEndMessage>(this, _ => RouteActivePairHandlers(static handler => handler.RouteEnableSync()));
        Mediator.Subscribe<GposeStartMessage>(this, _ => RouteActivePairHandlers(static handler => handler.RouteDisableSync()));
        Mediator.Subscribe<GposeEndMessage>(this, _ => RouteActivePairHandlers(static handler => handler.RouteEnableSync()));
        Mediator.Subscribe<HonorificReadyMessage>(this, _ => RouteActivePairHandlers(static handler => handler.RouteCustomizationServiceReady()));
        Mediator.Subscribe<MoodlesReadyMessage>(this, _ => RouteActivePairHandlers(static handler => handler.RouteCustomizationServiceReady()));
        Mediator.Subscribe<PetNamesReadyMessage>(this, _ => RouteActivePairHandlers(static handler => handler.RouteCustomizationServiceReady()));
    }

    private void HandleFrameworkUpdate()
    {
        RouteActivePairHandlers(static handler => handler.RouteFrameworkUpdate());
    }

    private void HandleDelayedFrameworkUpdate()
    {
        ProcessQueuedRuntimeActivations();
        CleanupIdlePairRuntime();
        RouteActivePairHandlers(static handler => handler.RouteDelayedFrameworkUpdate());
    }

    private void QueueHeightThresholdPolicyReevaluation()
        => _heightThresholdPolicySignal.Writer.TryWrite(0);

    private async Task ProcessHeightThresholdPolicyChangesAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _heightThresholdPolicySignal.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (_heightThresholdPolicySignal.Reader.TryRead(out _))
                {
                }

                await Task.Delay(HeightThresholdPolicyReevaluationDelay, cancellationToken).ConfigureAwait(false);
                if (_heightThresholdPolicySignal.Reader.TryPeek(out _))
                {
                    continue;
                }

                foreach (var pair in _runtimeRegistry.ActivePairsSnapshot)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_heightThresholdPolicySignal.Reader.TryPeek(out _))
                    {
                        break;
                    }

                    if (!TryLeaseActiveHandler(pair, out var lease, out var handler))
                    {
                        continue;
                    }

                    using (lease)
                    {
                        try
                        {
                            await handler.RouteHeightThresholdPolicyChangedAsync(cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            Logger.LogWarning(ex, "Failed to reevaluate height threshold for {uid}", pair.UserData.UID);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to reevaluate active pair height thresholds");
        }
    }

    internal PairCollectionView GetCollectionView()
        => CreateCollectionView(Volatile.Read(ref _registryState));

    internal bool TryGetOnlinePairByIdent(string ident, out Pair pair)
        => _runtimeRegistry.TryGetOnlinePairByIdent(ident, out pair);

    internal void ClearPendingSyncWork()
    {
        ClearQueuedRuntimeActivations();
        _pendingInboundUpdates.Clear();
    }

    internal Pair? GetPairByUID(string uid)
    {
        var snapshot = Volatile.Read(ref _registryState);
        return snapshot.PairsByUid.TryGetValue(uid, out var existingPair) ? existingPair : null;
    }

    internal Pair? GetPairByHashedCID(string hashedCID)
    {
        var snapshot = Volatile.Read(ref _registryState);
        return snapshot.AllPairs.FirstOrDefault(p => p.MatchesKnownIdent(hashedCID));
    }

    internal GameObjectHandler? GetActiveGameObjectHandler(string? uidOrIdent)
    {
        if (string.IsNullOrWhiteSpace(uidOrIdent))
            return null;

        var snapshot = Volatile.Read(ref _registryState);

        if (snapshot.PairsByUid.TryGetValue(uidOrIdent, out var pairByUid)
            && TryGetActiveHandlerValue(pairByUid, static handler => handler.CurrentGameObjectHandler, out var activeByUid))
        {
            return activeByUid;
        }

        if (_runtimeRegistry.TryGetOnlinePairByIdent(uidOrIdent, out var pairByIdent)
            && TryGetActiveHandlerValue(pairByIdent, static handler => handler.CurrentGameObjectHandler, out var activeByIdent))
        {
            return activeByIdent;
        }

        return null;
    }

    internal IEnumerable<Pair> EnumeratePairs()
        => Volatile.Read(ref _registryState).AllPairs;

    internal Pair[] SnapshotPairsForRuntimeCleanup()
    {
        lock (_registryStateLock)
        {
            return [.. _registryState.AllPairs];
        }
    }

    internal async Task ClearAllPairRuntimeDataAsync(string reason, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        await WaitForPendingRuntimeCleanupAsync(cancellationToken).ConfigureAwait(false);

        ClearPendingSyncWork();
        ClearRuntimeIndexes();

        var pairs = SnapshotPairsForRuntimeCleanup()
            .DistinctBy(static pair => pair.UserData.UID)
            .ToArray();
        if (pairs.Length == 0)
        {
            return;
        }

        await CleanupPairRuntimesAsync(
            pairs,
            reason,
            static (pair, cleanupReason, token) => pair.ClearRuntimeDataAsync(cleanupReason, token),
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task WaitForPendingRuntimeCleanupAsync(CancellationToken cancellationToken)
    {
        await _sessionCleanup.WaitAsync(cancellationToken).ConfigureAwait(false);
        await _revocationCleanup.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void HandleSessionUnavailable(DisconnectedMessage message)
    {
        if (message.Reason == ConnectionDisconnectReason.PluginUnload)
        {
            return;
        }

        ClearTemporaryPairs(TemporarySyncChangeReason.SessionEnded);
        var pairs = PreparePairsForSessionCleanup();
        _sessionCleanup.Start(token => CleanupSessionRuntimesAsync(pairs, token));
    }

    private Pair[] PreparePairsForSessionCleanup()
    {
        ClearRuntimeIndexes();
        ClearPendingPresenceStates();
        ClearQueuedRuntimeActivations();

        var pairs = SnapshotPairsForRuntimeCleanup()
            .DistinctBy(static pair => pair.UserData.UID)
            .ToArray();
        foreach (var pair in pairs)
        {
            pair.MarkSessionUnavailable();
            pair.ClearReceivedCharacterData();
            Mediator.Publish(new ClearProfileUserDataMessage(pair.UserData));
        }

        ScheduleCollectionRefreshNotifications();
        return pairs;
    }

    private async Task CleanupSessionRuntimesAsync(IReadOnlyList<Pair> pairs, CancellationToken cancellationToken)
    {
        try
        {
            if (pairs.Count == 0)
            {
                return;
            }

            await CleanupPairRuntimesAsync(
                pairs,
                "service disconnect",
                static (pair, cleanupReason, token) => pair.ClearRuntimeDataAsync(cleanupReason, token),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed cleaning up pair runtimes after service disconnect");
        }
        finally
        {
            ScheduleCollectionRefreshNotifications();
        }
    }

    private async Task CleanupPairRuntimesAsync(
        IReadOnlyList<Pair> pairs,
        string reason,
        Func<Pair, string, CancellationToken, Task> cleanup,
        CancellationToken cancellationToken)
    {
        await Parallel.ForEachAsync(
            pairs,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(PairCleanupParallelism, pairs.Count),
                CancellationToken = cancellationToken,
            },
            async (pair, token) =>
            {
                try
                {
                    await cleanup(pair, reason, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "Failed cleaning up pair runtime for {uid} during {reason}", pair.UserData.UID, reason);
                }
            }).ConfigureAwait(false);
    }

    private void ScheduleRevocationCleanup(Pair? pair, string reason)
    {
        if (pair is not null)
        {
            Mediator.Publish(new PairRemovedMessage(pair.UserData));
            _revocationCleanup.Schedule(pair, reason);
        }
    }

    private void ScheduleRevocationCleanup(IEnumerable<Pair>? pairs, string reason)
    {
        if (pairs is null)
        {
            return;
        }

        foreach (Pair pair in pairs)
        {
            ScheduleRevocationCleanup(pair, reason);
        }
    }

    private bool ContainsPair(UserData user)
        => Volatile.Read(ref _registryState).PairsByUid.ContainsKey(user.UID);

    private bool TryGetPair(UserData user, out Pair pair)
        => Volatile.Read(ref _registryState).PairsByUid.TryGetValue(user.UID, out pair!);

    private Pair GetPair(UserData user)
        => Volatile.Read(ref _registryState).PairsByUid[user.UID];

    private bool TryGetPairByUid(string uid, out Pair pair)
        => Volatile.Read(ref _registryState).PairsByUid.TryGetValue(uid, out pair!);

    private Pair[] SnapshotPairs()
        => [.. Volatile.Read(ref _registryState).AllPairs];

    private IEnumerable<Pair> EnumerateCurrentPairs()
        => Volatile.Read(ref _registryState).AllPairs;

    private bool TryGetGroup(GroupData group, out GroupFullInfoDto dto)
    {
        if (Volatile.Read(ref _registryState).GroupsByGid.TryGetValue(group.GID, out var entry))
        {
            dto = entry.GroupInfo;
            return true;
        }

        dto = null!;
        return false;
    }

    private bool TryGetGroupEntry(GroupData group, out GroupCollectionEntry entry)
        => Volatile.Read(ref _registryState).GroupsByGid.TryGetValue(group.GID, out entry!);

    internal bool TryGetGroupByGid(string gid, out GroupFullInfoDto group)
    {
        if (Volatile.Read(ref _registryState).GroupsByGid.TryGetValue(gid, out var entry))
        {
            group = entry.GroupInfo;
            return true;
        }

        group = null!;
        return false;
    }

    public void AddGroup(GroupFullInfoDto dto)
    {
        var storedGroup = CloneGroupInfoSnapshot(dto);
        lock (_registryStateLock)
        {
            UpsertFullGroupInRegistryStateUnsafe(storedGroup);
        }

        ScheduleCollectionRefreshNotifications(groupChanged: true);
    }

    public void AddGroupPair(GroupPairFullInfoDto dto)
    {
        if (IsBlacklisted(dto.User.UID))
        {
            RemovePairCompletely(dto.User.UID);
            return;
        }

        Pair? pairToFlush = null;
        Pair? pairToRequestOutboundResend = null;
        lock (_registryStateLock)
        {
            if (!ContainsPair(dto.User))
            {
                pairToFlush = CreatePairUnsafe(new UserFullPairDto(
                    dto.User,
                    IndividualPairStatus.None,
                    [dto.Group.GID],
                    dto.SelfToOtherPermissions,
                    dto.OtherToSelfPermissions));
                AddPairToRegistryStateUnsafe(pairToFlush);
            }
            else
            {
                var pair = GetPair(dto.User);
                var previousStatus = pair.UserPair.IndividualPairStatus;
                var previousGroups = pair.UserPair.Groups.ToList();
                if (!pair.AddPersistentGroup(
                        dto.Group.GID,
                        dto.SelfToOtherPermissions,
                        dto.OtherToSelfPermissions))
                {
                    return;
                }

                pair.UpdateUserData(dto.User);
                RefreshPairMembershipInRegistryStateUnsafe(pair, previousStatus, previousGroups);
                pairToRequestOutboundResend = pair;
            }
        }

        if (pairToFlush is not null)
        {
            FlushPendingInboundUpdates(pairToFlush);
            ApplyPendingPresenceState(pairToFlush);
        }

        if (pairToRequestOutboundResend is not null)
        {
            RequestOutboundFullResendIfVisible(pairToRequestOutboundResend, "pair group membership changed");
        }

        ScheduleCollectionRefreshNotifications(groupChanged: true);
    }

    public void ApplyBootstrapSnapshot(
        IReadOnlyList<GroupFullInfoDto> groups,
        IReadOnlyList<UserFullPairDto> userPairs,
        IReadOnlyList<OnlineUserIdentDto> onlinePairs)
    {
        var preparation = PrepareBootstrapSnapshot(groups, userPairs, onlinePairs);
        var commitResult = CommitBootstrapSnapshot(preparation);
        FinalizeBootstrapSnapshot(commitResult);
    }

    private BootstrapPreparation PrepareBootstrapSnapshot(
        IReadOnlyList<GroupFullInfoDto> groups,
        IReadOnlyList<UserFullPairDto> userPairs,
        IReadOnlyList<OnlineUserIdentDto> onlinePairs)
    {
        var groupsByGid = new Dictionary<string, GroupFullInfoDto>(groups.Count, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var clonedGroup = CloneGroupInfoSnapshot(group);
            groupsByGid[clonedGroup.Group.GID] = clonedGroup;
        }

        var userPairsByUid = new Dictionary<string, UserFullPairDto>(StringComparer.Ordinal);
        foreach (var userPair in userPairs)
        {
            if (IsBlacklisted(userPair.User.UID))
            {
                continue;
            }

            userPairsByUid[userPair.User.UID] = userPair;
        }

        var onlineByUid = new Dictionary<string, OnlineUserIdentDto>(StringComparer.Ordinal);
        foreach (var onlinePair in onlinePairs)
        {
            onlineByUid[onlinePair.User.UID] = onlinePair;
        }

        var existingPairsByUid = Volatile.Read(ref _registryState).PairsByUid;
        var missingUserPairs = userPairsByUid.Values
            .Where(userPair => !existingPairsByUid.ContainsKey(userPair.User.UID))
            .ToArray();

        if (missingUserPairs.Length == 0)
        {
            return new(groupsByGid, userPairsByUid, onlineByUid, new Dictionary<string, Pair>(StringComparer.Ordinal));
        }

        var preparedPairsByUid = new ConcurrentDictionary<string, Pair>(StringComparer.Ordinal);
        Parallel.ForEach(
            missingUserPairs,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Min(BootstrapPreparationParallelism, missingUserPairs.Length) },
            userPair => preparedPairsByUid[userPair.User.UID] = _pairFactory.Create(userPair));

        return new(groupsByGid, userPairsByUid, onlineByUid, new Dictionary<string, Pair>(preparedPairsByUid, StringComparer.Ordinal));
    }

    private BootstrapCommitResult CommitBootstrapSnapshot(BootstrapPreparation preparation)
    {
        var pairsToFlush = new List<Pair>(preparation.UserPairsByUid.Count);
        var pairsToFinalizeOffline = new List<Pair>();
        var pairsToRevoke = new List<Pair>();
        var onlinePairs = new List<(Pair Pair, OnlineUserIdentDto OnlinePair)>(preparation.OnlineByUid.Count);
        var missingOnlinePairUids = new List<string>();
        var offlineUids = new HashSet<string>(StringComparer.Ordinal);

        lock (_registryStateLock)
        {
            var snapshot = Volatile.Read(ref _registryState);
            var nextPairsByUid = new Dictionary<string, Pair>(snapshot.PairsByUid, StringComparer.Ordinal);
            var nextGroupsByGid = new Dictionary<string, GroupFullInfoDto>(preparation.GroupsByGid, StringComparer.Ordinal);
            var allowedUserIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var userPair in preparation.UserPairsByUid.Values)
            {
                if (IsBlacklisted(userPair.User.UID))
                {
                    continue;
                }

                allowedUserIds.Add(userPair.User.UID);
                if (nextPairsByUid.TryGetValue(userPair.User.UID, out var existingPair))
                {
                    existingPair.UpdatePersistentPair(userPair);
                    pairsToFlush.Add(existingPair);
                    continue;
                }

                preparation.PreparedPairsByUid.TryGetValue(userPair.User.UID, out var preparedPair);
                Pair createdPair = CreatePairUnsafe(userPair, preparedPair);

                nextPairsByUid[userPair.User.UID] = createdPair;
                pairsToFlush.Add(createdPair);
            }

            var removedUserIds = nextPairsByUid.Keys
                .Where(uid => !allowedUserIds.Contains(uid))
                .ToArray();

            foreach (var removedUid in removedUserIds)
            {
                Pair pair = nextPairsByUid[removedUid];
                if (pair.HasTemporaryConnection)
                {
                    pair.ClearPersistentConnection();
                    pairsToFlush.Add(pair);
                    continue;
                }

                if (!nextPairsByUid.Remove(removedUid))
                {
                    continue;
                }

                _runtimeRegistry.MarkOffline(pair, pair.Ident);
                pairsToRevoke.Add(pair);
                ClearLastAddedUserUnsafe(removedUid);

                foreach (var group in nextGroupsByGid.Values)
                {
                    group.GroupPairUserInfos.Remove(removedUid);
                }
            }

            foreach (var pair in nextPairsByUid.Values)
            {
                if (!pair.IsOnline || pair.IsTemporaryOnly || preparation.OnlineByUid.ContainsKey(pair.UserData.UID))
                {
                    continue;
                }

                _runtimeRegistry.MarkOffline(pair, pair.Ident);
                AddOfflinePair(pair);
            }

            ReplaceRegistryStateUnsafe(CreatePreparedRegistryStateUnsafe(nextPairsByUid, nextGroupsByGid.Values));

            foreach (var onlinePair in preparation.OnlineByUid.Values)
            {
                if (nextPairsByUid.TryGetValue(onlinePair.User.UID, out var pair))
                {
                    onlinePairs.Add((pair, onlinePair));
                    continue;
                }

                missingOnlinePairUids.Add(onlinePair.User.UID);
            }
        }

        return new(pairsToFlush, pairsToFinalizeOffline, pairsToRevoke, onlinePairs, missingOnlinePairUids);

        void AddOfflinePair(Pair pair)
        {
            if (offlineUids.Add(pair.UserData.UID))
            {
                pairsToFinalizeOffline.Add(pair);
            }
        }
    }

    private void FinalizeBootstrapSnapshot(BootstrapCommitResult commitResult)
    {
        foreach (var pair in commitResult.PairsToFlush)
        {
            _ = pair.SetRuntimePaused(pair.IsEffectivelyPaused);
            FlushPendingInboundUpdates(pair);
        }

        foreach (var pair in commitResult.PairsToFinalizeOffline)
        {
            pair.MarkOffline();
        }

        foreach (var pair in commitResult.PairsToRevoke)
        {
            ScheduleRevocationCleanup(pair, "pair removed by connection snapshot");
        }

        List<Pair>? onlineRegisteredPairs = null;
        if (commitResult.OnlinePairs.Count > 0)
        {
            var registrations = new List<(Pair Pair, string PreviousIdent, string CurrentIdent)>(commitResult.OnlinePairs.Count);
            onlineRegisteredPairs = new List<Pair>(commitResult.OnlinePairs.Count);

            foreach (var (pair, onlinePair) in commitResult.OnlinePairs)
            {
                if (HasPendingPresenceState(pair.UserData.UID))
                {
                    Logger.LogDebug("Skipping bootstrap online state for pair {uid} because a live presence override is buffered", pair.UserData.UID);
                    continue;
                }

                Mediator.Publish(new ClearProfileUserDataMessage(onlinePair.User));
                registrations.Add((pair, pair.SetOnlineState(onlinePair), onlinePair.Ident));
                onlineRegisteredPairs.Add(pair);
            }

            if (registrations.Count > 0)
            {
                _runtimeRegistry.RegisterOnlineBatch(registrations);
            }

            foreach (var pair in onlineRegisteredPairs)
            {
                if (ShouldActivatePairRuntime(pair))
                {
                    QueuePairRuntimeActivation(pair);
                }
            }
        }

        foreach (var pair in commitResult.PairsToFlush)
        {
            ApplyPendingPresenceState(pair);
        }

        ScheduleCollectionRefreshNotifications(groupChanged: true);

        foreach (var uid in commitResult.MissingOnlinePairUids)
        {
            Logger.LogWarning("Skipping bootstrap online state for unknown pair {uid}", uid);
        }

        if (onlineRegisteredPairs is null)
        {
            return;
        }

        foreach (var pair in onlineRegisteredPairs)
        {
            Mediator.Publish(new PairOnlineMessage(pair.UniqueIdent));
        }
    }

    public void AddUserPair(UserPairDto dto, bool addToLastAddedUser = true, long inboundSequence = 0)
    {
        if (IsBlacklisted(dto.User.UID))
        {
            Logger.LogWarning("Dropping server-pushed AddUserPair for blacklisted UID {uid}; pair will be missing from the registry and subsequent updates for this user will fail until they are unblacklisted", dto.User.UID);
            RemovePairCompletely(dto.User.UID);
            return;
        }

        Pair pair;
        bool shouldApplyLastReceivedData;
        bool shouldFlushPending;
        bool effectivePaused;
        var previousStatus = IndividualPairStatus.None;
        List<string>? previousGroups = null;
        lock (_registryStateLock)
        {
            shouldFlushPending = !ContainsPair(dto.User);
            if (shouldFlushPending)
            {
                pair = CreatePairUnsafe(new UserFullPairDto(
                    dto.User,
                    dto.IndividualPairStatus,
                    [],
                    dto.OwnPermissions,
                    dto.OtherPermissions));
                AddPairToRegistryStateUnsafe(pair);
            }
            else
            {
                pair = GetPair(dto.User);
                addToLastAddedUser = false;
                previousStatus = pair.UserPair.IndividualPairStatus;
                previousGroups = pair.UserPair.Groups.ToList();
                pair.UpdateUserData(dto.User);
            }

            pair.SetPersistentPairState(dto.IndividualPairStatus, dto.OwnPermissions, dto.OtherPermissions);
            effectivePaused = pair.IsEffectivelyPaused;
            shouldApplyLastReceivedData = !effectivePaused;
            if (!shouldFlushPending && previousGroups is not null)
            {
                RefreshPairMembershipInRegistryStateUnsafe(pair, previousStatus, previousGroups);
            }
        }

        var pauseTransition = pair.SetRuntimePaused(effectivePaused);

        if (shouldFlushPending)
        {
            FlushPendingInboundUpdates(pair);
            ApplyPendingPresenceState(pair);
        }

        if (addToLastAddedUser)
        {
            UpdateLastAddedUser(pair, inboundSequence);
        }

        if (shouldApplyLastReceivedData)
        {
            pair.ApplyLastReceivedDataAfterRuntimeTransition(pauseTransition);
        }

        if (!shouldFlushPending)
        {
            RequestOutboundFullResendIfVisible(pair, "direct pair membership changed");
        }

        ScheduleCollectionRefreshNotifications();
    }

    public void UpdateTemporaryPair(TemporarySyncPairDto dto)
    {
        if (IsBlacklisted(dto.User.User.UID))
        {
            RemovePairCompletely(dto.User.User.UID);
            return;
        }

        Pair? pair = null;
        bool added = false;
        bool removed = false;
        bool becameConnected = false;
        bool temporaryStateChanged = false;
        bool effectivePermissionsChanged = false;
        bool userDataChanged = false;
        Pair? revokedPair = null;
        bool wasEffectivelyPaused = false;
        bool effectivePaused = false;
        lock (_registryStateLock)
        {
            if (!TryGetPair(dto.User.User, out pair))
            {
                if (dto.Sources == TemporarySyncSource.None)
                {
                    return;
                }

                pair = CreatePairUnsafe(new UserFullPairDto(
                    dto.User.User,
                    IndividualPairStatus.None,
                    [],
                    dto.OwnPermissions,
                    dto.OtherPermissions));
                temporaryStateChanged = pair.SetTemporaryState(dto.Sources, dto.OwnPermissions, dto.OtherPermissions);
                effectivePermissionsChanged = true;
                AddPairToRegistryStateUnsafe(pair);
                added = true;
                becameConnected = true;
            }
            else
            {
                wasEffectivelyPaused = pair.IsEffectivelyPaused;
                becameConnected = !pair.HasTemporaryConnection && dto.Sources != TemporarySyncSource.None;
                if (!pair.HasPersistentConnection)
                {
                    userDataChanged = pair.UserData != dto.User.User;
                    if (userDataChanged)
                    {
                        pair.UpdateUserData(dto.User.User);
                    }
                }
                UserPermissions previousOwnPermissions = pair.UserPair.OwnPermissions;
                UserPermissions previousOtherPermissions = pair.UserPair.OtherPermissions;
                temporaryStateChanged = pair.SetTemporaryState(dto.Sources, dto.OwnPermissions, dto.OtherPermissions);
                effectivePermissionsChanged = previousOwnPermissions != pair.UserPair.OwnPermissions
                    || previousOtherPermissions != pair.UserPair.OtherPermissions;
                if (!pair.HasAnyConnection())
                {
                    RevokeDisconnectedPairUnsafe(pair);
                    revokedPair = pair;
                    removed = true;
                }
            }

            if (!removed)
            {
                effectivePaused = pair.IsEffectivelyPaused;
            }
        }

        if (removed)
        {
            ScheduleRevocationCleanup(revokedPair, "temporary pairing revoked");
            ScheduleCollectionRefreshNotifications();
            return;
        }

        if (!added && !temporaryStateChanged && !userDataChanged && pair.IsOnline)
        {
            return;
        }

        Task pauseTransition = added || effectivePermissionsChanged
            ? pair.SetRuntimePaused(effectivePaused)
            : Task.CompletedTask;
        if (added)
        {
            FlushPendingInboundUpdates(pair);
            ApplyPendingPresenceState(pair);
        }

        bool becameOnline = dto.Sources != TemporarySyncSource.None && !effectivePaused && (added || !pair.IsOnline);
        if (becameOnline)
        {
            ApplyOnlineState(pair, dto.User, sendNotification: false);
        }

        bool newTemporaryConnection = becameConnected && !pair.HasPersistentConnection;
        if (!effectivePaused && (added || effectivePermissionsChanged || newTemporaryConnection || becameOnline))
        {
            pair.ApplyLastReceivedDataAfterRuntimeTransition(pauseTransition);
            if (newTemporaryConnection || wasEffectivelyPaused)
            {
                RequestOutboundFullResendIfVisible(pair, "temporary pair permissions changed");
            }
        }

        ScheduleCollectionRefreshNotifications();
    }

    public void ClearAll()
        => ClearPairs();

    public void ClearLastAddedUser()
        => ClearLastAddedUserUnsafe();

    public void ClearPairs()
    {
        Logger.LogDebug("Clearing all pairs");
        ClearRuntimeIndexes();
        DisposePairs(runtimeIndexesAlreadyCleared: true);
        ClearPendingPresenceStates();
        lock (_registryStateLock)
        {
            ResetRegistryStateUnsafe();
        }
        ClearQueuedRuntimeActivations();
        ClearLastAddedUserUnsafe();
        ScheduleCollectionRefreshNotifications(groupChanged: true);
    }

    internal List<UserData> GetVisibleUsers()
    {
        var snapshot = Volatile.Read(ref _registryState);
        var visibleUsers = new List<UserData>(snapshot.AllPairs.Count);
        foreach (var pair in snapshot.AllPairs)
        {
            if (!IsVisibleOutboundSyncTarget(pair))
            {
                continue;
            }

            visibleUsers.Add(pair.UserData);
        }

        return visibleUsers;
    }

    internal bool IsVisibleOutboundSyncTarget(Pair pair)
        => pair.IsOnline
            && pair.IsPaired
            && !pair.IsEffectivelyPaused
            && ShouldActivatePairRuntime(pair);

    private void RequestOutboundFullResendIfVisible(Pair pair, string reason)
    {
        if (!IsVisibleOutboundSyncTarget(pair))
        {
            return;
        }

        Mediator.Publish(new PairOutboundFullResendRequestedMessage(pair.UniqueIdent, reason));
    }

    internal Pair? GetLastAddedUser()
    {
        lock (_lastAddedUserLock)
        {
            return _lastAddedUser;
        }
    }

    public void MarkAllPairsOffline()
    {
        Logger.LogDebug("Marking all pairs offline");
        var activePairs = SnapshotPairs();
        var pairsToOffline = activePairs
            .Where(static pair => pair.IsOnline || pair.HasCachedPlayer)
            .ToArray();

        ClearRuntimeIndexes();
        ClearPendingPresenceStates();

        foreach (var pair in SnapshotPairsForRuntimeCleanup().DistinctBy(static pair => pair.UserData.UID))
        {
            pair.ClearReceivedCharacterData();
            Mediator.Publish(new ClearProfileUserDataMessage(pair.UserData));
        }

        if (pairsToOffline.Length == 1)
        {
            pairsToOffline[0].MarkOffline();
        }
        else if (pairsToOffline.Length > 1)
        {
            Parallel.ForEach(
                pairsToOffline,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Min(PairCleanupParallelism, pairsToOffline.Length) },
                pair => pair.MarkOffline());
        }

        ClearQueuedRuntimeActivations();
        ScheduleCollectionRefreshNotifications();
    }

    public void MarkPairOffline(UserData user)
    {
        if (ShouldBufferOnlineStateDuringBootstrap())
        {
            BufferPendingPresenceState(user.UID, PendingPresenceState.CreateOffline());
            ScheduleCollectionRefreshNotifications();
            return;
        }

        RemovePendingPresenceState(user.UID);
        if (TryGetPair(user, out var pair))
        {
            Mediator.Publish(new ClearProfileUserDataMessage(pair.UserData));
            MarkPairOfflineInternal(pair);
        }

        ScheduleCollectionRefreshNotifications();
    }

    public void MarkPairOnline(OnlineUserIdentDto dto, bool sendNotification = true)
    {
        if (ShouldBufferOnlineStateDuringBootstrap() || !TryGetPair(dto.User, out var pair))
        {
            BufferPendingPresenceState(dto.User.UID, PendingPresenceState.CreateOnline(dto, sendNotification));
            return;
        }

        ApplyOnlineState(pair, dto, sendNotification);
    }

    internal void ReceiveInboundUpdate(PairReceivedUpdate update)
    {
        if (!TryGetPair(update.User, out var pair))
        {
            _pendingInboundUpdates.Buffer(update.User, update, GetInboundUpdateBufferReason(update.UpdateType));
            return;
        }

        if (update.UpdateType == PairInboundUpdateType.Full)
        {
            Mediator.Publish(new EventMessage(new Event(pair.UserData, nameof(PairManager), EventSeverity.Informational, "Received Character Data")));
        }

        pair.ApplyReceivedUpdate(update);
        if (update.UpdateType == PairInboundUpdateType.Full && ShouldActivatePairRuntime(pair))
        {
            QueuePairRuntimeActivation(pair);
        }
    }

    public void ReceiveUploadStatus(UserDto dto)
    {
        if (TryGetPair(dto.User, out var pair) && pair.IsVisible)
        {
            pair.SetIsUploading();
        }
    }

    public void RemoveGroup(GroupData data)
    {
        List<Pair>? revokedPairs = null;
        lock (_registryStateLock)
        {
            RemoveGroupFromRegistryStateUnsafe(data.GID);

            foreach (var pair in SnapshotPairs())
            {
                var previousStatus = pair.UserPair.IndividualPairStatus;
                var previousGroups = pair.UserPair.Groups.ToList();
                if (!pair.RemovePersistentGroup(data.GID))
                {
                    continue;
                }

                if (!pair.HasAnyConnection())
                {
                    RevokeDisconnectedPairUnsafe(pair);
                    (revokedPairs ??= []).Add(pair);
                }
                else
                {
                    RefreshPairMembershipInRegistryStateUnsafe(pair, previousStatus, previousGroups);
                }
            }
        }

        ScheduleRevocationCleanup(revokedPairs, "last group pairing removed");

        ScheduleCollectionRefreshNotifications(groupChanged: true);
    }

    public void RemoveGroupPair(GroupPairDto dto)
    {
        var shouldRemovePairUserInfo = true;
        Pair? revokedPair = null;
        lock (_registryStateLock)
        {
            if (TryGetPair(dto.User, out var pair))
            {
                var previousStatus = pair.UserPair.IndividualPairStatus;
                var previousGroups = pair.UserPair.Groups.ToList();
                if (pair.RemovePersistentGroup(dto.Group.GID))
                {
                    if (!pair.HasAnyConnection())
                    {
                        RevokeDisconnectedPairUnsafe(pair);
                        revokedPair = pair;
                    }
                    else
                    {
                        RefreshPairMembershipInRegistryStateUnsafe(pair, previousStatus, previousGroups);
                    }

                    shouldRemovePairUserInfo = false;
                }
            }

            if (shouldRemovePairUserInfo && TryGetGroupEntry(dto.Group, out var groupEntry))
            {
                var updatedPairUserInfos = new Dictionary<string, GroupPairUserInfo>(groupEntry.PairUserInfos, StringComparer.Ordinal);
                updatedPairUserInfos.Remove(dto.User.UID);
                ReplaceGroupPairUserInfosUnsafe(dto.Group.GID, updatedPairUserInfos);
            }
        }

        ScheduleRevocationCleanup(revokedPair, "last group pairing removed");

        ScheduleCollectionRefreshNotifications(groupChanged: true);
    }

    public void RemoveUserPair(UserDto dto)
    {
        Pair? revokedPair = null;
        lock (_registryStateLock)
        {
            if (TryGetPair(dto.User, out var pair))
            {
                var previousStatus = pair.UserPair.IndividualPairStatus;
                var previousGroups = pair.UserPair.Groups.ToList();
                pair.SetPersistentIndividualStatus(IndividualPairStatus.None);
                if (!pair.HasAnyConnection())
                {
                    RevokeDisconnectedPairUnsafe(pair);
                    revokedPair = pair;
                }
                else
                {
                    RefreshPairMembershipInRegistryStateUnsafe(pair, previousStatus, previousGroups);
                }
            }
        }

        ScheduleRevocationCleanup(revokedPair, "last direct pairing removed");

        ScheduleCollectionRefreshNotifications();
    }

    internal void ClearTemporaryPairs(TemporarySyncChangeReason reason)
    {
        Pair[] temporaryPairs;
        lock (_registryStateLock)
        {
            temporaryPairs = _registryState.AllPairs
                .Where(static pair => pair.HasTemporaryConnection)
                .ToArray();
        }

        foreach (var pair in temporaryPairs)
        {
            UpdateTemporaryPair(new TemporarySyncPairDto(
                new OnlineUserIdentDto(pair.UserData, string.Empty, null),
                TemporarySyncSource.None,
                pair.UserPair.OwnPermissions,
                pair.UserPair.OtherPermissions,
                reason));
        }
    }

    /// <summary>Replaces all locally known temporary relationships with one server snapshot.</summary>
    internal void ReconcileTemporaryPairs(IReadOnlyList<TemporarySyncPairDto> pairs)
    {
        ArgumentNullException.ThrowIfNull(pairs);

        var snapshotUids = pairs
            .Select(static pair => pair.User.User.UID)
            .ToHashSet(StringComparer.Ordinal);
        Pair[] missingPairs;
        lock (_registryStateLock)
        {
            missingPairs = _registryState.AllPairs
                .Where(pair => pair.HasTemporaryConnection && !snapshotUids.Contains(pair.UserData.UID))
                .ToArray();
        }

        foreach (var missingPair in missingPairs)
        {
            UpdateTemporaryPair(new TemporarySyncPairDto(
                new OnlineUserIdentDto(missingPair.UserData, string.Empty, null),
                TemporarySyncSource.None,
                missingPair.UserPair.OwnPermissions,
                missingPair.UserPair.OtherPermissions,
                TemporarySyncChangeReason.Snapshot));
        }

        foreach (var pair in pairs)
            UpdateTemporaryPair(pair);
    }

    private void ApplyOnlineState(Pair pair, OnlineUserIdentDto dto, bool sendNotification)
    {
        var wasOnline = pair.IsOnline;
        Mediator.Publish(new ClearProfileUserDataMessage(dto.User));
        RegisterOnlinePair(pair, dto);

        if (!wasOnline
            && sendNotification
            && _configService.Current.ShowOnlineNotifications
            && (_configService.Current.ShowOnlineNotificationsOnlyForIndividualPairs && pair.IsDirectlyPaired && !pair.IsOneSidedPair
                || !_configService.Current.ShowOnlineNotificationsOnlyForIndividualPairs)
            && (_configService.Current.ShowOnlineNotificationsOnlyForNamedPairs && !string.IsNullOrEmpty(pair.GetNote())
                || !_configService.Current.ShowOnlineNotificationsOnlyForNamedPairs))
        {
            var note = _serverConfigurationManager.GetNoteForUid(pair.UserData.UID);
            var message = !string.IsNullOrEmpty(note)
                ? $"{note} ({pair.UserData.AliasOrUID}) is now online"
                : $"{pair.UserData.AliasOrUID} is now online";
            var profileUser = _configService.Current.ShowProfileImageInOnlineNotifications ? pair.UserData : null;
            Mediator.Publish(new NotificationMessage("User online", message, NotificationType.Info, TimeSpan.FromSeconds(5), ProfileUser: profileUser));
        }

        if (ShouldActivatePairRuntime(pair))
        {
            QueuePairRuntimeActivation(pair);
        }

        Mediator.Publish(new PairOnlineMessage(pair.UniqueIdent));
        ScheduleCollectionRefreshNotifications();
    }

    public void SetGroupInfo(GroupInfoDto dto)
    {
        var changed = TryUpdatePreparedGroup(dto.Group, group =>
        {
            group.Group = dto.Group;
            group.Owner = dto.Owner;
            group.GroupPermissions = dto.GroupPermissions;
            return group;
        });

        if (changed)
        {
            ScheduleCollectionRefreshNotifications(groupChanged: true);
        }
    }

    public void SetGroupPairStatusInfo(GroupPairUserInfoDto dto)
    {
        var changed = false;
        lock (_registryStateLock)
        {
            if (!TryGetGroupEntry(dto.Group, out var groupEntry)
                || !TryGetPairByUid(dto.UID, out var pair)
                || !pair.UserPair.Groups.Contains(dto.Group.GID, StringComparer.Ordinal))
            {
                return;
            }

            var updatedPairUserInfos = new Dictionary<string, GroupPairUserInfo>(groupEntry.PairUserInfos, StringComparer.Ordinal)
            {
                [dto.UID] = dto.GroupUserInfo
            };
            ReplaceGroupPairUserInfosUnsafe(dto.Group.GID, updatedPairUserInfos);
            changed = true;
        }

        if (changed)
        {
            ScheduleCollectionRefreshNotifications(groupChanged: true);
        }
    }

    public void SetGroupPermissions(GroupPermissionDto dto)
    {
        var changed = TryUpdatePreparedGroup(dto.Group, group =>
        {
            group.GroupPermissions = dto.Permissions;
            return group;
        });

        if (changed)
        {
            ScheduleCollectionRefreshNotifications(groupChanged: true);
        }
    }

    public void SetGroupStatusInfo(GroupPairUserInfoDto dto)
    {
        var changed = TryUpdatePreparedGroup(dto.Group, group =>
        {
            group.GroupUserInfo = dto.GroupUserInfo;
            return group;
        });

        if (changed)
        {
            ScheduleCollectionRefreshNotifications(groupChanged: true);
        }
    }

    public void UpdateGroupPairPermissions(GroupPairUserPermissionDto dto)
    {
        var changed = TryUpdatePreparedGroup(dto.Group, group =>
        {
            group.GroupUserPermissions = dto.GroupPairPermissions;
            return group;
        });

        if (changed)
        {
            ScheduleCollectionRefreshNotifications(groupChanged: true);
        }
    }

    public void UpdateIndividualPairStatus(UserIndividualPairStatusDto dto)
    {
        var changed = false;
        Pair? pairToRequestOutboundResend = null;
        lock (_registryStateLock)
        {
            if (TryGetPair(dto.User, out var pair))
            {
                var previousStatus = pair.UserPair.IndividualPairStatus;
                var previousGroups = pair.UserPair.Groups.ToList();
                pair.SetPersistentIndividualStatus(dto.IndividualPairStatus);
                RefreshPairMembershipInRegistryStateUnsafe(pair, previousStatus, previousGroups);
                pairToRequestOutboundResend = pair;
                changed = true;
            }
        }

        if (changed && pairToRequestOutboundResend is not null)
        {
            RequestOutboundFullResendIfVisible(pairToRequestOutboundResend, "individual pair status changed");
            ScheduleCollectionRefreshNotifications();
        }
    }

    public void UpdatePairPermissions(UserPermissionsDto dto)
    {
        if (!TryGetPair(dto.User, out var pair))
        {
            throw new InvalidOperationException("No such pair for " + dto.User.UID);
        }

        var wasEffectivelyPaused = pair.IsEffectivelyPaused;
        if (pair.UserPair.OtherPermissions.IsPaused() != dto.Permissions.IsPaused())
        {
            Mediator.Publish(new ClearProfileUserDataMessage(dto.User));
        }

        pair.SetPersistentOtherPermissions(dto.Permissions);
        Logger.LogTrace("Paused: {paused}, Anims: {anims}, Sounds: {sounds}, VFX: {vfx}",
            pair.UserPair.OtherPermissions.IsPaused(),
            pair.UserPair.OtherPermissions.IsDisableAnimations(),
            pair.UserPair.OtherPermissions.IsDisableSounds(),
            pair.UserPair.OtherPermissions.IsDisableVFX());

        var effectivePaused = pair.IsEffectivelyPaused;
        var pauseTransition = pair.SetRuntimePaused(effectivePaused);
        if (!effectivePaused)
        {
            pair.ApplyLastReceivedDataAfterRuntimeTransition(pauseTransition);
            if (wasEffectivelyPaused)
            {
                RequestOutboundFullResendIfVisible(pair, "pair permissions unpaused");
            }
        }

        ScheduleCollectionRefreshNotifications();
    }

    public void UpdatePairDecoration(UserDecorationDto dto)
    {
        if (!TryGetPair(dto.User, out var pair))
        {
            Logger.LogTrace("Skipping decoration update for missing pair {uid}", dto.User.UID);
            return;
        }

        pair.UpdateUserData(dto.User);
        ScheduleCollectionRefreshNotifications();
    }

    public void UpdateSelfPairPermissions(UserPermissionsDto dto)
    {
        if (!TryGetPair(dto.User, out var pair))
        {
            throw new InvalidOperationException("No such pair for " + dto.User.UID);
        }

        var wasEffectivelyPaused = pair.IsEffectivelyPaused;
        var wasOwnPaused = pair.UserPair.OwnPermissions.IsPaused();
        if (wasOwnPaused != dto.Permissions.IsPaused())
        {
            Mediator.Publish(new ClearProfileUserDataMessage(dto.User));
        }

        pair.SetPersistentOwnPermissions(dto.Permissions);
        Logger.LogTrace("Paused: {paused}, Anims: {anims}, Sounds: {sounds}, VFX: {vfx}",
            pair.UserPair.OwnPermissions.IsPaused(),
            pair.UserPair.OwnPermissions.IsDisableAnimations(),
            pair.UserPair.OwnPermissions.IsDisableSounds(),
            pair.UserPair.OwnPermissions.IsDisableVFX());

        if (wasOwnPaused && !pair.UserPair.OwnPermissions.IsPaused())
        {
            Mediator.Publish(new PairManuallyUnpausedMessage(dto.User));
        }

        var effectivePaused = pair.IsEffectivelyPaused;
        var pauseTransition = pair.SetRuntimePaused(effectivePaused);
        if (!effectivePaused)
        {
            pair.ApplyLastReceivedDataAfterRuntimeTransition(pauseTransition);
            if (wasEffectivelyPaused)
            {
                RequestOutboundFullResendIfVisible(pair, "self permissions unpaused");
            }
        }

        ScheduleCollectionRefreshNotifications();
    }

    public bool RemovePairCompletely(string userUid)
    {
        Pair? revokedPair;
        lock (_registryStateLock)
        {
            revokedPair = RemovePairCompletelyUnsafe(userUid);
        }

        if (revokedPair is not null)
        {
            ScheduleRevocationCleanup(revokedPair, "pair removed completely");
            ScheduleCollectionRefreshNotifications(groupChanged: true);
        }

        return revokedPair is not null;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        _snapshotRefreshCts.Cancel();
        _heightThresholdPolicySignal.Writer.TryComplete();
        _heightThresholdPolicyCts.Cancel();
        Task? snapshotRefreshTask;
        lock (_snapshotRefreshTaskLock)
        {
            snapshotRefreshTask = _snapshotRefreshTask;
        }

        try
        {
            snapshotRefreshTask?.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (_snapshotRefreshCts.IsCancellationRequested)
        {
        }

        try
        {
            _heightThresholdPolicyTask.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (_heightThresholdPolicyCts.IsCancellationRequested)
        {
        }

        _snapshotRefreshCts.Dispose();
        _heightThresholdPolicyCts.Dispose();
        _sessionCleanup.Dispose();
        _revocationCleanup.Dispose();
        _contextMenu.OnMenuOpened -= DalamudContextMenuOnMenuOpened;
        DisposePairs();
    }

    private void DalamudContextMenuOnMenuOpened(IMenuOpenedArgs args)
    {
        if (args.MenuType == ContextMenuType.Inventory)
        {
            return;
        }

        if (!_configService.Current.EnableRightClickMenus)
        {
            return;
        }

        foreach (var pair in EnumerateCurrentPairs().Where(static pair => pair.IsVisible))
        {
            pair.AddContextMenu(args);
        }
    }

    private void DisposePairs(bool runtimeIndexesAlreadyCleared = false)
    {
        Logger.LogDebug("Disposing all pairs");
        foreach (var pair in SnapshotPairs())
        {
            if (runtimeIndexesAlreadyCleared)
            {
                pair.MarkOffline();
                continue;
            }

            MarkPairOfflineInternal(pair);
        }
    }

    private void ReapplyPairData()
    {
        var activePairs = _runtimeRegistry.ActivePairsSnapshot
            .Where(pair => pair.HasReceivedState)
            .ToArray();

        if (activePairs.Length == 0)
        {
            return;
        }

        if (activePairs.Length == 1)
        {
            activePairs[0].ApplyLastReceivedData(forced: true);
            return;
        }

        Parallel.ForEach(
            activePairs,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Min(ReapplyParallelism, activePairs.Length) },
            pair => pair.ApplyLastReceivedData(forced: true));
    }

    private void QueueReapplyPairData()
        => _ = Task.Run(ReapplyPairDataSafely);

    private void ReapplyPairDataSafely()
    {
        try
        {
            ReapplyPairData();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to reapply pair data after cutscene end");
        }
    }

    private void FlushPendingInboundUpdates(Pair pair)
    {
        if (!_pendingInboundUpdates.TryDrain(pair.UserData.UID, out var updates) || updates.Count == 0)
        {
            return;
        }

        var receivedFull = false;
        foreach (var update in updates)
        {
            pair.ApplyReceivedUpdate(update);
            receivedFull |= update.UpdateType == PairInboundUpdateType.Full;
        }

        if (receivedFull && ShouldActivatePairRuntime(pair))
        {
            QueuePairRuntimeActivation(pair);
        }
    }

    private void ApplyPendingPresenceState(Pair pair)
    {
        if (!TryTakePendingPresenceState(pair.UserData.UID, out var pendingState))
        {
            return;
        }

        if (pendingState.IsOnline)
        {
            Logger.LogDebug("Applying buffered online state for pair {uid}", pair.UserData.UID);
            ApplyOnlineState(pair, pendingState.OnlineDto!, pendingState.SendNotification);
            return;
        }

        Logger.LogDebug("Applying buffered offline state for pair {uid}", pair.UserData.UID);
        if (!pair.IsOnline && !pair.HasCachedPlayer)
        {
            return;
        }

        Mediator.Publish(new ClearProfileUserDataMessage(pair.UserData));
        MarkPairOfflineInternal(pair);
    }

    private void BufferPendingPresenceState(string uid, PendingPresenceState pendingState)
    {
        lock (_pendingOnlineLock)
        {
            _pendingPresenceByUid[uid] = pendingState;
        }

        Logger.LogDebug(
            "Buffering {state} state for pair {uid}",
            pendingState.IsOnline ? "online" : "offline",
            uid);

        if (!ShouldBufferOnlineStateDuringBootstrap() && TryGetPairByUid(uid, out var pair))
        {
            ApplyPendingPresenceState(pair);
        }
    }

    private bool HasPendingPresenceState(string uid)
    {
        lock (_pendingOnlineLock)
        {
            return _pendingPresenceByUid.ContainsKey(uid);
        }
    }

    internal void BeginBootstrapOnlineBuffering()
    {
        lock (_pendingOnlineLock)
        {
            _bufferOnlineDuringBootstrap = true;
        }
    }

    internal void EndBootstrapOnlineBuffering()
    {
        lock (_pendingOnlineLock)
        {
            _bufferOnlineDuringBootstrap = false;
        }
    }

    private void ClearPendingPresenceStates()
    {
        lock (_pendingOnlineLock)
        {
            _pendingPresenceByUid.Clear();
        }
    }

    private void RemovePendingPresenceState(string uid)
    {
        lock (_pendingOnlineLock)
        {
            _pendingPresenceByUid.Remove(uid);
        }
    }

    private bool TryTakePendingPresenceState(string uid, out PendingPresenceState pendingState)
    {
        lock (_pendingOnlineLock)
        {
            if (_pendingPresenceByUid.Remove(uid, out var removedState))
            {
                pendingState = removedState;
                return true;
            }
        }

        pendingState = null!;
        return false;
    }

    private bool ShouldBufferOnlineStateDuringBootstrap()
    {
        lock (_pendingOnlineLock)
        {
            return _bufferOnlineDuringBootstrap;
        }
    }

    private static string GetInboundUpdateBufferReason(PairInboundUpdateType updateType)
        => updateType switch
        {
            PairInboundUpdateType.Full => "full character data before pair exists",
            PairInboundUpdateType.VisualSingle => "visual single before pair exists",
            PairInboundUpdateType.VisualBatch => "visual delta before pair exists",
            PairInboundUpdateType.Mods => "mods delta before pair exists",
            _ => "pair update before pair exists",
        };

    private static PairRegistryState CreatePreparedRegistryStateUnsafe(
        IReadOnlyDictionary<string, Pair> pairsByUid,
        IReadOnlyCollection<GroupFullInfoDto> groups)
        => CreateRegistryStateUnsafe(pairsByUid, groups, cloneGroups: false);

    private static PairRegistryState CreateRegistryStateUnsafe(
        IReadOnlyDictionary<string, Pair> pairsByUid,
        IReadOnlyCollection<GroupFullInfoDto> groups,
        bool cloneGroups)
    {
        var pairsByUidCopy = new Dictionary<string, Pair>(pairsByUid, StringComparer.Ordinal);
        var groupEntriesByGid = new Dictionary<string, GroupCollectionEntry>(groups.Count, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var storedGroup = cloneGroups ? CloneGroupInfoSnapshot(group) : group;
            groupEntriesByGid[storedGroup.Group.GID] = new GroupCollectionEntry(
                storedGroup,
                [],
                new Dictionary<string, GroupPairUserInfo>(storedGroup.GroupPairUserInfos, StringComparer.Ordinal));
        }

        var allPairs = pairsByUidCopy.Values.ToList();
        var directPairs = allPairs
            .Where(static pair => pair.IndividualPairStatus != IndividualPairStatus.None)
            .ToList();
        var pairsWithGroups = new Dictionary<Pair, List<GroupFullInfoDto>>(allPairs.Count);

        foreach (var pair in allPairs)
        {
            var pairGroups = new List<GroupFullInfoDto>();
            foreach (var gid in pair.UserPair.Groups.Distinct(StringComparer.Ordinal))
            {
                if (!groupEntriesByGid.TryGetValue(gid, out var groupEntry))
                {
                    continue;
                }

                pairGroups.Add(groupEntry.GroupInfo);
                groupEntry.Pairs.Add(pair);
            }

            pairsWithGroups[pair] = pairGroups;
        }

        foreach (var (gid, groupEntry) in groupEntriesByGid.ToArray())
        {
            if (groupEntry.PairUserInfos.Count == 0)
            {
                continue;
            }

            var memberUids = groupEntry.Pairs
                .Select(static pair => pair.UserData.UID)
                .ToHashSet(StringComparer.Ordinal);
            var filteredPairUserInfos = groupEntry.PairUserInfos
                .Where(kvp => memberUids.Contains(kvp.Key))
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal);

            if (filteredPairUserInfos.Count == groupEntry.PairUserInfos.Count)
            {
                continue;
            }

            groupEntriesByGid[gid] = new GroupCollectionEntry(groupEntry.GroupInfo, groupEntry.Pairs, filteredPairUserInfos);
        }

        var groupPairs = groupEntriesByGid.Values.ToDictionary(
            static entry => entry.GroupInfo,
            static entry => entry.Pairs);

        return new(pairsByUidCopy, allPairs, directPairs, groupPairs, pairsWithGroups, groupEntriesByGid);
    }

    private static PairCollectionView CreateCollectionView(PairRegistryState state)
    {
        var groupsByGid = new Dictionary<string, GroupFullInfoDto>(state.GroupsByGid.Count, StringComparer.Ordinal);
        var groups = new List<GroupFullInfoDto>(state.GroupsByGid.Count);
        foreach (var (gid, entry) in state.GroupsByGid)
        {
            var viewGroup = CloneGroupInfoSnapshot(entry.GroupInfo);
            viewGroup.GroupPairUserInfos.Clear();
            foreach (var (uid, groupUserInfo) in entry.PairUserInfos)
            {
                viewGroup.GroupPairUserInfos[uid] = groupUserInfo;
            }

            groupsByGid[gid] = viewGroup;
            groups.Add(viewGroup);
        }

        var groupPairs = new Dictionary<GroupFullInfoDto, IReadOnlyList<Pair>>(state.GroupsByGid.Count);
        foreach (var (gid, entry) in state.GroupsByGid)
        {
            groupPairs[groupsByGid[gid]] = new ReadOnlyCollection<Pair>(entry.Pairs);
        }

        var pairsWithGroups = new Dictionary<Pair, IReadOnlyList<GroupFullInfoDto>>(state.PairsWithGroups.Count);
        foreach (var (pair, pairGroups) in state.PairsWithGroups)
        {
            var viewPairGroups = new List<GroupFullInfoDto>(pairGroups.Count);
            foreach (var group in pairGroups)
            {
                if (groupsByGid.TryGetValue(group.Group.GID, out var viewGroup))
                {
                    viewPairGroups.Add(viewGroup);
                }
            }

            pairsWithGroups[pair] = new ReadOnlyCollection<GroupFullInfoDto>(viewPairGroups);
        }

        return new(
            new ReadOnlyDictionary<string, Pair>(state.PairsByUid),
            new ReadOnlyCollection<Pair>(state.DirectPairs),
            new ReadOnlyDictionary<GroupFullInfoDto, IReadOnlyList<Pair>>(groupPairs),
            new ReadOnlyDictionary<Pair, IReadOnlyList<GroupFullInfoDto>>(pairsWithGroups),
            new ReadOnlyDictionary<string, GroupFullInfoDto>(groupsByGid),
            new ReadOnlyCollection<GroupFullInfoDto>(groups));
    }

    private static PairRegistryState CreateEmptyRegistryState()
        => new(
            new Dictionary<string, Pair>(StringComparer.Ordinal),
            [],
            [],
            new Dictionary<GroupFullInfoDto, List<Pair>>(),
            new Dictionary<Pair, List<GroupFullInfoDto>>(),
            new Dictionary<string, GroupCollectionEntry>(StringComparer.Ordinal));

    private void ReplaceRegistryStateUnsafe(PairRegistryState state)
        => Volatile.Write(ref _registryState, state);

    private void ResetRegistryStateUnsafe()
        => ReplaceRegistryStateUnsafe(CreateEmptyRegistryState());

    private void AddPairToRegistryStateUnsafe(Pair pair)
    {
        var snapshot = Volatile.Read(ref _registryState);
        var pairsByUid = new Dictionary<string, Pair>(snapshot.PairsByUid, StringComparer.Ordinal)
        {
            [pair.UserData.UID] = pair,
        };
        var allPairs = new List<Pair>(snapshot.AllPairs.Count + 1);
        allPairs.AddRange(snapshot.AllPairs);
        allPairs.Add(pair);

        List<Pair> directPairs = snapshot.DirectPairs;
        if (pair.IndividualPairStatus != IndividualPairStatus.None)
        {
            directPairs = new List<Pair>(snapshot.DirectPairs.Count + 1);
            directPairs.AddRange(snapshot.DirectPairs);
            directPairs.Add(pair);
        }

        Dictionary<string, GroupCollectionEntry> groupsByGid = snapshot.GroupsByGid;
        Dictionary<GroupFullInfoDto, List<Pair>> groupPairs = snapshot.GroupPairs;
        var pairsWithGroups = new Dictionary<Pair, List<GroupFullInfoDto>>(snapshot.PairsWithGroups)
        {
            [pair] = [],
        };

        foreach (var gid in pair.UserPair.Groups.Distinct(StringComparer.Ordinal))
        {
            if (!snapshot.GroupsByGid.TryGetValue(gid, out var groupEntry))
            {
                continue;
            }

            if (ReferenceEquals(groupsByGid, snapshot.GroupsByGid))
            {
                groupsByGid = new Dictionary<string, GroupCollectionEntry>(snapshot.GroupsByGid, StringComparer.Ordinal);
            }

            if (ReferenceEquals(groupPairs, snapshot.GroupPairs))
            {
                groupPairs = new Dictionary<GroupFullInfoDto, List<Pair>>(snapshot.GroupPairs);
            }

            var updatedPairs = new List<Pair>(groupEntry.Pairs.Count + 1);
            updatedPairs.AddRange(groupEntry.Pairs);
            updatedPairs.Add(pair);
            var updatedPairUserInfos = groupEntry.PairUserInfos;
            if (!updatedPairUserInfos.ContainsKey(pair.UserData.UID)
                && groupEntry.GroupInfo.GroupPairUserInfos.TryGetValue(pair.UserData.UID, out var pairUserInfo))
            {
                updatedPairUserInfos = new Dictionary<string, GroupPairUserInfo>(groupEntry.PairUserInfos, StringComparer.Ordinal)
                {
                    [pair.UserData.UID] = pairUserInfo
                };
            }

            var updatedEntry = new GroupCollectionEntry(groupEntry.GroupInfo, updatedPairs, updatedPairUserInfos);
            groupsByGid[gid] = updatedEntry;
            groupPairs.Remove(groupEntry.GroupInfo);
            groupPairs[updatedEntry.GroupInfo] = updatedPairs;
            pairsWithGroups[pair].Add(updatedEntry.GroupInfo);
        }

        ReplaceRegistryStateUnsafe(new(pairsByUid, allPairs, directPairs, groupPairs, pairsWithGroups, groupsByGid));
    }

    private Pair CreatePairUnsafe(UserFullPairDto userPair, Pair? preparedPair = null)
        => preparedPair ?? _pairFactory.Create(userPair);

    private void RevokeDisconnectedPairUnsafe(Pair pair)
    {
        MarkPairOfflineInternal(pair);
        RemovePairFromRegistryStateUnsafe(pair);
        ClearLastAddedUserUnsafe(pair.UserData.UID);
    }

    private void RemovePairFromRegistryStateUnsafe(Pair pair)
    {
        var snapshot = Volatile.Read(ref _registryState);
        var pairsByUid = new Dictionary<string, Pair>(snapshot.PairsByUid, StringComparer.Ordinal);
        pairsByUid.Remove(pair.UserData.UID);

        var allPairs = new List<Pair>(snapshot.AllPairs);
        allPairs.Remove(pair);

        var directPairs = new List<Pair>(snapshot.DirectPairs);
        directPairs.Remove(pair);

        Dictionary<string, GroupCollectionEntry> groupsByGid = snapshot.GroupsByGid;
        Dictionary<GroupFullInfoDto, List<Pair>> groupPairs = snapshot.GroupPairs;
        var pairsWithGroups = new Dictionary<Pair, List<GroupFullInfoDto>>(snapshot.PairsWithGroups);
        if (pairsWithGroups.TryGetValue(pair, out var existingGroups))
        {
            pairsWithGroups.Remove(pair);
            foreach (var groupInfo in existingGroups)
            {
                var gid = groupInfo.Group.GID;
                if (!snapshot.GroupsByGid.TryGetValue(gid, out var groupEntry))
                {
                    continue;
                }

                if (ReferenceEquals(groupsByGid, snapshot.GroupsByGid))
                {
                    groupsByGid = new Dictionary<string, GroupCollectionEntry>(snapshot.GroupsByGid, StringComparer.Ordinal);
                }

                if (ReferenceEquals(groupPairs, snapshot.GroupPairs))
                {
                    groupPairs = new Dictionary<GroupFullInfoDto, List<Pair>>(snapshot.GroupPairs);
                }

                var updatedPairs = new List<Pair>(groupEntry.Pairs);
                updatedPairs.Remove(pair);
                var updatedPairUserInfos = new Dictionary<string, GroupPairUserInfo>(groupEntry.PairUserInfos, StringComparer.Ordinal);
                updatedPairUserInfos.Remove(pair.UserData.UID);

                var updatedEntry = new GroupCollectionEntry(groupEntry.GroupInfo, updatedPairs, updatedPairUserInfos);
                groupsByGid[gid] = updatedEntry;
                groupPairs.Remove(groupEntry.GroupInfo);
                groupPairs[updatedEntry.GroupInfo] = updatedPairs;
            }
        }

        ReplaceRegistryStateUnsafe(new(pairsByUid, allPairs, directPairs, groupPairs, pairsWithGroups, groupsByGid));
    }

    private void RefreshPairMembershipInRegistryStateUnsafe(
        Pair pair,
        IndividualPairStatus previousDirectStatus,
        IReadOnlyCollection<string> previousGroups)
    {
        var snapshot = Volatile.Read(ref _registryState);
        if (!snapshot.PairsWithGroups.ContainsKey(pair))
        {
            AddPairToRegistryStateUnsafe(pair);
            return;
        }

        List<Pair> directPairs = snapshot.DirectPairs;
        var wasDirect = previousDirectStatus != IndividualPairStatus.None;
        var isDirect = pair.IndividualPairStatus != IndividualPairStatus.None;
        if (wasDirect != isDirect)
        {
            directPairs = new List<Pair>(snapshot.DirectPairs);
            if (isDirect)
            {
                directPairs.Add(pair);
            }
            else
            {
                directPairs.Remove(pair);
            }
        }

        var previousGroupIds = new HashSet<string>(previousGroups, StringComparer.Ordinal);
        var currentGroupIds = new HashSet<string>(pair.UserPair.Groups, StringComparer.Ordinal);
        if (previousGroupIds.SetEquals(currentGroupIds))
        {
            if (!ReferenceEquals(directPairs, snapshot.DirectPairs))
            {
                ReplaceRegistryStateUnsafe(new(snapshot.PairsByUid, snapshot.AllPairs, directPairs, snapshot.GroupPairs, snapshot.PairsWithGroups, snapshot.GroupsByGid));
            }

            return;
        }

        Dictionary<string, GroupCollectionEntry> groupsByGid = snapshot.GroupsByGid;
        Dictionary<GroupFullInfoDto, List<Pair>> groupPairs = snapshot.GroupPairs;
        var pairsWithGroups = new Dictionary<Pair, List<GroupFullInfoDto>>(snapshot.PairsWithGroups);
        var updatedPairGroups = snapshot.PairsWithGroups.TryGetValue(pair, out var currentPairGroups)
            ? new List<GroupFullInfoDto>(currentPairGroups)
            : [];

        foreach (var removedGroupId in previousGroupIds.Except(currentGroupIds))
        {
            if (!snapshot.GroupsByGid.TryGetValue(removedGroupId, out var groupEntry))
            {
                continue;
            }

            if (ReferenceEquals(groupsByGid, snapshot.GroupsByGid))
            {
                groupsByGid = new Dictionary<string, GroupCollectionEntry>(snapshot.GroupsByGid, StringComparer.Ordinal);
            }

            if (ReferenceEquals(groupPairs, snapshot.GroupPairs))
            {
                groupPairs = new Dictionary<GroupFullInfoDto, List<Pair>>(snapshot.GroupPairs);
            }

            var updatedPairs = new List<Pair>(groupEntry.Pairs);
            updatedPairs.Remove(pair);
            var updatedPairUserInfos = new Dictionary<string, GroupPairUserInfo>(groupEntry.PairUserInfos, StringComparer.Ordinal);
            updatedPairUserInfos.Remove(pair.UserData.UID);

            var updatedEntry = new GroupCollectionEntry(groupEntry.GroupInfo, updatedPairs, updatedPairUserInfos);
            groupsByGid[removedGroupId] = updatedEntry;
            groupPairs.Remove(groupEntry.GroupInfo);
            groupPairs[updatedEntry.GroupInfo] = updatedPairs;
            updatedPairGroups.RemoveAll(group => string.Equals(group.Group.GID, removedGroupId, StringComparison.Ordinal));
        }

        foreach (var addedGroupId in currentGroupIds.Except(previousGroupIds))
        {
            if (!snapshot.GroupsByGid.TryGetValue(addedGroupId, out var groupEntry))
            {
                continue;
            }

            if (ReferenceEquals(groupsByGid, snapshot.GroupsByGid))
            {
                groupsByGid = new Dictionary<string, GroupCollectionEntry>(snapshot.GroupsByGid, StringComparer.Ordinal);
            }

            if (ReferenceEquals(groupPairs, snapshot.GroupPairs))
            {
                groupPairs = new Dictionary<GroupFullInfoDto, List<Pair>>(snapshot.GroupPairs);
            }

            var updatedPairs = new List<Pair>(groupEntry.Pairs.Count + 1);
            updatedPairs.AddRange(groupEntry.Pairs);
            updatedPairs.Add(pair);
            var updatedPairUserInfos = groupEntry.PairUserInfos;
            if (!updatedPairUserInfos.ContainsKey(pair.UserData.UID)
                && groupEntry.GroupInfo.GroupPairUserInfos.TryGetValue(pair.UserData.UID, out var pairUserInfo))
            {
                updatedPairUserInfos = new Dictionary<string, GroupPairUserInfo>(groupEntry.PairUserInfos, StringComparer.Ordinal)
                {
                    [pair.UserData.UID] = pairUserInfo
                };
            }

            var updatedEntry = new GroupCollectionEntry(groupEntry.GroupInfo, updatedPairs, updatedPairUserInfos);
            groupsByGid[addedGroupId] = updatedEntry;
            groupPairs.Remove(groupEntry.GroupInfo);
            groupPairs[updatedEntry.GroupInfo] = updatedPairs;
            updatedPairGroups.Add(updatedEntry.GroupInfo);
        }

        pairsWithGroups[pair] = updatedPairGroups;
        ReplaceRegistryStateUnsafe(new(snapshot.PairsByUid, snapshot.AllPairs, directPairs, groupPairs, pairsWithGroups, groupsByGid));
    }

    private bool TryUpdatePreparedGroup(GroupData groupData, Func<GroupFullInfoDto, GroupFullInfoDto> updater)
    {
        if (!TryGetGroup(groupData, out var originalGroup))
        {
            return false;
        }

        var preparedGroup = updater(CloneGroupInfoSnapshot(originalGroup));
        lock (_registryStateLock)
        {
            if (!TryGetGroup(groupData, out var currentGroup))
            {
                return false;
            }

            if (!ReferenceEquals(currentGroup, originalGroup))
            {
                preparedGroup = updater(CloneGroupInfoSnapshot(currentGroup));
            }

            UpsertPreparedGroupInRegistryStateUnsafe(preparedGroup);
            return true;
        }
    }

    private void UpsertPreparedGroupInRegistryStateUnsafe(GroupFullInfoDto groupInfo)
    {
        var snapshot = Volatile.Read(ref _registryState);
        var gid = groupInfo.Group.GID;

        if (snapshot.GroupsByGid.TryGetValue(gid, out var existingEntry))
        {
            var groupPairs = new Dictionary<GroupFullInfoDto, List<Pair>>(snapshot.GroupPairs);
            groupPairs.Remove(existingEntry.GroupInfo);
            groupPairs[groupInfo] = existingEntry.Pairs;

            var groupsByGid = new Dictionary<string, GroupCollectionEntry>(snapshot.GroupsByGid, StringComparer.Ordinal)
            {
                [gid] = new GroupCollectionEntry(groupInfo, existingEntry.Pairs, existingEntry.PairUserInfos),
            };

            Dictionary<Pair, List<GroupFullInfoDto>> pairsWithGroups = snapshot.PairsWithGroups;
            if (existingEntry.Pairs.Count > 0)
            {
                pairsWithGroups = new Dictionary<Pair, List<GroupFullInfoDto>>(snapshot.PairsWithGroups);
                foreach (var pair in existingEntry.Pairs)
                {
                    if (!snapshot.PairsWithGroups.TryGetValue(pair, out var existingGroups))
                    {
                        continue;
                    }

                    var updatedGroups = new List<GroupFullInfoDto>(existingGroups.Count);
                    foreach (var existingGroup in existingGroups)
                    {
                        updatedGroups.Add(string.Equals(existingGroup.Group.GID, gid, StringComparison.Ordinal) ? groupInfo : existingGroup);
                    }

                    pairsWithGroups[pair] = updatedGroups;
                }
            }

            ReplaceRegistryStateUnsafe(new(snapshot.PairsByUid, snapshot.AllPairs, snapshot.DirectPairs, groupPairs, pairsWithGroups, groupsByGid));
            return;
        }

        var memberPairs = snapshot.AllPairs
            .Where(pair => pair.UserPair.Groups.Contains(gid, StringComparer.Ordinal))
            .ToList();
        var newGroupEntry = new GroupCollectionEntry(
            groupInfo,
            memberPairs,
            FilterGroupPairUserInfos(groupInfo.GroupPairUserInfos, memberPairs));
        var newGroupPairs = new Dictionary<GroupFullInfoDto, List<Pair>>(snapshot.GroupPairs)
        {
            [groupInfo] = memberPairs,
        };
        var newGroupsByGid = new Dictionary<string, GroupCollectionEntry>(snapshot.GroupsByGid, StringComparer.Ordinal)
        {
            [gid] = newGroupEntry,
        };

        Dictionary<Pair, List<GroupFullInfoDto>> newPairsWithGroups = snapshot.PairsWithGroups;
        if (memberPairs.Count > 0)
        {
            newPairsWithGroups = new Dictionary<Pair, List<GroupFullInfoDto>>(snapshot.PairsWithGroups);
            foreach (var pair in memberPairs)
            {
                var updatedGroups = snapshot.PairsWithGroups.TryGetValue(pair, out var existingGroups)
                    ? new List<GroupFullInfoDto>(existingGroups)
                    : [];
                updatedGroups.Add(groupInfo);
                newPairsWithGroups[pair] = updatedGroups;
            }
        }

        ReplaceRegistryStateUnsafe(new(snapshot.PairsByUid, snapshot.AllPairs, snapshot.DirectPairs, newGroupPairs, newPairsWithGroups, newGroupsByGid));
    }

    private void UpsertFullGroupInRegistryStateUnsafe(GroupFullInfoDto groupInfo)
    {
        var snapshot = Volatile.Read(ref _registryState);
        var gid = groupInfo.Group.GID;

        if (snapshot.GroupsByGid.TryGetValue(gid, out var existingEntry))
        {
            var filteredPairUserInfos = FilterGroupPairUserInfos(groupInfo.GroupPairUserInfos, existingEntry.Pairs);
            var groupPairs = new Dictionary<GroupFullInfoDto, List<Pair>>(snapshot.GroupPairs);
            groupPairs.Remove(existingEntry.GroupInfo);
            groupPairs[groupInfo] = existingEntry.Pairs;

            var groupsByGid = new Dictionary<string, GroupCollectionEntry>(snapshot.GroupsByGid, StringComparer.Ordinal)
            {
                [gid] = new GroupCollectionEntry(groupInfo, existingEntry.Pairs, filteredPairUserInfos),
            };

            Dictionary<Pair, List<GroupFullInfoDto>> pairsWithGroups = snapshot.PairsWithGroups;
            if (existingEntry.Pairs.Count > 0)
            {
                pairsWithGroups = new Dictionary<Pair, List<GroupFullInfoDto>>(snapshot.PairsWithGroups);
                foreach (var pair in existingEntry.Pairs)
                {
                    if (!snapshot.PairsWithGroups.TryGetValue(pair, out var existingGroups))
                    {
                        continue;
                    }

                    var updatedGroups = new List<GroupFullInfoDto>(existingGroups.Count);
                    foreach (var existingGroup in existingGroups)
                    {
                        updatedGroups.Add(string.Equals(existingGroup.Group.GID, gid, StringComparison.Ordinal) ? groupInfo : existingGroup);
                    }

                    pairsWithGroups[pair] = updatedGroups;
                }
            }

            ReplaceRegistryStateUnsafe(new(snapshot.PairsByUid, snapshot.AllPairs, snapshot.DirectPairs, groupPairs, pairsWithGroups, groupsByGid));
            return;
        }

        UpsertPreparedGroupInRegistryStateUnsafe(groupInfo);
    }

    private void ReplaceGroupPairUserInfosUnsafe(string groupId, Dictionary<string, GroupPairUserInfo> pairUserInfos)
    {
        var snapshot = Volatile.Read(ref _registryState);
        if (!snapshot.GroupsByGid.TryGetValue(groupId, out var existingEntry))
        {
            return;
        }

        var groupsByGid = new Dictionary<string, GroupCollectionEntry>(snapshot.GroupsByGid, StringComparer.Ordinal)
        {
            [groupId] = new GroupCollectionEntry(existingEntry.GroupInfo, existingEntry.Pairs, pairUserInfos)
        };

        ReplaceRegistryStateUnsafe(new(snapshot.PairsByUid, snapshot.AllPairs, snapshot.DirectPairs, snapshot.GroupPairs, snapshot.PairsWithGroups, groupsByGid));
    }

    private void RemoveGroupFromRegistryStateUnsafe(string groupId)
    {
        var snapshot = Volatile.Read(ref _registryState);
        if (!snapshot.GroupsByGid.TryGetValue(groupId, out var existingEntry))
        {
            return;
        }

        var groupPairs = new Dictionary<GroupFullInfoDto, List<Pair>>(snapshot.GroupPairs);
        groupPairs.Remove(existingEntry.GroupInfo);

        var groupsByGid = new Dictionary<string, GroupCollectionEntry>(snapshot.GroupsByGid, StringComparer.Ordinal);
        groupsByGid.Remove(groupId);

        var pairsWithGroups = new Dictionary<Pair, List<GroupFullInfoDto>>(snapshot.PairsWithGroups);
        foreach (var pair in existingEntry.Pairs)
        {
            if (!snapshot.PairsWithGroups.TryGetValue(pair, out var existingGroups))
            {
                continue;
            }

            var updatedGroups = new List<GroupFullInfoDto>(existingGroups);
            updatedGroups.RemoveAll(group => string.Equals(group.Group.GID, groupId, StringComparison.Ordinal));
            pairsWithGroups[pair] = updatedGroups;
        }

        ReplaceRegistryStateUnsafe(new(snapshot.PairsByUid, snapshot.AllPairs, snapshot.DirectPairs, groupPairs, pairsWithGroups, groupsByGid));
    }

    private void ScheduleCollectionRefreshNotifications(bool groupChanged = false)
    {
        if (groupChanged)
        {
            Interlocked.Exchange(ref _pendingGroupCollectionChanged, 1);
        }

        Interlocked.Increment(ref _snapshotRefreshVersion);
        if (Interlocked.CompareExchange(ref _snapshotRefreshScheduled, 1, 0) != 0)
        {
            return;
        }

        StartSnapshotRefreshWorker();
    }

    private async Task ProcessSnapshotRefreshAsync(CancellationToken token)
    {
        long lastProcessedVersion = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var requestedVersion = Volatile.Read(ref _snapshotRefreshVersion);
                await Task.Delay(SnapshotRefreshDebounceDelay, token).ConfigureAwait(false);
                if (requestedVersion != Volatile.Read(ref _snapshotRefreshVersion))
                {
                    continue;
                }

                lastProcessedVersion = requestedVersion;
                PublishSnapshotRefresh(Interlocked.Exchange(ref _pendingGroupCollectionChanged, 0) != 0);
                if (lastProcessedVersion == Volatile.Read(ref _snapshotRefreshVersion))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stop pair snappshot refresh
        }
        finally
        {
            Interlocked.Exchange(ref _snapshotRefreshScheduled, 0);
            if (!_snapshotRefreshCts.IsCancellationRequested
                && lastProcessedVersion != Volatile.Read(ref _snapshotRefreshVersion)
                && Interlocked.CompareExchange(ref _snapshotRefreshScheduled, 1, 0) == 0)
            {
                StartSnapshotRefreshWorker();
            }
        }
    }

    private void StartSnapshotRefreshWorker()
    {
        lock (_snapshotRefreshTaskLock)
        {
            if (_snapshotRefreshCts.IsCancellationRequested)
            {
                Interlocked.Exchange(ref _snapshotRefreshScheduled, 0);
                return;
            }

            _snapshotRefreshTask = Task.Run(
                () => ProcessSnapshotRefreshAsync(_snapshotRefreshCts.Token),
                _snapshotRefreshCts.Token);
        }
    }

    private void PublishSnapshotRefresh(bool groupChanged)
    {
        Mediator.Publish(new RefreshUiMessage());
        Mediator.Publish(new PairDataChangedMessage());
        if (groupChanged)
        {
            Mediator.Publish(new GroupCollectionChangedMessage());
        }
    }

    private bool IsBlacklisted(string uid)
        => _blacklist?.IsBlacklisted(uid) ?? false;

    private Pair? RemovePairCompletelyUnsafe(string uid)
    {
        RemovePendingPresenceState(uid);

        if (!TryGetPairByUid(uid, out var pair))
        {
            return null;
        }

        MarkPairOfflineInternal(pair);
        RemovePairFromRegistryStateUnsafe(pair);

        ClearLastAddedUserUnsafe(uid);

        return pair;
    }

    private static Dictionary<string, GroupPairUserInfo> FilterGroupPairUserInfos(
        IReadOnlyDictionary<string, GroupPairUserInfo> pairUserInfos,
        IEnumerable<Pair> memberPairs)
    {
        var memberUids = memberPairs
            .Select(static pair => pair.UserData.UID)
            .ToHashSet(StringComparer.Ordinal);

        var filteredInfos = new Dictionary<string, GroupPairUserInfo>(StringComparer.Ordinal);
        foreach (var (uid, groupUserInfo) in pairUserInfos)
        {
            if (memberUids.Contains(uid))
            {
                filteredInfos[uid] = groupUserInfo;
            }
        }

        return filteredInfos;
    }

    private static GroupFullInfoDto CloneGroupInfoSnapshot(GroupFullInfoDto group)
        => new(
            new GroupData(group.Group.GID, group.Group.Alias, group.Group.CreatedAt, group.Group.HasPassword),
            new UserData(
                group.Owner.UID,
                group.Owner.Alias,
                group.Owner.IsAdmin,
                group.Owner.IsModerator,
                group.Owner.HasVanity,
                group.Owner.TextColorHex,
                group.Owner.TextGlowColorHex),
            group.GroupPermissions,
            group.GroupUserPermissions,
            group.GroupUserInfo,
            new Dictionary<string, GroupPairUserInfo>(group.GroupPairUserInfos, StringComparer.Ordinal),
            group.GroupUserCount);

    private void UpdateLastAddedUser(Pair pair, long inboundSequence)
    {
        lock (_lastAddedUserLock)
        {
            if (inboundSequence != 0)
            {
                if (inboundSequence < _lastAddedUserSequence)
                {
                    return;
                }

                _lastAddedUserSequence = inboundSequence;
            }

            _lastAddedUser = pair;
        }
    }

    private void ClearLastAddedUserUnsafe(string? uid = null)
    {
        lock (_lastAddedUserLock)
        {
            if (!string.IsNullOrEmpty(uid)
                && !string.Equals(_lastAddedUser?.UserData.UID, uid, StringComparison.Ordinal))
            {
                return;
            }

            _lastAddedUser = null;
            if (uid is null || string.IsNullOrEmpty(uid))
            {
                _lastAddedUserSequence = 0;
            }
        }
    }

    private void RegisterOnlinePair(Pair pair, OnlineUserIdentDto dto)
    {
        var previousIdent = pair.SetOnlineState(dto);
        _runtimeRegistry.RegisterOnline(pair, previousIdent, dto.Ident);
    }

    private void ClearRuntimeIndexes()
        => _runtimeRegistry.Clear();

    private void MarkPairOfflineInternal(Pair pair)
    {
        _runtimeRegistry.MarkOffline(pair, pair.Ident);
        pair.MarkOffline();
    }

    private void TryActivatePairRuntimeByHash(string? hashedContentId, nint address)
    {
        if (string.IsNullOrWhiteSpace(hashedContentId))
        {
            return;
        }

        if (_actorObjectService.DrawHooksActive
            && !CanActivateVisiblePairRuntime(hashedContentId, address))
        {
            return;
        }

        if (_runtimeRegistry.TryGetOnlinePairByIdent(hashedContentId, out var pair))
        {
            QueuePairRuntimeActivation(pair);
        }
    }

    private void TryActivatePairRuntimeByAddress(nint address)
    {
        if (!_actorObjectService.DrawHooksActive || address == nint.Zero)
        {
            return;
        }

        if (!_actorObjectService.TryResolveDescriptorByAddress(address, out var descriptor))
        {
            return;
        }

        TryActivatePairRuntimeByHash(descriptor.HashedContentId, descriptor.Address);
    }

    private void TryReleasePairRuntimeByAddress(nint address)
    {
        if (!_actorObjectService.DrawHooksActive || address == nint.Zero)
        {
            return;
        }

        if (!_actorObjectService.TryResolveDescriptorByAddress(address, out var descriptor))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(descriptor.HashedContentId)
            || !_runtimeRegistry.TryGetOnlinePairByIdent(descriptor.HashedContentId, out var pair))
        {
            return;
        }

        ReleasePairRuntimeIfUnbound(pair);
    }

    private void HandleActorAddressTracked(ActorAddressTrackedMessage msg)
    {
        if (msg.Address == nint.Zero)
        {
            return;
        }

        if (msg.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc)
        {
            TryActivatePairRuntimeByHash(msg.HashedContentId, msg.Address);
            TryRouteRoutedPairHandler(msg.HashedContentId, msg.Address, handler => handler.RouteActorAddressTracked(msg));

            return;
        }

    }

    private void HandleActorAddressUntracked(ActorAddressUntrackedMessage msg)
    {
        if (msg.Address == nint.Zero)
        {
            return;
        }

        if (msg.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc)
        {
            TryRouteRoutedPairHandler(msg.HashedContentId, msg.Address, handler => handler.RouteActorAddressUntracked(msg));

            TryReleasePairRuntimeByHash(msg.HashedContentId);

            return;
        }

    }

    private void HandleActorAddressReplaced(ActorAddressReplacedMessage msg)
    {
        if (msg.OldAddress == nint.Zero || msg.NewAddress == nint.Zero || msg.OldAddress == msg.NewAddress)
        {
            return;
        }

        if (msg.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc)
        {
            TryActivatePairRuntimeByHash(msg.HashedContentId, msg.NewAddress);
            if (!TryRouteRoutedPairHandler(msg.HashedContentId, msg.OldAddress, handler => handler.RouteActorAddressReplaced(msg)))
            {
                TryRouteRoutedPairHandler(msg.HashedContentId, msg.NewAddress, handler => handler.RouteActorAddressReplaced(msg));
            }

            return;
        }

    }

    private bool TryRouteRoutedPairHandler(string? hashedContentId, nint address, Action<PairHandler> route)
    {
        if (!string.IsNullOrWhiteSpace(hashedContentId)
            && _runtimeRegistry.TryGetOnlinePairByIdent(hashedContentId, out var pair)
            && TryRouteActiveHandler(pair, route))
        {
            return true;
        }

        if (address == nint.Zero)
        {
            return false;
        }

        if (_actorObjectService.TryResolveDescriptorByAddress(address, out var descriptor)
            && !string.IsNullOrWhiteSpace(descriptor.HashedContentId)
            && _runtimeRegistry.TryGetOnlinePairByIdent(descriptor.HashedContentId, out var routedPair)
            && TryRouteActiveHandler(routedPair, route))
        {
            return true;
        }

        return false;
    }

    private void HandleOwnedObjectSlotChanged(OwnedObjectSlotChangedMessage msg)
    {
        if (!ActorEntityIdUtils.IsValid(msg.PreviousOwnerEntityId)
            && !ActorEntityIdUtils.IsValid(msg.CurrentOwnerEntityId))
        {
            return;
        }

        PairHandler? currentHandler = null;
        TryRouteActiveHandlerByOwnedOwner(msg.CurrentOwnerIdent, msg.CurrentOwnerEntityId, handler =>
        {
            currentHandler = handler;
            handler.RouteOwnedObjectSlotChanged(msg);
        });

        TryRouteActiveHandlerByOwnedOwner(msg.PreviousOwnerIdent, msg.PreviousOwnerEntityId, handler =>
        {
            if (currentHandler is not null && ReferenceEquals(currentHandler, handler))
            {
                return;
            }

            handler.RouteOwnedObjectSlotChanged(msg);
        });
    }

    private bool TryRouteActiveHandlerByOwnedOwner(string? ownerIdent, uint ownerEntityId, Action<PairHandler> route)
    {
        if (!string.IsNullOrWhiteSpace(ownerIdent)
            && _runtimeRegistry.TryGetOnlinePairByIdent(ownerIdent, out var pairByIdent))
        {
            return TryRouteActiveHandler(pairByIdent, route);
        }

        if (!ActorEntityIdUtils.IsValid(ownerEntityId)
            || !_actorObjectService.TryGetTrackedPlayerByOwnerEntityId(ownerEntityId, out var descriptor)
            || string.IsNullOrWhiteSpace(descriptor.HashedContentId)
            || !_runtimeRegistry.TryGetOnlinePairByIdent(descriptor.HashedContentId, out var pair))
        {
            return false;
        }

        return TryRouteActiveHandler(pair, route);
    }

    private void RouteActivePairHandlers(Action<PairHandler> route)
    {
        foreach (var pair in _runtimeRegistry.ActivePairsSnapshot)
        {
            if (!TryLeaseActiveHandler(pair, out var lease, out var handler))
            {
                continue;
            }

            using (lease)
            {
                route(handler);
            }
        }
    }

    private static bool TryLeaseActiveHandler(Pair pair, out PairRuntimeLease lease, out PairHandler handler)
    {
        if (pair.TryLeaseCachedPlayer(out lease)
            && lease.Handler is PairHandler activeHandler)
        {
            handler = activeHandler;
            return true;
        }

        lease = default;
        handler = null!;
        return false;
    }

    private static bool TryRouteActiveHandler(Pair pair, Action<PairHandler> route)
    {
        if (!TryLeaseActiveHandler(pair, out var lease, out var handler))
        {
            return false;
        }

        using (lease)
        {
            route(handler);
            return true;
        }
    }

    private static bool TryGetActiveHandlerValue<T>(Pair pair, Func<PairHandler, T> selector, out T value)
    {
        if (!TryLeaseActiveHandler(pair, out var lease, out var handler))
        {
            value = default!;
            return false;
        }

        using (lease)
        {
            value = selector(handler);
            return true;
        }
    }

    private bool CanActivateVisiblePairRuntime(string hashedContentId, nint address)
    {
        if (!_actorObjectService.TryGetVisibleActorByHash(hashedContentId, out var descriptor))
        {
            return false;
        }

        return address == nint.Zero
            || descriptor.Address == nint.Zero
            || descriptor.Address == address;
    }

    private bool ShouldActivatePairRuntime(Pair pair)
    {
        if (_actorObjectService.DrawHooksActive)
        {
            return _actorObjectService.TryGetVisibleActorByHash(pair.Ident, out var descriptor)
                   && descriptor.Address != nint.Zero
                   && _actorObjectService.HasRenderedPlayerAddress(descriptor.Address);
        }

        return _actorObjectService.TryGetTrackedActorByHashSnapshot(pair.Ident, out _)
               || _actorObjectService.TryGetVisibleActorByHash(pair.Ident, out _);
    }

    private async Task ActivatePairRuntimeAsync(Pair pair)
    {
        if (!pair.IsOnline
            || (!pair.HasCachedPlayer && !pair.HasReceivedState)
            || !await pair.EnsureCachedPlayerAsync().ConfigureAwait(false))
        {
            return;
        }

        var wasActive = _runtimeRegistry.SetRuntimeActive(pair, DateTime.UtcNow);
        if (!wasActive)
        {
            ScheduleCollectionRefreshNotifications();
        }
    }

    private void QueuePairRuntimeActivation(Pair pair)
    {
        var uid = pair.UserData.UID;
        if (_pendingFrameworkRuntimeActivationSet.TryAdd(uid, 0))
        {
            _pendingFrameworkRuntimeActivations.Enqueue(uid);
        }
    }

    private void ProcessQueuedRuntimeActivations()
    {
        for (var i = 0; i < RuntimeActivationsPerDelayedUpdate; i++)
        {
            if (!_pendingFrameworkRuntimeActivations.TryDequeue(out var uid))
            {
                return;
            }

            var pair = GetPairByUID(uid);
            if (pair is null || !ShouldActivatePairRuntime(pair))
            {
                _pendingFrameworkRuntimeActivationSet.TryRemove(uid, out _);
                continue;
            }

            StartPairRuntimeActivation(pair, uid);
        }
    }

    private void StartPairRuntimeActivation(Pair pair, string uid)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await ActivatePairRuntimeAsync(pair).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Failed activating pair runtime for {uid}", uid);
            }
            finally
            {
                _pendingFrameworkRuntimeActivationSet.TryRemove(uid, out _);
            }
        });
    }

    private void ClearQueuedRuntimeActivations()
    {
        while (_pendingFrameworkRuntimeActivations.TryDequeue(out _))
        {
        }

        _pendingFrameworkRuntimeActivationSet.Clear();
    }

    private void CleanupIdlePairRuntime()
    {
        var now = DateTime.UtcNow;
        if (now < _nextRuntimeCleanupAt)
        {
            return;
        }

        _nextRuntimeCleanupAt = now.Add(RuntimeCleanupInterval);
        _ = Task.Run(() =>
        {
            foreach (var pair in _runtimeRegistry.ActivePairsSnapshot)
            {
                ReleasePairRuntimeIfIdle(pair, now);
            }
        });
    }

    private bool ReleasePairRuntimeIfIdle(Pair pair, DateTime? nowOverride = null)
    {
        if (!pair.TryLeaseCachedPlayer(out var lease))
        {
            if (_runtimeRegistry.ClearRuntime(pair))
            {
                ScheduleCollectionRefreshNotifications();
            }
            return false;
        }

        using (lease)
        {
            var handler = lease.Handler;
            if (handler.IsVisible || handler.IsApplying || handler.IsDownloading)
            {
                return false;
            }

            var now = nowOverride ?? DateTime.UtcNow;
            var idleTimeout = ResolveRuntimeIdleTimeout(handler);
            var lastActivityAt = handler.LastApplyAttemptAt
                ?? handler.LastSuccessfulApplyAt
                ?? handler.LastDataReceivedAt;
            if (!lastActivityAt.HasValue)
            {
                if (!_runtimeRegistry.TryGetRuntimeActivatedAt(pair.UserData.UID, out var activatedAt)
                    || now - activatedAt < idleTimeout)
                {
                    return false;
                }
            }
            else if (now - lastActivityAt.Value < idleTimeout)
            {
                return false;
            }
        }

        Logger.LogTrace("Releasing idle pair runtime for {uid}", pair.UserData.UID);
        pair.ReleaseCachedPlayer();
        if (_runtimeRegistry.ClearRuntime(pair))
        {
            ScheduleCollectionRefreshNotifications();
        }
        return true;
    }

    private void TryReleasePairRuntimeByHash(string? hashedContentId)
    {
        if (string.IsNullOrWhiteSpace(hashedContentId)
            || !_runtimeRegistry.TryGetOnlinePairByIdent(hashedContentId, out var pair))
        {
            return;
        }

        ReleasePairRuntimeIfUnbound(pair);
    }

    private bool ReleasePairRuntimeIfUnbound(Pair pair)
    {
        if (!TryLeaseActiveHandler(pair, out var lease, out var handler))
        {
            if (_runtimeRegistry.ClearRuntime(pair))
            {
                ScheduleCollectionRefreshNotifications();
            }
            return false;
        }

        using (lease)
        {
            if (handler.IsVisible || handler.IsApplying || handler.IsDownloading)
            {
                return false;
            }
        }

        Logger.LogTrace("Releasing unbound pair runtime for {uid}", pair.UserData.UID);
        pair.ReleaseCachedPlayer();
        if (_runtimeRegistry.ClearRuntime(pair))
        {
            ScheduleCollectionRefreshNotifications();
        }
        return true;
    }

    private TimeSpan ResolveRuntimeIdleTimeout(IPairHandler handler)
    {
        if (!_actorObjectService.DrawHooksActive)
        {
            return RuntimeIdleTimeout;
        }

        return handler is PairHandler pairHandler
            && pairHandler.PlayerCharacter != nint.Zero
            && _actorObjectService.HasRenderedPlayerAddress(pairHandler.PlayerCharacter)
            ? RuntimeIdleTimeout
            : RuntimeUnrenderedIdleTimeout;
    }
}
