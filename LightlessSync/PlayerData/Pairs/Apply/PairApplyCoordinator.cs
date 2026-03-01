using LightlessSync.API.Data;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> thin apply coordinator backed by delegates </summary>
internal sealed class PairApplyCoordinator : IPairApplyCoordinator
{
    private readonly Action<Guid, CharacterData, bool> _applyCharacterData;

    public PairApplyCoordinator(Action<Guid, CharacterData, bool> applyCharacterData)
    {
        _applyCharacterData = applyCharacterData;
    }

    public void ApplyCharacterData(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization = false)
    {
        _applyCharacterData(applicationBase, characterData, forceApplyCustomization);
    }
}
