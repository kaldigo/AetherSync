using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.User;
using LightlessSync.WebAPI.SignalR;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.AspNetCore.SignalR.Client;

namespace LightlessSync.WebAPI;

public partial class ApiController
{
    public async Task GroupBanUser(GroupPairDto dto, string reason)
    {
        CheckConnection();
        await _lightlessHub!.InvokeAsync(nameof(GroupBanUser), dto, reason).ConfigureAwait(false);
    }

    public async Task GroupChangeGroupPermissionState(GroupPermissionDto dto)
    {
        CheckConnection();
        await _lightlessHub!.SendAsync(nameof(GroupChangeGroupPermissionState), dto).ConfigureAwait(false);
    }

    public async Task GroupChangeIndividualPermissionState(GroupPairUserPermissionDto dto)
    {
        CheckConnection();
        await SetBulkPermissions(new(new(StringComparer.Ordinal),
            new(StringComparer.Ordinal) {
                { dto.Group.GID, dto.GroupPairPermissions }
            })).ConfigureAwait(false);
    }

    public async Task GroupChangeOwnership(GroupPairDto groupPair)
    {
        CheckConnection();
        await _lightlessHub!.InvokeAsync(nameof(GroupChangeOwnership), groupPair).ConfigureAwait(false);
    }

    public async Task<bool> GroupChangePassword(GroupPasswordDto groupPassword)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<bool>(nameof(GroupChangePassword), groupPassword).ConfigureAwait(false);
    }

    public async Task GroupClear(GroupDto group)
    {
        CheckConnection();
        await _lightlessHub!.InvokeAsync(nameof(GroupClear), group).ConfigureAwait(false);
    }
    public async Task GroupClearFinder(GroupDto group)
    {
        CheckConnection();
        await _lightlessHub!.InvokeAsync(nameof(GroupClearFinder), group).ConfigureAwait(false);
    }

    public async Task<GroupJoinDto> GroupCreate(bool useRandomPassword = true)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<GroupJoinDto>(nameof(GroupCreate), useRandomPassword).ConfigureAwait(false);
    }

    internal Task<GroupJoinDto> GroupCreate(ApiConnectionSession session, bool useRandomPassword)
        => session.InvokeAsync<GroupJoinDto>(nameof(GroupCreate), [useRandomPassword], CancellationToken.None);

    public async Task<List<string>> GroupCreateTempInvite(GroupDto group, int amount)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<List<string>>(nameof(GroupCreateTempInvite), group, amount).ConfigureAwait(false);
    }

    public async Task GroupDelete(GroupDto group)
    {
        CheckConnection();
        await _lightlessHub!.InvokeAsync(nameof(GroupDelete), group).ConfigureAwait(false);
    }

    public async Task<List<BannedGroupUserDto>> GroupGetBannedUsers(GroupDto group)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<List<BannedGroupUserDto>>(nameof(GroupGetBannedUsers), group).ConfigureAwait(false);
    }

    public async Task<GroupJoinInfoDto> GroupJoin(GroupPasswordDto passwordedGroup)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<GroupJoinInfoDto>(nameof(GroupJoin), passwordedGroup).ConfigureAwait(false);
    }

    internal Task<GroupJoinInfoDto> GroupJoin(ApiConnectionSession session, GroupPasswordDto passwordedGroup)
        => session.InvokeAsync<GroupJoinInfoDto>(nameof(GroupJoin), [passwordedGroup], CancellationToken.None);

    public async Task<bool> GroupJoinFinalize(GroupJoinDto passwordedGroup)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<bool>(nameof(GroupJoinFinalize), passwordedGroup).ConfigureAwait(false);
    }

    internal Task<bool> GroupJoinFinalize(ApiConnectionSession session, GroupJoinDto passwordedGroup)
        => session.InvokeAsync<bool>(nameof(GroupJoinFinalize), [passwordedGroup], CancellationToken.None);

    public async Task<GroupJoinInfoDto> GroupJoinHashed(GroupJoinHashedDto dto)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<GroupJoinInfoDto>(nameof(GroupJoinHashed), dto).ConfigureAwait(false);
    }

    public async Task GroupLeave(GroupDto group)
    {
        CheckConnection();
        await _lightlessHub!.SendAsync(nameof(GroupLeave), group).ConfigureAwait(false);
    }

    public async Task GroupRemoveUser(GroupPairDto groupPair)
    {
        CheckConnection();
        await _lightlessHub!.InvokeAsync(nameof(GroupRemoveUser), groupPair).ConfigureAwait(false);
    }

    public async Task GroupSetUserInfo(GroupPairUserInfoDto groupPair)
    {
        CheckConnection();
        await _lightlessHub!.InvokeAsync(nameof(GroupSetUserInfo), groupPair).ConfigureAwait(false);
    }

    public async Task<int> GroupPrune(GroupDto group, int days, bool execute)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<int>(nameof(GroupPrune), group, days, execute).ConfigureAwait(false);
    }
    public async Task<GroupProfileDto> GroupGetProfile(GroupDto dto)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<GroupProfileDto>(nameof(GroupGetProfile), dto).ConfigureAwait(false);
    }

    public Task GroupSetProfile(GroupProfileDto dto)
        => GroupSetProfile(dto, CancellationToken.None);

    public async Task GroupSetProfile(GroupProfileDto dto, CancellationToken cancellationToken)
    {
        CheckConnection();
        await _lightlessHub!
            .InvokeAsync(nameof(GroupSetProfile), dto, cancellationToken)
            .ConfigureAwait(false);
    }
    public async Task<List<GroupUserDto>> GroupGetUsers(GroupDto dto)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<List<GroupUserDto>>(nameof(GroupGetUsers), dto).ConfigureAwait(false);
    }
    public async Task<List<GroupFullInfoDto>> GroupsGetAll()
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<List<GroupFullInfoDto>>(nameof(GroupsGetAll)).ConfigureAwait(false);
    }

    public async Task GroupUnbanUser(GroupPairDto groupPair)
    {
        CheckConnection();
        await _lightlessHub!.InvokeAsync(nameof(GroupUnbanUser), groupPair).ConfigureAwait(false);
    }
    public async Task<bool> SetGroupBroadcastStatus(GroupBroadcastRequestDto dto)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<bool>(nameof(SetGroupBroadcastStatus), dto).ConfigureAwait(false);
    }
    public async Task<List<GroupJoinDto>> GetBroadcastedGroups(List<BroadcastStatusInfoDto> broadcastEntries)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<List<GroupJoinDto>>(nameof(GetBroadcastedGroups), broadcastEntries)
            .ConfigureAwait(false);
    }

    public async Task<GroupPruneSettingsDto> GroupGetPruneSettings(GroupDto dto)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<GroupPruneSettingsDto>(nameof(GroupGetPruneSettings), dto)
            .ConfigureAwait(false);
    }

    public async Task GroupSetPruneSettings(GroupPruneSettingsDto dto)
    {
        CheckConnection();
        await _lightlessHub!.SendAsync(nameof(GroupSetPruneSettings), dto)
            .ConfigureAwait(false);
    }

    private void CheckConnection()
    {
        if (ServerState is not (ServerState.Connected or ServerState.Connecting or ServerState.Reconnecting)) throw new InvalidDataException("Not connected");
    }
}
