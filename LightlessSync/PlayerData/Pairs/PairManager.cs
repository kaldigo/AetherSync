using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Plugin.Services;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Comparer;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.User;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Factories;
using LightlessSync.Services;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

public sealed class PairManager : DisposableMediatorSubscriberBase
{
    private readonly PairStore _pairStore = new();
    private readonly PairFactory _pairFactory;
    private readonly LightlessConfigService _configService;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly IContextMenu _contextMenu;
    private readonly BlacklistService? _blacklist;
    private Lazy<List<Pair>> _directPairsInternal;
    private Lazy<Dictionary<GroupFullInfoDto, List<Pair>>> _groupPairsInternal;
    private Lazy<Dictionary<Pair, List<GroupFullInfoDto>>> _pairsWithGroupsInternal;

    public PairManager(
        ILogger<PairManager> logger,
        PairFactory pairFactory,
        LightlessConfigService configService,
        ServerConfigurationManager serverConfigurationManager,
        IContextMenu contextMenu,
        LightlessMediator mediator,
        BlacklistService? blacklist = null) : base(logger, mediator)
    {
        _pairFactory = pairFactory;
        _configService = configService;
        _serverConfigurationManager = serverConfigurationManager;
        _contextMenu = contextMenu;
        _blacklist = blacklist;

        Mediator.Subscribe<DisconnectedMessage>(this, _ => ClearPairs());
        Mediator.Subscribe<CutsceneEndMessage>(this, _ => ReapplyPairData());

        _directPairsInternal = DirectPairsLazy();
        _groupPairsInternal = GroupPairsLazy();
        _pairsWithGroupsInternal = PairsWithGroupsLazy();

        _contextMenu.OnMenuOpened += DalamudContextMenuOnMenuOpened;
    }

    public List<Pair> DirectPairs => _directPairsInternal.Value;
    public Dictionary<GroupFullInfoDto, List<Pair>> GroupPairs => _groupPairsInternal.Value;
    public Dictionary<Pair, List<GroupFullInfoDto>> PairsWithGroups => _pairsWithGroupsInternal.Value;
    public IReadOnlyDictionary<GroupData, GroupFullInfoDto> Groups => _pairStore.SnapshotGroups();
    public Pair? LastAddedUser { get; private set; }

    public Pair? GetPairByUID(string uid)
    {
        if (_pairStore.TryGetPairByUid(uid, out var existingPair))
        {
            return existingPair.Value;
        }

        return null;
    }

    public IReadOnlyList<Pair> GetPairsByIdentObject(string ident)
    {
        return _pairStore.PairValues()
            .Where(pair => string.Equals(pair.Ident, ident, StringComparison.Ordinal))
            .ToList();
    }

    public IReadOnlyDictionary<UserData, Pair> GetAllPairObjects()
    {
        return _pairStore.SnapshotPairs();
    }

    public void AddGroup(GroupFullInfoDto dto)
    {
        _pairStore.UpsertGroup(dto.Group, dto);
        RecreateLazy(groupChanged: true);
    }

    public void AddGroupPair(GroupPairFullInfoDto dto)
    {
        if (IsBlacklisted(dto.User.UID))
        {
            RemovePairCompletely(dto.User.UID);
            return;
        }

        if (!_pairStore.ContainsPair(dto.User))
        {
            _pairStore.UpsertPair(dto.User, _pairFactory.Create(new UserFullPairDto(
                dto.User,
                IndividualPairStatus.None,
                [dto.Group.GID],
                dto.SelfToOtherPermissions,
                dto.OtherToSelfPermissions)));
        }
        else
        {
            _pairStore.GetPair(dto.User).UserPair.Groups.Add(dto.Group.GID);
        }

        RecreateLazy(groupChanged: true);
    }

    public void AddUserPair(UserFullPairDto dto)
    {
        if (IsBlacklisted(dto.User.UID))
        {
            RemovePairCompletely(dto.User.UID);
            return;
        }

        if (!_pairStore.ContainsPair(dto.User))
        {
            _pairStore.UpsertPair(dto.User, _pairFactory.Create(dto));
        }
        else
        {
            var pair = _pairStore.GetPair(dto.User);
            pair.UserPair.IndividualPairStatus = dto.IndividualPairStatus;
            pair.ApplyLastReceivedData();
        }

        RecreateLazy();
    }

