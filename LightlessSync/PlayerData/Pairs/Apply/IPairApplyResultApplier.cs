using LightlessSync.API.Data;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> centralizes apply result and cached state updates </summary>
internal interface IPairApplyResultApplier
{
    void CacheApplyState(CharacterData charaData, bool consumedForceApplyMods = false, string? failureReason = null, string? failureCondition = null);
    void RestoreApplyIntent(bool consumedForceApplyMods);
    Task CommitApplySuccessAsync(Guid applicationId, CharacterData charaData, bool forceRecomputeMetrics);
}
