using LightlessSync.API.Data;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> coordinates pair apply queue implementation </summary>
internal interface IPairApplyQueue
{
    void SignalIdleStateChanged();
    Task WaitForTaskOrIdleStateChangeAsync(Task task, CancellationToken token);
    void ApplyData(CharacterData data);
    void ApplyLastReceivedData(bool forced = false);
    void LoadCachedCharacterData(CharacterData data);
}
