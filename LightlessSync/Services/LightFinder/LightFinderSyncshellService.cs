using Dalamud.Plugin.Services;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.User;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.Services.LightFinder;

public sealed class LightFinderSyncshellService : DisposableMediatorSubscriberBase
{
    private readonly record struct RefreshRequest(ApiConnectionSession? Session, int Version);

    private readonly ApiController _apiController;
    private readonly IFramework _framework;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly ActorObjectService _actorObjectService;
    private readonly LightFinderScannerService _scannerService;
    private readonly LightFinderService _lightFinderService;
    private readonly LightlessConfigService _configService;
    private readonly PairManager _pairManager;
    private readonly ServerConfigurationManager _serverManager;

    private readonly ConcurrentDictionary<string, byte> _recentlyJoined = new(StringComparer.Ordinal);
    private readonly RuntimeScopeWorkTracker _refreshWork = new();
    private readonly Lock _snapshotLock = new();
    private IReadOnlyList<GroupJoinDto> _nearbySyncshells = [];
    private IReadOnlyList<LightFinderSyncshellOption> _options = [new("None", null, true)];
    private IReadOnlyList<LightFinderNearbySyncshell> _snapshot = [];
    private string _loadedUid = string.Empty;
    private int _snapshotVersion;
    private int _builtSnapshotVersion = -1;
    private bool _nearbyRefreshRequested;
    private bool _nearbyRefreshRunning;
    private int _nearbyRefreshVersion;
    private int _optionsRefreshVersion;

    public LightFinderSyncshellService(
        ILogger<LightFinderSyncshellService> logger,
        ApiController apiController,
        IFramework framework,
        DalamudUtilService dalamudUtilService,
        ActorObjectService actorObjectService,
        LightFinderScannerService scannerService,
        LightFinderService lightFinderService,
        LightlessConfigService configService,
        PairManager pairManager,
        ServerConfigurationManager serverManager,
        LightlessMediator mediator)
        : base(logger, mediator)
    {
        _apiController = apiController;
        _framework = framework;
        _dalamudUtilService = dalamudUtilService;
        _actorObjectService = actorObjectService;
        _scannerService = scannerService;
        _lightFinderService = lightFinderService;
        _configService = configService;
        _pairManager = pairManager;
        _serverManager = serverManager;

        Mediator.Subscribe<SyncshellBroadcastsUpdatedMessage>(this, _ => RequestNearbyRefresh());
        Mediator.Subscribe<BroadcastStatusChangedMessage>(this, _ => RequestNearbyRefresh());
        Mediator.Subscribe<UserLeftSyncshell>(this, message => RequestNearbyRefresh(message.gid));
        Mediator.Subscribe<UserJoinedSyncshell>(this, _ => RequestNearbyRefresh());
        Mediator.Subscribe<ActorAddressTrackedMessage>(this, _ => InvalidateSnapshot());
        Mediator.Subscribe<ActorAddressUntrackedMessage>(this, _ => InvalidateSnapshot());
        Mediator.Subscribe<ActorAddressReplacedMessage>(this, _ => InvalidateSnapshot());
        Mediator.Subscribe<PairDataChangedMessage>(this, _ => InvalidateSnapshot());
        Mediator.Subscribe<ActiveServerChangedMessage>(this, _ => ClearServiceScopedState());
        Mediator.Subscribe<DisconnectedMessage>(this, _ => ClearNearbySyncshells());
        Mediator.Subscribe<ConnectedMessage>(this, _ => Open());
    }

    public IReadOnlyList<LightFinderSyncshellOption> Options => Volatile.Read(ref _options);

    public void Open()
    {
        lock (_snapshotLock)
        {
            if (_refreshWork.IsClosed)
                return;

            var uid = _apiController.UID;
            if (!string.Equals(Volatile.Read(ref _loadedUid), uid, StringComparison.Ordinal))
            {
                ClearServiceScopedOptions();
                Volatile.Write(ref _loadedUid, uid);
            }
        }

        Refresh();
    }

    public void Refresh()
    {
        lock (_snapshotLock)
        {
            if (_refreshWork.IsClosed)
                return;

            var request = new RefreshRequest(_apiController.ConnectionSession, Interlocked.Increment(ref _optionsRefreshVersion));
            _refreshWork.TryRun(token => RefreshOptionsAsync(request, token), out _);
        }
        RequestNearbyRefresh();
    }

