using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.API.Dto.Chat;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.Dto.User;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace LightlessSync.WebAPI;

public partial class ApiController
{
    public Task Client_IntonerLayoutCatalogChanged()
    {
        _intonerLayoutCatalog.RecordInvalidation();
        return Task.CompletedTask;
    }

    public Task Client_IntonerLayoutCatalogEntriesChanged(List<IntonerLayoutActivationKeyDto> keys)
    {
        _intonerLayoutCatalog.RecordInvalidation(keys);
        return Task.CompletedTask;
    }

    public Task Client_DownloadReady(Guid requestId)
    {
        Logger.LogDebug("Server sent {requestId} ready", requestId);
        Mediator.Publish(new DownloadReadyMessage(requestId));
        return Task.CompletedTask;
    }

    public Task Client_GroupChangePermissions(GroupPermissionDto groupPermission)
    {
        Logger.LogTrace("Client_GroupChangePermissions: {perm}", groupPermission);
        DispatchGroupInboundWork(groupPermission.Group.GID, "group permissions", () => _pairManager.SetGroupPermissions(groupPermission));
        return Task.CompletedTask;
    }

    public Task Client_GroupChangeUserPairPermissions(GroupPairUserPermissionDto dto)
    {
        Logger.LogDebug("Client_GroupChangeUserPairPermissions: {dto}", dto);
        DispatchGroupInboundWork(dto.Group.GID, "group pair permissions", () => _pairManager.UpdateGroupPairPermissions(dto));
        return Task.CompletedTask;
    }

    public Task Client_GroupDelete(GroupDto groupDto)
    {
        Logger.LogTrace("Client_GroupDelete: {dto}", groupDto);
        DispatchGroupInboundWork(groupDto.Group.GID, "group delete", sequence =>
        {
            RecordGroupDeleteBarrier(groupDto.Group.GID, sequence);
            _pairManager.RemoveGroup(groupDto.Group);
        });
        return Task.CompletedTask;
    }

    public Task Client_GroupPairChangeUserInfo(GroupPairUserInfoDto userInfo)
    {
        Logger.LogTrace("Client_GroupPairChangeUserInfo: {dto}", userInfo);
        DispatchGroupInboundWork(userInfo.Group.GID, "group pair user info", () =>
        {
            if (string.Equals(userInfo.UID, UID, StringComparison.Ordinal))
            {
                _pairManager.SetGroupStatusInfo(userInfo);
            }
            else
            {
                _pairManager.SetGroupPairStatusInfo(userInfo);
            }
        });
        return Task.CompletedTask;
    }

    public Task Client_GroupPairJoined(GroupPairFullInfoDto groupPairInfoDto)
    {
        Logger.LogTrace("Client_GroupPairJoined: {dto}", groupPairInfoDto);
        DispatchPairInboundWork(groupPairInfoDto.User.UID, "group pair joined", sequence =>
        {
            if (ShouldSkipStaleGroupMembershipWork(groupPairInfoDto.Group.GID, sequence))
            {
                return;
            }

            _pairManager.AddGroupPair(groupPairInfoDto);
        });
        return Task.CompletedTask;
    }

    public Task Client_GroupPairLeft(GroupPairDto groupPairDto)
    {
        Logger.LogTrace("Client_GroupPairLeft: {dto}", groupPairDto);
        DispatchPairInboundWork(groupPairDto.User.UID, "group pair left", sequence =>
        {
            if (ShouldSkipStaleGroupMembershipWork(groupPairDto.Group.GID, sequence))
            {
                return;
            }

            _pairManager.RemoveGroupPair(groupPairDto);
        });
        return Task.CompletedTask;
    }

    public Task Client_GroupSendFullInfo(GroupFullInfoDto groupInfo)
    {
        Logger.LogTrace("Client_GroupSendFullInfo: {dto}", groupInfo);
        DispatchGroupInboundWork(groupInfo.Group.GID, "group full info", () => _pairManager.AddGroup(groupInfo));
        return Task.CompletedTask;
    }

    public Task Client_GroupSendInfo(GroupInfoDto groupInfo)
    {
        Logger.LogTrace("Client_GroupSendInfo: {dto}", groupInfo);
        DispatchGroupInboundWork(groupInfo.Group.GID, "group info", () => _pairManager.SetGroupInfo(groupInfo));
        return Task.CompletedTask;
    }

