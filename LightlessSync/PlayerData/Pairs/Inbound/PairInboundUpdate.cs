using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.Utils;

namespace LightlessSync.PlayerData.Pairs;

public enum PairInboundUpdateType
{
    Full = 0,
    VisualBatch = 1,
    VisualSingle = 2,
    Mods = 3,
}

/// <summary> normalized inbound update envelope for pair apply routing </summary>
internal readonly record struct PairInboundUpdate(
    PairInboundUpdateType Type,
    CharacterData? CharacterData,
    PairInboundDeltaState? DeltaState,
    PairApplyIntent Intent)
{

    public static PairInboundUpdate FromFull(CharacterData characterData, PairApplyIntent intent)
        => new(PairInboundUpdateType.Full, characterData, null, intent);

    public static PairInboundUpdate FromFull(CharacterData characterData, bool forceApplyCustomization = false)
        => new(PairInboundUpdateType.Full, characterData, null, PairApplyIntent.FromForceCustomization(forceApplyCustomization));

    public bool TryGetObjectValue(PairChangeType type, LightlessSync.API.Data.Enum.ObjectKind objectKind, out string data)
    {
        if (CharacterData is not null)
        {
            return PairChangeTypeRules.TryGetObjectString(CharacterData, type, objectKind, out data);
        }

        if (DeltaState is not null)
        {
            return DeltaState.TryGetObjectValue(type, objectKind, out data);
        }

        data = string.Empty;
        return false;
    }

    public bool TryGetFileReplacements(LightlessSync.API.Data.Enum.ObjectKind objectKind, out IReadOnlyCollection<FileReplacementData> replacements)
    {
        if (CharacterData is not null)
        {
            if (CharacterData.FileReplacements.TryGetValue(objectKind, out var list))
            {
                replacements = list;
                return true;
            }

            replacements = Array.Empty<FileReplacementData>();
            return true;
        }

        if (DeltaState is not null)
        {
            return DeltaState.TryGetFileReplacements(objectKind, out replacements);
        }

        replacements = Array.Empty<FileReplacementData>();
        return false;
    }

    public string GetSharedValue(PairChangeType type)
    {
        if (CharacterData is not null)
        {
            return PairChangeTypeRules.GetSharedString(CharacterData, type);
        }

        if (DeltaState is not null)
        {
            return DeltaState.GetSharedValue(type);
        }

        return string.Empty;
    }

}
