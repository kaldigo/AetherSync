using LightlessSync.API.Data;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> readiness result for apply target checks </summary>
internal enum PairApplyHandlerReadyState
{
    Ready = 0,
    NotReady = 1,
    Invalid = 2,
}

/// <summary> coordinates pre dispatch apply checks </summary>
internal interface IPairApplyPreconditions
{
    bool TryPrepare(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization, out UserData user);
    PairApplyHandlerReadyState EnsureHandlerReady();
    void LogApplyCharacterDataState(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization);
}