    public void AddUserPair(UserPairDto dto, bool addToLastAddedUser = true)
    {
        if (IsBlacklisted(dto.User.UID))
        {
            RemovePairCompletely(dto.User.UID);
            return;
        }

        if (!_pairStore.ContainsPair(dto.User))
        {
            _pairStore.UpsertPair(dto.User, _pairFactory.Create(dto));
        }
        else
        {
            addToLastAddedUser = false;
        }

        var pair = _pairStore.GetPair(dto.User);
        pair.UserPair.IndividualPairStatus = dto.IndividualPairStatus;
        pair.UserPair.OwnPermissions = dto.OwnPermissions;
        pair.UserPair.OtherPermissions = dto.OtherPermissions;
        if (addToLastAddedUser)
        {
            LastAddedUser = pair;
        }

        pair.ApplyLastReceivedData();
        RecreateLazy();
    }

    public void ClearAll()
    {
        ClearPairs();
    }

    public void ClearLastAddedUser()
    {
        LastAddedUser = null;
    }

    public void ClearPairs()
    {
        Logger.LogDebug("Clearing all pairs");
        DisposePairs();
        _pairStore.ClearPairs();
        _pairStore.ClearGroups();
        LastAddedUser = null;
        RecreateLazy(groupChanged: true);
    }

    public List<Pair> GetOnlineUserPairs()
    {
        return _pairStore.PairValues().Where(p => !string.IsNullOrEmpty(p.GetPlayerNameHash()))
            .ToList();
    }

    public int GetVisibleUserCount()
    {
        return _pairStore.PairValues().Count(p => p.IsVisible);
    }

    public List<UserData> GetVisibleUsers()
    {
        return [.. _pairStore.PairEntries().Where(p => p.Value.IsVisible).Select(p => p.Key)];
    }

    public Pair? GetLastAddedUser()
    {
        return LastAddedUser;
    }

    public void MarkPairOffline(UserData user)
    {
        if (_pairStore.TryGetPair(user, out var pair))
        {
            Mediator.Publish(new ClearProfileUserDataMessage(pair.UserData));
            pair.MarkOffline();
        }

        RecreateLazy();
    }

    public void MarkPairOnline(OnlineUserIdentDto dto, bool sendNotification = true)
    {
        if (!_pairStore.ContainsPair(dto.User))
        {
            throw new InvalidOperationException("No user found for " + dto.User.UID);
        }

        Mediator.Publish(new ClearProfileUserDataMessage(dto.User));

        var pair = _pairStore.GetPair(dto.User);
        if (pair.HasCachedPlayer)
        {
            RecreateLazy();
            return;
        }

        if (sendNotification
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
            Mediator.Publish(new NotificationMessage("User online", message, NotificationType.Info, TimeSpan.FromSeconds(5)));
        }

        pair.CreateCachedPlayer(dto);
        pair.ApplyLastReceivedData(forced: true);
        RecreateLazy();
    }

    public void ReceiveCharaData(OnlineUserCharaDataDto dto)
    {
        if (!_pairStore.TryGetPair(dto.User, out var pair))
        {
            throw new InvalidOperationException("No user found for " + dto.User.UID);
        }

        Mediator.Publish(new EventMessage(new Event(pair.UserData, nameof(PairManager), EventSeverity.Informational, "Received Character Data")));
        pair.ApplyData(dto);
    }

    public void ReceiveUploadStatus(UserDto dto)
    {
        if (_pairStore.TryGetPair(dto.User, out var pair) && pair.IsVisible)
        {
            pair.SetIsUploading();
        }
    }

    public void RemoveGroup(GroupData data)
    {
        _pairStore.TryRemoveGroup(data, out _);

        foreach (var item in _pairStore.SnapshotPairEntries())
        {
            item.Value.UserPair.Groups.Remove(data.GID);
            if (!item.Value.HasAnyConnection())
            {
                item.Value.MarkOffline();
                _pairStore.TryRemovePair(item.Key, out _);
            }
        }

        RecreateLazy(groupChanged: true);
    }

