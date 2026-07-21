using Dalamud.Plugin.Services;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.User;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.Services.LightFinder;

public sealed class LightFinderSyncshellService : DisposableMediatorSubscriberBase
{
    private readonly ApiController             _apiController;
    private readonly IFramework                _framework;
    private readonly DalamudUtilService        _dalamudUtilService;
    private readonly ActorObjectService        _actorObjectService;
    private readonly LightFinderScannerService _scannerService;
    private readonly LightFinderService        _lightFinderService;
    private readonly LightlessConfigService    _configService;
    private readonly PairManager               _pairManager;

    private readonly ConcurrentDictionary<string, byte> _recentlyJoined = new(StringComparer.Ordinal);
    private readonly Lock _snapshotLock = new();
    private IReadOnlyList<GroupJoinDto> _nearbySyncshells = [];
    private IReadOnlyList<LightFinderSyncshellOption> _options = [new("None", null, true)];
    private IReadOnlyList<LightFinderNearbySyncshell> _snapshot = [];
    private string _loadedUid = string.Empty;
    private int _snapshotVersion;
    private int _builtSnapshotVersion = -1;
    private int _nearbyRefreshRequested;
    private int _nearbyRefreshRunning;
    private int _optionsRefreshVersion;
    private int _broadcastRefreshVersion;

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
        LightlessMediator mediator)
        : base(logger, mediator)
    {
        _apiController      = apiController;
        _framework          = framework;
        _dalamudUtilService = dalamudUtilService;
        _actorObjectService = actorObjectService;
        _scannerService     = scannerService;
        _lightFinderService = lightFinderService;
        _configService      = configService;
        _pairManager        = pairManager;

        Mediator.Subscribe<SyncshellBroadcastsUpdatedMessage>(this, _ => RequestNearbyRefresh());
        Mediator.Subscribe<BroadcastStatusChangedMessage>(this, _ => RequestNearbyRefresh());
        Mediator.Subscribe<UserLeftSyncshell>(this, message => RequestNearbyRefresh(message.gid));
        Mediator.Subscribe<UserJoinedSyncshell>(this, _ => RequestNearbyRefresh());
        Mediator.Subscribe<ActorAddressTrackedMessage>(this, _ => InvalidateSnapshot());
        Mediator.Subscribe<ActorAddressUntrackedMessage>(this, _ => InvalidateSnapshot());
        Mediator.Subscribe<ActorAddressReplacedMessage>(this, _ => InvalidateSnapshot());
        Mediator.Subscribe<PairDataChangedMessage>(this, _ => InvalidateSnapshot());
    }

    public IReadOnlyList<LightFinderSyncshellOption> Options => Volatile.Read(ref _options);

    public void Open()
    {
        string uid = _apiController.UID ?? string.Empty;
        if (!string.Equals(_loadedUid, uid, StringComparison.Ordinal))
        {
            _loadedUid = uid;
            _recentlyJoined.Clear();
        }

        Refresh();
    }

    public void Refresh()
    {
        _ = RefreshOptionsAsync();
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
        RequestBroadcastRefresh();
    }

    public IReadOnlyList<LightFinderNearbySyncshell> GetNearbySyncshells()
    {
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

    public async Task<LightFinderPendingSyncshellJoin?> PrepareJoinAsync(GroupJoinDto syncshell)
    {
        try
        {
            GroupJoinInfoDto? info = await _apiController.GroupJoinHashed(new GroupJoinHashedDto(
                syncshell.Group,
                syncshell.Password,
                syncshell.GroupUserPreferredPermissions)).ConfigureAwait(false);
            return info?.Success == true
                ? new LightFinderPendingSyncshellJoin(syncshell, info, _apiController.DefaultPermissions.DeepClone()!)
                : null;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to prepare joining Syncshell {Gid}", syncshell.Group.GID);
            return null;
        }
    }

    public async Task<bool> FinalizeJoinAsync(
        LightFinderPendingSyncshellJoin pending,
        DefaultPermissionsDto ownPermissions)
    {
        var permissions = GroupUserPreferredPermissions.NoneSet;
        permissions.SetDisableSounds(ownPermissions.DisableGroupSounds);
        permissions.SetDisableAnimations(ownPermissions.DisableGroupAnimations);
        permissions.SetDisableVFX(ownPermissions.DisableGroupVFX);

        try
        {
            bool joined = await _apiController.GroupJoinFinalize(
                new GroupJoinDto(pending.Dto.Group, pending.Dto.Password, permissions)).ConfigureAwait(false);
            if (!joined)
            {
                return false;
            }

            string gid = pending.Dto.Group.GID;
            _recentlyJoined[gid] = 0;
            Mediator.Publish(new UserJoinedSyncshell(gid));
            InvalidateSnapshot();
            return true;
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
                if (!_actorObjectService.TryGetValidatedActorByHash(broadcast.HashedCID, out ActorObjectService.ActorDescriptor actor))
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

    private async Task RefreshOptionsAsync()
    {
        int version = Interlocked.Increment(ref _optionsRefreshVersion);
        IReadOnlyList<GroupFullInfoDto> syncshells = [];
        if (_apiController.IsConnected)
        {
            try
            {
                syncshells = await _apiController.GroupsGetAll().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Failed to refresh owned Syncshells");
            }
        }

        if (version != Volatile.Read(ref _optionsRefreshVersion))
        {
            return;
        }

        string? selectedGid = _configService.Current.SelectedFinderSyncshell;
        var options = new List<LightFinderSyncshellOption>(syncshells.Count + 2)
        {
            new("None", null, true),
        };
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (GroupFullInfoDto syncshell in syncshells)
        {
            if (!string.Equals(syncshell.OwnerUID, _loadedUid, StringComparison.Ordinal) && !syncshell.GroupUserInfo.IsModerator())
            {
                continue;
            }

            options.Add(new LightFinderSyncshellOption(syncshell.GroupAliasOrGID ?? syncshell.GID, syncshell.GID, true));
            added.Add(syncshell.GID);
        }

        if (!string.IsNullOrEmpty(selectedGid) && !added.Contains(selectedGid))
        {
            GroupFullInfoDto? selected = syncshells.FirstOrDefault(group => string.Equals(group.GID, selectedGid, StringComparison.Ordinal));
            options.Add(selected is null
                ? new LightFinderSyncshellOption($"[Unavailable] {selectedGid}", selectedGid, false)
                : new LightFinderSyncshellOption(selected.GroupAliasOrGID ?? selected.GID, selected.GID, true));
        }

        Volatile.Write(ref _options, options);
    }

    private void RequestNearbyRefresh(string? changedGid = null)
    {
        if (!string.IsNullOrEmpty(changedGid))
        {
            _recentlyJoined.TryRemove(changedGid, out _);
        }

        Interlocked.Exchange(ref _nearbyRefreshRequested, 1);
        if (Interlocked.CompareExchange(ref _nearbyRefreshRunning, 1, 0) == 0)
        {
            _ = Task.Run(RefreshNearbyLoopAsync);
        }
    }

    private async Task RefreshNearbyLoopAsync()
    {
        try
        {
            while (Interlocked.Exchange(ref _nearbyRefreshRequested, 0) != 0)
            {
                await RefreshNearbyAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _nearbyRefreshRunning, 0);
            if (Volatile.Read(ref _nearbyRefreshRequested) != 0
                && Interlocked.CompareExchange(ref _nearbyRefreshRunning, 1, 0) == 0)
            {
                _ = Task.Run(RefreshNearbyLoopAsync);
            }
        }
    }

    private async Task RefreshNearbyAsync()
    {
        List<BroadcastStatusInfoDto> broadcasts = _scannerService.GetActiveSyncshellBroadcasts();
        if (broadcasts.Count == 0)
        {
            Volatile.Write(ref _nearbySyncshells, []);
            InvalidateSnapshot();
            return;
        }

        try
        {
            List<GroupJoinDto>? groups = await _apiController.GetBroadcastedGroups(broadcasts).ConfigureAwait(false);
            IReadOnlyList<GroupJoinDto> distinct = groups?.DistinctBy(group => group.Group.GID).ToList() ?? [];
            Volatile.Write(ref _nearbySyncshells, distinct);

            IReadOnlyDictionary<string, GroupFullInfoDto> memberships = _pairManager.GetCollectionView().GroupsByGid;
            foreach (string gid in _recentlyJoined.Keys)
            {
                if (memberships.ContainsKey(gid))
                {
                    _recentlyJoined.TryRemove(gid, out _);
                }
            }

            InvalidateSnapshot();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to refresh nearby Syncshells");
        }
    }

    private void RequestBroadcastRefresh()
    {
        if (!_lightFinderService.IsBroadcasting)
        {
            return;
        }

        int version = Interlocked.Increment(ref _broadcastRefreshVersion);
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            if (version == Volatile.Read(ref _broadcastRefreshVersion) && _lightFinderService.IsBroadcasting)
            {
                await _lightFinderService.RefreshBroadcastAsync(enabled: true).ConfigureAwait(false);
            }
        });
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
    bool AlreadyJoined)
{
    public string ProfileTooltip { get; } = $"Broadcast by {BroadcasterName}. Click to open the Syncshell profile.";
}

public sealed record LightFinderPendingSyncshellJoin(
    GroupJoinDto Dto,
    GroupJoinInfoDto Info,
    DefaultPermissionsDto Permissions);
