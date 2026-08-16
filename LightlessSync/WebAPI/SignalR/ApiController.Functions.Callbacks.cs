using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.API.Dto.Chat;
using LightlessSync.API.Dto.Group;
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
        DispatchPairSyncDataWork(dataDto.User.UID, "receive character data", () => _pairManager.ReceiveInboundUpdate(PairReceivedUpdate.FromFullCharacterData(dataDto)));
        return Task.CompletedTask;
    }

    public Task Client_TemporarySyncPairChanged(TemporarySyncPairDto dto)
        => QueueTemporarySyncPairChanged(origin: null, callbackScope: null, dto);

    private Task Client_TemporarySyncPairChanged(
        TransportHandle origin,
        object callbackScope,
        TemporarySyncPairDto dto)
        => QueueTemporarySyncPairChanged(origin, callbackScope, dto);

    private Task QueueTemporarySyncPairChanged(
        TransportHandle? origin,
        object? callbackScope,
        TemporarySyncPairDto dto)
    {
        if (origin is not null
            && (callbackScope is null || !IsCurrentCallbackScope(origin, callbackScope)))
            return Task.CompletedTask;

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
            if (origin is not null
                && (callbackScope is null || !IsCurrentCallbackScope(origin, callbackScope)))
                return;

            _pairManager.UpdateTemporaryPair(ReconcileTemporaryPairPermissions(dto));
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
                if (!ReferenceEquals(session, _connectionSession))
                    return;
            }

            _pairManager.ReconcileTemporaryPairs(
                pairs.Select(ReconcileTemporaryPairPermissions).ToArray());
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
        DispatchPairSyncDataWork(dataDto.User.UID, "receive visual single", () => _pairManager.ReceiveInboundUpdate(PairReceivedUpdate.FromVisualSingle(dataDto)));
        return Task.CompletedTask;
    }

    public Task Client_PairReceiveVisualDelta(PairInboundDto<PairVisualDeltaDto> dataDto)
    {
        Logger.LogTrace("Client_PairReceiveVisualDelta: {user}, types={types}", dataDto.User, dataDto.Payload.Types);
        DispatchPairSyncDataWork(dataDto.User.UID, "receive visual delta", () => _pairManager.ReceiveInboundUpdate(PairReceivedUpdate.FromVisualBatch(dataDto)));
        return Task.CompletedTask;
    }

    public Task Client_PairReceiveModDelta(OnlineUserModDataDto dataDto)
    {
        Logger.LogTrace("Client_PairReceiveModDelta: {user}", dataDto.User);
        DispatchPairSyncDataWork(dataDto.User.UID, "receive mod delta", () => _pairManager.ReceiveInboundUpdate(PairReceivedUpdate.FromMod(dataDto)));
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
        });
        return Task.CompletedTask;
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

    public void OnDownloadReady(Action<Guid> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_DownloadReady), act);
    }

    public void OnGroupChangePermissions(Action<GroupPermissionDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_GroupChangePermissions), act);
    }

    public void OnGroupChangeUserPairPermissions(Action<GroupPairUserPermissionDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_GroupChangeUserPairPermissions), act);
    }

    public void OnGroupDelete(Action<GroupDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_GroupDelete), act);
    }

    public void OnGroupPairChangeUserInfo(Action<GroupPairUserInfoDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_GroupPairChangeUserInfo), act);
    }

    public void OnGroupPairJoined(Action<GroupPairFullInfoDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_GroupPairJoined), act);
    }

    public void OnGroupPairLeft(Action<GroupPairDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_GroupPairLeft), act);
    }

    public void OnGroupSendFullInfo(Action<GroupFullInfoDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_GroupSendFullInfo), act);
    }

    public void OnGroupSendInfo(Action<GroupInfoDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_GroupSendInfo), act);
    }


    public void OnGroupUpdateProfile(Action<GroupProfileDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_GroupSendProfile), act);
    }

    public void OnReceiveServerMessage(Action<MessageSeverity, string> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_ReceiveServerMessage), act);
    }

    public void OnReceiveBroadcastPairRequest(Action<UserPairNotificationDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_ReceiveBroadcastPairRequest), act);
    }

    public void OnUpdateSystemInfo(Action<SystemInfoDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_UpdateSystemInfo), act);
    }

    public void OnUpdateUserIndividualPairStatusDto(Action<UserIndividualPairStatusDto> action)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_UpdateUserIndividualPairStatusDto), action);
    }

    public void OnUserAddClientPair(Action<UserPairDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_UserAddClientPair), act);
    }

    public void OnTemporarySyncPairChanged(Action<TemporarySyncPairDto> act)
    {
        if (_initialized) return;
        CheckConnection();
        _lightlessHub!.On(nameof(Client_TemporarySyncPairChanged), act);
    }

    public void OnUserDefaultPermissionUpdate(Action<DefaultPermissionsDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_UserUpdateDefaultPermissions), act);
    }

    public void OnUserReceiveCharacterData(Action<OnlineUserCharaDataDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_UserReceiveCharacterData), act);
    }

    public void OnPairReceiveVisualSingle(Action<PairInboundDto<PairVisualDeltaDto>> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_PairReceiveVisualSingle), act);
    }

    public void OnPairReceiveVisualDelta(Action<PairInboundDto<PairVisualDeltaDto>> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_PairReceiveVisualDelta), act);
    }

    public void OnPairReceiveModDelta(Action<OnlineUserModDataDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_PairReceiveModDelta), act);
    }

    public void OnUserReceiveUploadStatus(Action<UserDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_UserReceiveUploadStatus), act);
    }

    public void OnUserRemoveClientPair(Action<UserDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_UserRemoveClientPair), act);
    }

    public void OnUserSendOffline(Action<UserDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_UserSendOffline), act);
    }

    public void OnUserSendOnline(Action<OnlineUserIdentDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_UserSendOnline), act);
    }

    public void OnUserUpdateDecoration(Action<UserDecorationDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_UserUpdateDecoration), act);
    }

    public void OnUserUpdateOtherPairPermissions(Action<UserPermissionsDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_UserUpdateOtherPairPermissions), act);
    }

    public void OnUserUpdateProfile(Action<UserDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_UserUpdateProfile), act);
    }

    public void OnUserUpdateSelfPairPermissions(Action<UserPermissionsDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_UserUpdateSelfPairPermissions), act);
    }

    public void OnGposeLobbyJoin(Action<UserData> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_GposeLobbyJoin), act);
    }

    public void OnGposeLobbyLeave(Action<UserData> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_GposeLobbyLeave), act);
    }

    public void OnGposeLobbyPushCharacterData(Action<CharaDataDownloadDto> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_GposeLobbyPushCharacterData), act);
    }

    public void OnGposeLobbyPushPoseData(Action<UserData, PoseData> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_GposeLobbyPushPoseData), act);
    }

    public void OnGposeLobbyPushWorldData(Action<UserData, WorldData> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_GposeLobbyPushWorldData), act);
    }

    public void OnReceiveLocation(Action<LocationDto, DateTimeOffset> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_SendLocationToClient), act);
    }

    public void OnApplyMoodles(Action<UserData, string> act)
    {
        if (_initialized) return;
        _lightlessHub!.On(nameof(Client_ApplyMoodles), act);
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
