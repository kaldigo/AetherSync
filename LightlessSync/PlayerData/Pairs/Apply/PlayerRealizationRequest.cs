using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.UtilsEnum.Enum;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> one desired player realization attempt </summary>
internal readonly record struct PlayerRealizationRequest(
    Guid ApplicationBase,
    PairApplyLane Lane,
    PairApplyIntent Intent,
    CharacterData DesiredData,
    PairModApplyState? DesiredModState,
    PairApplyChangeSet ChangeSet,
    bool ConsumedForceApplyMods)
{
    public bool TryGetObjectValue(PairChangeType type, ObjectKind objectKind, out string data)
        => PairChangeTypeRules.TryGetObjectString(DesiredData, type, objectKind, out data);

    public bool TryGetFileReplacements(ObjectKind objectKind, out IReadOnlyCollection<FileReplacementData> replacements)
    {
        if (DesiredData.FileReplacements.TryGetValue(objectKind, out var list))
        {
            replacements = list;
            return true;
        }

        replacements = Array.Empty<FileReplacementData>();
        return true;
    }

    public string GetSharedValue(PairChangeType type)
        => PairChangeTypeRules.GetSharedString(DesiredData, type);
}