    public void SetBroadcastingEnabled(bool enabled)
    {
        _configService.Current.SyncshellFinderEnabled = enabled;
        _configService.Save();
        RequestBroadcastRefresh();
    }

    public void SelectSyncshell(string? gid)
    {
        _configService.Current.SelectedFinderSyncshell = gid;
        _configService.Save();
        if (_configService.Current.SyncshellFinderEnabled)
            RequestBroadcastRefresh();
    }

    public IReadOnlyList<LightFinderNearbySyncshell> GetNearbySyncshells()
    {
        if (_refreshWork.IsClosed)
            return [];

        int version = Volatile.Read(ref _snapshotVersion);
        if (_builtSnapshotVersion == version)
        {
            return _snapshot;
        }

        if (!_framework.IsInFrameworkUpdateThread)
        {
            return Volatile.Read(ref _snapshot);
        }

        lock (_snapshotLock)
        {
            version = Volatile.Read(ref _snapshotVersion);
            if (_builtSnapshotVersion == version)
            {
                return _snapshot;
            }

            _snapshot = BuildSnapshot();
            _builtSnapshotVersion = version;
            return _snapshot;
        }
    }

    internal async Task<LightFinderPendingSyncshellJoin?> PrepareJoinAsync(GroupJoinDto syncshell)
    {
        ApiConnectionSession? session = _apiController.ConnectionSession;
        if (session is null || !IsCurrentSession(session))
            return null;

        try
        {
            GroupJoinInfoDto info = await new LightFinderApiClient(session).GroupJoinHashedAsync(
                new GroupJoinHashedDto(
                    syncshell.Group,
                    syncshell.Password,
                    syncshell.GroupUserPreferredPermissions),
                CancellationToken.None).ConfigureAwait(false);
            return info.Success && IsCurrentSession(session)
                ? new LightFinderPendingSyncshellJoin(
                    syncshell,
                    info,
                    session.Connection.DefaultPreferredPermissions.DeepClone()!,
                    session)
                : null;
        }
        catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to prepare joining Syncshell {Gid}", syncshell.Group.GID);
            return null;
        }
    }

    internal async Task<bool> FinalizeJoinAsync(
        LightFinderPendingSyncshellJoin pending,
        DefaultPermissionsDto ownPermissions,
        bool subscribeToIntonerLayout)
    {
        if (!IsCurrentSession(pending.Session))
            return false;

        var permissions = GroupUserPreferredPermissions.NoneSet;
        permissions.SetDisableSounds(ownPermissions.DisableGroupSounds);
        permissions.SetDisableAnimations(ownPermissions.DisableGroupAnimations);
        permissions.SetDisableVFX(ownPermissions.DisableGroupVFX);

        try
        {
            bool joined = await new LightFinderApiClient(pending.Session).GroupJoinFinalizeAsync(
                new GroupJoinDto(pending.Dto.Group, pending.Dto.Password, permissions)
                {
                    SubscribeToIntonerLayout = subscribeToIntonerLayout,
                },
                CancellationToken.None).ConfigureAwait(false);
            lock (_snapshotLock)
            {
                if (!joined || !IsCurrentSession(pending.Session))
                    return false;

                string gid = pending.Dto.Group.GID;
                _recentlyJoined[gid] = 0;
                Mediator.Publish(new UserJoinedSyncshell(gid));
                InvalidateSnapshot();
                return true;
            }
        }
        catch (OperationCanceledException) when (pending.Session.Lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to join Syncshell {Gid}", pending.Dto.Group.GID);
            return false;
        }
    }

    private IReadOnlyList<LightFinderNearbySyncshell> BuildSnapshot()
    {
        IReadOnlyList<GroupJoinDto> nearby = Volatile.Read(ref _nearbySyncshells);
        if (nearby.Count == 0)
        {
            return [];
        }

        bool hasLocalCid = _scannerService.TryGetLocalHashedCid(out string localCid);
        List<BroadcastStatusInfoDto> broadcasts = _scannerService.GetActiveSyncshellBroadcasts();
        var broadcastsByGid = new Dictionary<string, BroadcastStatusInfoDto>(broadcasts.Count, StringComparer.Ordinal);
        foreach (BroadcastStatusInfoDto broadcast in broadcasts)
        {
            if (!string.IsNullOrEmpty(broadcast.GID))
            {
                broadcastsByGid.TryAdd(broadcast.GID, broadcast);
            }
        }

        IReadOnlyDictionary<string, GroupFullInfoDto> memberships = _pairManager.GetCollectionView().GroupsByGid;
        var result = new List<LightFinderNearbySyncshell>(nearby.Count);
        foreach (GroupJoinDto syncshell in nearby)
        {
            string gid = syncshell.Group.GID;
            if (!broadcastsByGid.TryGetValue(gid, out BroadcastStatusInfoDto? broadcast) || broadcast is null)
            {
                continue;
            }

            bool own = hasLocalCid && string.Equals(broadcast.HashedCID, localCid, StringComparison.Ordinal);
            string broadcaster = "You";
            if (!own)
            {
                if (!_actorObjectService.TryGetTrackedActorByHash(broadcast.HashedCID, out ActorObjectService.ActorDescriptor actor))
                {
                    continue;
                }

                string? world = _dalamudUtilService.GetWorldNameFromPlayerAddress(actor.Address);
                broadcaster = string.IsNullOrEmpty(world) ? actor.Name : $"{actor.Name} ({world})";
            }

            result.Add(new LightFinderNearbySyncshell(
                syncshell,
                broadcaster,
                own,
                memberships.ContainsKey(gid) || _recentlyJoined.ContainsKey(gid)));
        }

        return result;
    }

    private async Task RefreshOptionsAsync(RefreshRequest request, CancellationToken cancellationToken)
    {
        if (request.Session is not { } session || !IsCurrentSession(session) || string.IsNullOrEmpty(session.Connection.User.UID))
        {
            lock (_snapshotLock)
            {
                if (!_refreshWork.IsClosed && request.Version == _optionsRefreshVersion)
                    Volatile.Write(ref _options, [new LightFinderSyncshellOption("None", Gid: null, Available: true)]);
            }
            return;
        }

        var expectedUid = session.Connection.User.UID;
        IReadOnlyList<GroupFullInfoDto> syncshells = [];
        try
        {
            syncshells = await session.InvokeAsync<List<GroupFullInfoDto>>(
                nameof(ApiController.GroupsGetAll), [], cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || session.Lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to refresh owned Syncshells");
        }

        string? selectedGid = _configService.Current.SelectedFinderSyncshell;
        var options = new List<LightFinderSyncshellOption>(syncshells.Count + 2)
        {
            new("None", null, true),
        };
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (GroupFullInfoDto syncshell in syncshells)
        {
            if (!CanBroadcastSyncshell(syncshell, expectedUid))
            {
                continue;
            }

            options.Add(new LightFinderSyncshellOption(syncshell.GroupAliasOrGID ?? syncshell.GID, syncshell.GID, true));
            added.Add(syncshell.GID);
        }

        if (!string.IsNullOrEmpty(selectedGid) && !added.Contains(selectedGid))
        {
            GroupFullInfoDto? selected = syncshells.FirstOrDefault(group => string.Equals(group.GID, selectedGid, StringComparison.Ordinal));
            options.Add(selected is null || !CanBroadcastSyncshell(selected, expectedUid)
                ? new LightFinderSyncshellOption($"[Unavailable] {selectedGid}", selectedGid, false)
                : new LightFinderSyncshellOption(selected.GroupAliasOrGID ?? selected.GID, selected.GID, true));
        }

        lock (_snapshotLock)
        {
            if (IsCurrentRefresh(request, _optionsRefreshVersion))
                Volatile.Write(ref _options, options);
        }
    }

    private void ClearServiceScopedOptions()
    {
        Interlocked.Increment(ref _optionsRefreshVersion);
        Volatile.Write(ref _loadedUid, string.Empty);
        _recentlyJoined.Clear();
        Volatile.Write(ref _options, [new LightFinderSyncshellOption("None", Gid: null, Available: true)]);
    }

    private void ClearServiceScopedState()
    {
        lock (_snapshotLock)
        {
            ClearServiceScopedOptions();
            ClearNearbySyncshells();
        }
    }

    private void ClearNearbySyncshells()
    {
        lock (_snapshotLock)
        {
            Interlocked.Increment(ref _nearbyRefreshVersion);
            _nearbyRefreshRequested = false;
            Volatile.Write(ref _nearbySyncshells, []);
            Volatile.Write(ref _snapshot, []);
            InvalidateSnapshot();
        }
    }

    internal static bool CanBroadcastSyncshell(GroupFullInfoDto syncshell, string uid)
        => string.Equals(syncshell.OwnerUID, uid, StringComparison.Ordinal)
            || syncshell.GroupUserInfo.IsModerator();

    private void RequestNearbyRefresh(string? changedGid = null)
    {
        lock (_snapshotLock)
        {
            if (_refreshWork.IsClosed)
                return;

            if (!string.IsNullOrEmpty(changedGid))
                _recentlyJoined.TryRemove(changedGid, out _);

            _nearbyRefreshRequested = true;
            if (_nearbyRefreshRunning)
                return;

            _nearbyRefreshRunning = true;
            _refreshWork.TryRun(RefreshNearbyLoopAsync, out _);
        }
    }

    private async Task RefreshNearbyLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                RefreshRequest request;
                lock (_snapshotLock)
                {
                    if (!_nearbyRefreshRequested || _refreshWork.IsClosed)
                        return;
                    _nearbyRefreshRequested = false;
                    request = new RefreshRequest(_apiController.ConnectionSession, _nearbyRefreshVersion);
                }
                await RefreshNearbyAsync(request, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_snapshotLock)
            {
                _nearbyRefreshRunning = false;
                if (_nearbyRefreshRequested)
                    RequestNearbyRefresh();
            }
        }
    }

    private async Task RefreshNearbyAsync(RefreshRequest request, CancellationToken cancellationToken)
    {
        if (request.Session is not { } session || !IsCurrentSession(session))
            return;

        List<BroadcastStatusInfoDto> broadcasts = _scannerService.GetActiveSyncshellBroadcasts();
        if (broadcasts.Count == 0)
        {
            lock (_snapshotLock)
            {
                if (!IsCurrentRefresh(request, _nearbyRefreshVersion))
                    return;

                Volatile.Write(ref _nearbySyncshells, []);
                Volatile.Write(ref _snapshot, []);
                InvalidateSnapshot();
            }
            return;
        }

        try
        {
            List<GroupJoinDto>? groups = await new LightFinderApiClient(session)
                .GetBroadcastedGroupsAsync(broadcasts, cancellationToken)
                .ConfigureAwait(false);

            IReadOnlyList<GroupJoinDto> distinct = groups?.DistinctBy(group => group.Group.GID).ToList() ?? [];
            lock (_snapshotLock)
            {
                if (!IsCurrentRefresh(request, _nearbyRefreshVersion))
                    return;

                Volatile.Write(ref _nearbySyncshells, distinct);

                IReadOnlyDictionary<string, GroupFullInfoDto> memberships = _pairManager.GetCollectionView().GroupsByGid;
                foreach (string gid in _recentlyJoined.Keys)
                {
                    if (memberships.ContainsKey(gid))
                        _recentlyJoined.TryRemove(gid, out _);
                }

                InvalidateSnapshot();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || session.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to refresh nearby Syncshells");
        }
    }

    private bool IsCurrentRefresh(RefreshRequest request, int version)
        => request.Version == version && request.Session is { } session && IsCurrentSession(session);

    private bool IsCurrentSession(ApiConnectionSession session)
        => !_refreshWork.IsClosed && !session.Lifetime.IsCancellationRequested
            && ReferenceEquals(session, _apiController.ConnectionSession)
            && EstateBroadcastRegistration.ServiceUrisEqual(session.ServiceUri, _serverManager.CurrentApiUrl);

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
            return;

        lock (_snapshotLock)
        {
            _ = _refreshWork.ShutdownAsync();
            ClearServiceScopedState();
        }
        _refreshWork.Dispose();
    }

    private void RequestBroadcastRefresh()
    {
        var broadcastState = _lightFinderService.State;
        if (!broadcastState.Manual.Enabled)
        {
            return;
        }

        var gid = _configService.Current.SyncshellFinderEnabled
            ? _configService.Current.SelectedFinderSyncshell
            : null;
        _lightFinderService.SetManualBroadcastDesired(LightFinderBroadcastTarget.Create(enabled: true, gid));
    }

    private void InvalidateSnapshot()
    {
        Interlocked.Increment(ref _snapshotVersion);
        Mediator.Publish(new LightfinderNearbySyncshellsChangedMessage());
    }
}

public readonly record struct LightFinderSyncshellOption(string Label, string? Gid, bool Available);

public readonly record struct LightFinderNearbySyncshell(
    GroupJoinDto Shell,
    string BroadcasterName,
    bool IsOwnBroadcast,
    bool AlreadyJoined);

internal sealed record LightFinderPendingSyncshellJoin(
    GroupJoinDto Dto,
    GroupJoinInfoDto Info,
    DefaultPermissionsDto Permissions,
    ApiConnectionSession Session);
