using LightlessSync.API.Data;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> owns outbound upload and distribution execution state </summary>
internal interface IPairOutboundDistributionCoordinator
{
    int PendingUserCount { get; }

    void QueueUsers(IEnumerable<UserData> users);

    void HoldUsersForFullSync(IEnumerable<UserData> users);

    int QueueHeldUsersForFullSync(IEnumerable<UserData> users);

    void ClearPendingUsers();

    void PushCharacterData(bool forced = false);
}
