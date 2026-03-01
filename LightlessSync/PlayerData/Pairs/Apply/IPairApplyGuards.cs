using LightlessSync.API.Data;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> coordinates runtime apply guard decisions and deferral paths </summary>
internal interface IPairApplyGuards
{
    bool TryDeferForRuntimeState(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization, UserData user);
    void HandleInvalidHandlerApply(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization, UserData user);
    void HandleNotReadyHandlerApply(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization, UserData user);
}