    public void RemoveGroupPair(GroupPairDto dto)
    {
        if (_pairStore.TryGetPair(dto.User, out var pair))
        {
            pair.UserPair.Groups.Remove(dto.Group.GID);
            if (!pair.HasAnyConnection())
            {
                pair.MarkOffline();
                _pairStore.TryRemovePair(dto.User, out _);
            }
        }

        RecreateLazy(groupChanged: true);
    }

    public void RemoveUserPair(UserDto dto)
    {
        if (_pairStore.TryGetPair(dto.User, out var pair))
        {
            pair.UserPair.IndividualPairStatus = IndividualPairStatus.None;
            if (!pair.HasAnyConnection())
            {
                pair.MarkOffline();
                _pairStore.TryRemovePair(dto.User, out _);
            }
        }

        RecreateLazy();
    }

    public void SetGroupInfo(GroupInfoDto dto)
    {
        if (_pairStore.TryGetGroup(dto.Group, out var group))
        {
            group.Group = dto.Group;
            group.Owner = dto.Owner;
            group.GroupPermissions = dto.GroupPermissions;
            RecreateLazy(groupChanged: true);
        }
    }

    public void SetGroupPairStatusInfo(GroupPairUserInfoDto dto)
    {
        if (_pairStore.TryGetGroup(dto.Group, out var group))
        {
            group.GroupPairUserInfos[dto.UID] = dto.GroupUserInfo;
            RecreateLazy(groupChanged: true);
        }
    }

    public void SetGroupPermissions(GroupPermissionDto dto)
    {
        if (_pairStore.TryGetGroup(dto.Group, out var group))
        {
            group.GroupPermissions = dto.Permissions;
            RecreateLazy(groupChanged: true);
        }
    }

    public void SetGroupStatusInfo(GroupPairUserInfoDto dto)
    {
        if (_pairStore.TryGetGroup(dto.Group, out var group))
        {
            group.GroupUserInfo = dto.GroupUserInfo;
            RecreateLazy(groupChanged: true);
        }
    }

    public void UpdateGroupPairPermissions(GroupPairUserPermissionDto dto)
    {
        if (_pairStore.TryGetGroup(dto.Group, out var group))
        {
            group.GroupUserPermissions = dto.GroupPairPermissions;
            RecreateLazy(groupChanged: true);
        }
    }

    public void UpdateIndividualPairStatus(UserIndividualPairStatusDto dto)
    {
        if (_pairStore.TryGetPair(dto.User, out var pair))
        {
            pair.UserPair.IndividualPairStatus = dto.IndividualPairStatus;
            RecreateLazy();
        }
    }

    public void UpdatePairPermissions(UserPermissionsDto dto)
    {
        if (!_pairStore.TryGetPair(dto.User, out var pair))
        {
            throw new InvalidOperationException("No such pair for " + dto.User.UID);
        }

        if (pair.UserPair.OtherPermissions.IsPaused() != dto.Permissions.IsPaused())
        {
            Mediator.Publish(new ClearProfileUserDataMessage(dto.User));
        }

        pair.UserPair.OtherPermissions = dto.Permissions;
        Logger.LogTrace("Paused: {paused}, Anims: {anims}, Sounds: {sounds}, VFX: {vfx}",
            pair.UserPair.OtherPermissions.IsPaused(),
            pair.UserPair.OtherPermissions.IsDisableAnimations(),
            pair.UserPair.OtherPermissions.IsDisableSounds(),
            pair.UserPair.OtherPermissions.IsDisableVFX());

        if (!pair.IsPaused)
        {
            pair.ApplyLastReceivedData();
        }

        RecreateLazy();
    }

