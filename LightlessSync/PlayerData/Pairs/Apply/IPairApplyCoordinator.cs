using LightlessSync.API.Data;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> coordinates apply entrypoints for pair character data </summary>
internal interface IPairApplyCoordinator
{
    void ApplyCharacterData(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization = false);
}