    public Task Client_ReceiveServerMessage(MessageSeverity messageSeverity, string message)
    {
        Logger.LogInformation("Server Message Received: [{severity}] {msg}", messageSeverity, message);

        ExecuteSafely(() =>
        {
            switch (messageSeverity)
            {
                case MessageSeverity.Error:
                    Mediator.Publish(new NotificationMessage("Error from " + _serverManager.CurrentServer!.ServerName, message, NotificationType.Error, TimeSpan.FromSeconds(7.5)));
                    break;

                case MessageSeverity.Warning:
                    Mediator.Publish(new NotificationMessage("Warning from " + _serverManager.CurrentServer!.ServerName, message, NotificationType.Warning, TimeSpan.FromSeconds(7.5)));
                    break;

                case MessageSeverity.Information:
                    if (_doNotNotifyOnNextInfo)
                    {
                        _doNotNotifyOnNextInfo = false;
                        return;
                    }
                    Mediator.Publish(new NotificationMessage("Info from " + _serverManager.CurrentServer!.ServerName, message, NotificationType.Info, TimeSpan.FromSeconds(5)));
                    break;
            }
        });

        return Task.CompletedTask;
    }

    public Task Client_ReceiveBroadcastPairRequest(UserPairNotificationDto dto)
    {
        Logger.LogDebug("Client_ReceiveBroadcastPairRequest: {dto}", dto);

        if (dto is null)
        {
            return Task.CompletedTask;
        }

        ExecuteSafely(() =>
        {
            Mediator.Publish(new PairRequestReceivedMessage(dto.myHashedCid, dto.message ?? string.Empty));
        });

        return Task.CompletedTask;
    }

    public Task Client_UpdateSystemInfo(SystemInfoDto systemInfo)
    {
        SystemInfoDto = systemInfo;
        //Mediator.Publish(new UpdateSystemInfoMessage(systemInfo));
        return Task.CompletedTask;
    }

    public Task Client_ChatReceive(ChatMessageDto message)
    {
        Logger.LogTrace("Client_ChatReceive: {@channel}", message.Channel);
        ExecuteSafely(() => ChatMessageReceived?.Invoke(message));
        return Task.CompletedTask;
    }