    public void UpdateSelfPairPermissions(UserPermissionsDto dto)
    {
        if (!_pairStore.TryGetPair(dto.User, out var pair))
        {
            throw new InvalidOperationException("No such pair for " + dto.User.UID);
        }

        if (pair.UserPair.OwnPermissions.IsPaused() != dto.Permissions.IsPaused())
        {
            Mediator.Publish(new ClearProfileUserDataMessage(dto.User));
        }

        pair.UserPair.OwnPermissions = dto.Permissions;
        Logger.LogTrace("Paused: {paused}, Anims: {anims}, Sounds: {sounds}, VFX: {vfx}",
            pair.UserPair.OwnPermissions.IsPaused(),
            pair.UserPair.OwnPermissions.IsDisableAnimations(),
            pair.UserPair.OwnPermissions.IsDisableSounds(),
            pair.UserPair.OwnPermissions.IsDisableVFX());

        if (!pair.IsPaused)
        {
            pair.ApplyLastReceivedData();
        }

        RecreateLazy();
    }

    public bool RemovePairCompletely(string userUid)
    {
        var removed = RemovePairCompletelyUnsafe(userUid);
        if (removed)
        {
            RecreateLazy(groupChanged: true);
        }

        return removed;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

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

        foreach (var pair in _pairStore.PairEntries().Where(p => p.Value.IsVisible))
        {
            pair.Value.AddContextMenu(args);
        }
    }

    private Lazy<List<Pair>> DirectPairsLazy()
    {
        return new Lazy<List<Pair>>(() => _pairStore.PairValues()
            .Where(k => k.IndividualPairStatus != IndividualPairStatus.None)
            .ToList());
    }

    private void DisposePairs()
    {
        Logger.LogDebug("Disposing all pairs");
        Parallel.ForEach(_pairStore.PairEntries(), item =>
        {
            item.Value.MarkOffline(wait: false);
        });
    }

    private Lazy<Dictionary<GroupFullInfoDto, List<Pair>>> GroupPairsLazy()
    {
        return new Lazy<Dictionary<GroupFullInfoDto, List<Pair>>>(() =>
        {
            var output = new Dictionary<GroupFullInfoDto, List<Pair>>();
            foreach (var group in _pairStore.GroupEntries())
            {
                output[group.Value] = _pairStore.PairValues()
                    .Where(p => p.UserPair.Groups.Exists(g => GroupDataComparer.Instance.Equals(group.Key, new GroupData(g))))
                    .ToList();
            }

            return output;
        });
    }

    private Lazy<Dictionary<Pair, List<GroupFullInfoDto>>> PairsWithGroupsLazy()
    {
        return new Lazy<Dictionary<Pair, List<GroupFullInfoDto>>>(() =>
        {
            var output = new Dictionary<Pair, List<GroupFullInfoDto>>();
            foreach (var pair in _pairStore.PairValues())
            {
                output[pair] = _pairStore.GroupEntries()
                    .Where(k => pair.UserPair.Groups.Contains(k.Key.GID, StringComparer.Ordinal))
                    .Select(k => k.Value)
                    .ToList();
            }

            return output;
        });
    }

    private void ReapplyPairData()
    {
        foreach (var pair in _pairStore.PairValues())
        {
            pair.ApplyLastReceivedData(forced: true);
        }
    }

    private void RecreateLazy(bool groupChanged = false)
    {
        _directPairsInternal = DirectPairsLazy();
        _groupPairsInternal = GroupPairsLazy();
        _pairsWithGroupsInternal = PairsWithGroupsLazy();
        Mediator.Publish(new RefreshUiMessage());
        Mediator.Publish(new PairDataChangedMessage());
        if (groupChanged)
        {
            Mediator.Publish(new GroupCollectionChangedMessage());
        }
    }

    private bool IsBlacklisted(string uid)
    {
        return _blacklist?.IsBlacklisted(uid) ?? false;
    }

    private bool RemovePairCompletelyUnsafe(string uid)
    {
        if (!_pairStore.TryGetPairByUid(uid, out var pair))
        {
            return false;
        }

        pair.Value.MarkOffline();
        _pairStore.TryRemovePair(pair.Key, out _);

        foreach (var group in _pairStore.GroupValues())
        {
            group.GroupPairUserInfos.Remove(uid);
        }

        if (string.Equals(LastAddedUser?.UserData.UID, uid, StringComparison.Ordinal))
        {
            LastAddedUser = null;
        }

        return true;
    }
}