    public Task Client_UpdateUserIndividualPairStatusDto(UserIndividualPairStatusDto dto)
    {
        Logger.LogDebug("Client_UpdateUserIndividualPairStatusDto: {dto}", dto);
        DispatchPairInboundWork(dto.User.UID, "individual pair status", () => _pairManager.UpdateIndividualPairStatus(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserAddClientPair(UserPairDto dto)
    {
        Logger.LogDebug("Client_UserAddClientPair: {dto}", dto);
        DispatchPairInboundWork(dto.User.UID, "add user pair", sequence => _pairManager.AddUserPair(dto, addToLastAddedUser: true, inboundSequence: sequence));
        return Task.CompletedTask;
    }

    public Task Client_UserReceiveCharacterData(OnlineUserCharaDataDto dataDto)
    {
        Logger.LogTrace("Client_UserReceiveCharacterData: {user}", dataDto.User);
        DispatchPairSyncDataWork(dataDto.User.UID, "receive character data",
            () => _pairManager.ReceiveFullCharacterData(dataDto));
        return Task.CompletedTask;
    }

    public Task Client_TemporarySyncPairChanged(TemporarySyncPairDto dto)
    {
        return QueueTemporarySyncPairChanged(dto);
    }

    private Task QueueTemporarySyncPairChanged(TemporarySyncPairDto dto)
    {
        if (dto.Sources == TemporarySyncSource.None)
        {
            Logger.LogWarning(
                "Temporary sync pair {uid} lost all sources: {reason}",
                dto.User.User.UID,
                dto.ChangeReason);
        }
        else
        {
            Logger.LogDebug(
                "Temporary sync pair {uid} changed to {sources}: {reason}",
                dto.User.User.UID,
                dto.Sources,
                dto.ChangeReason);
        }

        DispatchPairInboundWork(dto.User.User.UID, "temporary pair changed", () =>
        {
            var reconciled = ReconcileTemporaryPairPermissions(dto);
            _pairManager.UpdateTemporaryPair(reconciled);
            ObserveCommittedOwnPauseState(reconciled.User.User.UID);
        });
        return Task.CompletedTask;
    }

    internal void ReconcileTemporarySyncPairs(
        ApiConnectionSession session,
        IReadOnlyList<TemporarySyncPairDto> pairs)
    {
        ArgumentNullException.ThrowIfNull(pairs);

        _inboundExecutionLock.EnterWriteLock();
        try
        {
            lock (_connectionLock)
            {
                if (!ReferenceEquals(session, ConnectionSession))
                    return;
            }

            var reconciledPairs = pairs.Select(ReconcileTemporaryPairPermissions).ToArray();
            _pairManager.ReconcileTemporaryPairs(reconciledPairs);
            foreach (var pair in reconciledPairs)
            {
                ObserveCommittedOwnPauseState(pair.User.User.UID);
            }
        }
        finally
        {
            _inboundExecutionLock.ExitWriteLock();
        }
    }

    private TemporarySyncPairDto ReconcileTemporaryPairPermissions(TemporarySyncPairDto dto)
    {
        var pair = _pairManager.GetPairByUID(dto.User.User.UID);
        if (pair is null || pair.HasPersistentConnection)
        {
            return dto;
        }

        UserPermissions permissions = _pauseService.ReconcileSelfPermissionUpdate(
            dto.User.User.UID,
            dto.OwnPermissions,
            pair.UserPair.OwnPermissions);
        return permissions == dto.OwnPermissions
            ? dto
            : dto with { OwnPermissions = permissions };
    }

    public Task Client_PairReceiveVisualSingle(PairInboundDto<PairVisualDeltaDto> dataDto)
    {
        Logger.LogTrace("Client_PairReceiveVisualSingle: {user}, types={types}",
            dataDto.User,
            dataDto.Payload.Types);
        DispatchPairSyncDataWork(dataDto.User.UID, "receive visual single", () => _pairManager.ReceiveVisualUpdate(dataDto));
        return Task.CompletedTask;
    }

    public Task Client_PairReceiveVisualDelta(PairInboundDto<PairVisualDeltaDto> dataDto)
    {
        Logger.LogTrace("Client_PairReceiveVisualDelta: {user}, types={types}", dataDto.User, dataDto.Payload.Types);
        DispatchPairSyncDataWork(dataDto.User.UID, "receive visual delta", () => _pairManager.ReceiveVisualUpdate(dataDto));
        return Task.CompletedTask;
    }

    public Task Client_PairReceiveModDelta(OnlineUserModDataDto dataDto)
    {
        Logger.LogTrace("Client_PairReceiveModDelta: {user}", dataDto.User);
        DispatchPairSyncDataWork(dataDto.User.UID, "receive mod delta", () => _pairManager.ReceiveModDelta(dataDto));
        return Task.CompletedTask;
    }

    public Task Client_UserReceiveUploadStatus(UserDto dto)
    {
        Logger.LogTrace("Client_UserReceiveUploadStatus: {dto}", dto);
        DispatchPairInboundWork(dto.User.UID, "receive upload status", () => _pairManager.ReceiveUploadStatus(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserRemoveClientPair(UserDto dto)
    {
        Logger.LogDebug("Client_UserRemoveClientPair: {dto}", dto);
        DispatchPairInboundWork(dto.User.UID, "remove user pair", () => _pairManager.RemoveUserPair(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserSendOffline(UserDto dto)
    {
        Logger.LogDebug("Client_UserSendOffline: {dto}", dto);
        DispatchPairInboundWork(dto.User.UID, "user offline", () => _pairManager.MarkPairOffline(dto.User));
        return Task.CompletedTask;
    }

    public Task Client_UserSendOnline(OnlineUserIdentDto dto)
    {
        Logger.LogDebug("Client_UserSendOnline: {dto}", dto);
        DispatchPairInboundWork(dto.User.UID, "user online", () => _pairManager.MarkPairOnline(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateDecoration(UserDecorationDto dto)
    {
        Logger.LogDebug("Client_UserUpdateDecoration: {dto}", dto);

        if (string.Equals(dto.User.UID, UID, StringComparison.Ordinal))
        {
            if (_connectionDto != null)
            {
                _connectionDto = _connectionDto with
                {
                    User = dto.User,
                    IsAdmin = dto.User.IsAdmin,
                    IsModerator = dto.User.IsModerator,
                    HasVanity = dto.User.HasVanity,
                    TextColorHex = dto.User.TextColorHex,
                    TextGlowColorHex = dto.User.TextGlowColorHex,
                };
            }

            ExecuteSafely(() => Mediator.Publish(new UserDecorationUpdatedMessage(dto.User)));
            return Task.CompletedTask;
        }

        DispatchPairInboundWork(dto.User.UID, "user decoration", () =>
        {
            _pairManager.UpdatePairDecoration(dto);
            ExecuteSafely(() => Mediator.Publish(new UserDecorationUpdatedMessage(dto.User)));
        });
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateDefaultPermissions(DefaultPermissionsDto dto)
    {
        Logger.LogDebug("Client_UserUpdateDefaultPermissions: {dto}", dto);
        _connectionDto!.DefaultPreferredPermissions = dto;
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateOtherPairPermissions(UserPermissionsDto dto)
    {
        Logger.LogDebug("Client_UserUpdateOtherPairPermissions: {dto}", dto);
        DispatchPairInboundWork(dto.User.UID, "other pair permissions", () => _pairManager.UpdatePairPermissions(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateProfile(UserDto dto)
    {
        Logger.LogDebug("Client_UserUpdateProfile: {dto}", dto);
        ExecuteSafely(() => Mediator.Publish(new ClearProfileUserDataMessage(dto.User)));
        return Task.CompletedTask;
    }

    public Task Client_GroupSendProfile(GroupProfileDto groupInfo)
    {
        Logger.LogDebug("Client_GroupSendProfile: {dto}", groupInfo);
        ExecuteSafely(() => Mediator.Publish(new ClearProfileGroupDataMessage(groupInfo.Group)));
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateSelfPairPermissions(UserPermissionsDto dto)
    {
        Logger.LogDebug("Client_UserUpdateSelfPairPermissions: {dto}", dto);
        DispatchPairInboundWork(dto.User.UID, "self pair permissions", () =>
        {
            var pair = _pairManager.GetPairByUID(dto.User.UID);
            if (pair is null)
            {
                return;
            }

            var permissions = _pauseService.ReconcileSelfPermissionUpdate(dto.User.UID, dto.Permissions, pair.UserPair.OwnPermissions);
            if (permissions != dto.Permissions)
                dto = dto with { Permissions = permissions };

            _pairManager.UpdateSelfPairPermissions(dto);
            ObserveCommittedOwnPauseState(dto.User.UID);
        });
        return Task.CompletedTask;
    }

    private void ObserveCommittedOwnPauseState(string uid)
    {
        var pair = _pairManager.GetPairByUID(uid);
        if (pair is not null)
        {
            _pauseService.ObserveConfirmedOwnPauseState(uid, pair.UserPair.OwnPermissions.IsPaused());
        }
    }

    public Task Client_GposeLobbyJoin(UserData userData)
    {
        Logger.LogDebug("Client_GposeLobbyJoin: {dto}", userData);
        ExecuteSafely(() => Mediator.Publish(new GposeLobbyUserJoin(userData)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyLeave(UserData userData)
    {
        Logger.LogDebug("Client_GposeLobbyLeave: {dto}", userData);
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyUserLeave(userData)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyPushCharacterData(CharaDataDownloadDto charaDownloadDto)
    {
        Logger.LogDebug("Client_GposeLobbyPushCharacterData: {dto}", charaDownloadDto.Uploader);
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyReceiveCharaData(charaDownloadDto)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyPushPoseData(UserData userData, PoseData poseData)
    {
        Logger.LogDebug("Client_GposeLobbyPushPoseData: {dto}", userData);
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyReceivePoseData(userData, poseData)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyPushWorldData(UserData userData, WorldData worldData)
    {
        //Logger.LogDebug("Client_GposeLobbyPushWorldData: {dto}", userData);
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyReceiveWorldData(userData, worldData)));
        return Task.CompletedTask;
    }

    public Task Client_SendLocationToClient(LocationDto locationDto, DateTimeOffset expireAt)
    {
        Logger.LogDebug($"{nameof(Client_SendLocationToClient)}: {locationDto.User} {expireAt}");
        ExecuteSafely(() => Mediator.Publish(new LocationSharingMessage(locationDto.User, locationDto.Location, expireAt)));
        return Task.CompletedTask;
    }

    public Task Client_ApplyMoodles(UserData source, string data)
    {
        Logger.LogDebug($"{nameof(Client_ApplyMoodles)}: {source.AliasOrUID} {data}");
        ExecuteSafely(() => Mediator.Publish(new ApplyMoodlesMessage(source, data)));
        return Task.CompletedTask;
    }

    private void ExecuteSafely(Action act)
    {
        try
        {
            act();
        }
        catch (Exception ex)
        {
            Logger.LogCritical(ex, "Error on executing safely");
        }
    }
}
