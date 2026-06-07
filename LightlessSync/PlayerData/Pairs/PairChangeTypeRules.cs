using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> shared object kind and value rules for pair change types </summary>
internal static class PairTrackedObjectKinds
{
    public static readonly ObjectKind[] All =
    [
        ObjectKind.Player,
        ObjectKind.MinionOrMount,
        ObjectKind.Pet,
        ObjectKind.Companion,
        ObjectKind.FashionAccessory,
    ];

    public static readonly ObjectKind[] PlayerOnly = [ObjectKind.Player];
}

/// <summary> resolves shared pair change type routing rules </summary>
internal static class PairChangeTypeRules
{
    private static readonly PairChangeType[] AllTypes = Enum.GetValues<PairChangeType>();

    public static PairVisualDeltaEntryDto CreateVisualEntry(PairChangeType type, ObjectKind objectKind, string data)
        => new(ResolveTargetObjectKind(type, objectKind), type, data);

    public static PairInboundDeltaHint CreateHint(PairChangeType type, ObjectKind objectKind)
        => new(ResolveTargetObjectKind(type, objectKind), type);

    public static bool IsPlayerScoped(PairChangeType type)
        => type is PairChangeType.Heels
            or PairChangeType.Honorific
            or PairChangeType.Moodles
            or PairChangeType.PetNames
            or PairChangeType.Manipulation;

    public static ObjectKind ResolveTargetObjectKind(PairChangeType type, ObjectKind objectKind)
        => IsPlayerScoped(type) ? ObjectKind.Player : objectKind;

    public static IReadOnlyList<ObjectKind> ResolveTrackedObjectKinds(PairChangeType type)
        => type switch
        {
            PairChangeType.Glamourer or PairChangeType.CustomizePlus or PairChangeType.ModdedPaths => PairTrackedObjectKinds.All,
            PairChangeType.Heels or PairChangeType.Honorific or PairChangeType.Moodles or PairChangeType.PetNames or PairChangeType.Manipulation => PairTrackedObjectKinds.PlayerOnly,
            _ => Array.Empty<ObjectKind>(),
        };

    public static IEnumerable<PairChangeType> EnumerateFlags(PairChangeType types)
    {
        foreach (var type in AllTypes)
        {
            if (type != PairChangeType.None && types.HasFlag(type))
            {
                yield return type;
            }
        }
    }

    public static bool TryMapToPlayerChanges(PairChangeType type, out PlayerChanges mappedChange)
    {
        switch (type)
        {
            case PairChangeType.Glamourer:
                mappedChange = PlayerChanges.Glamourer;
                return true;
            case PairChangeType.CustomizePlus:
                mappedChange = PlayerChanges.Customize;
                return true;
            case PairChangeType.Heels:
                mappedChange = PlayerChanges.Heels;
                return true;
            case PairChangeType.Honorific:
                mappedChange = PlayerChanges.Honorific;
                return true;
            case PairChangeType.Moodles:
                mappedChange = PlayerChanges.Moodles;
                return true;
            case PairChangeType.PetNames:
                mappedChange = PlayerChanges.PetNames;
                return true;
            case PairChangeType.Manipulation:
                mappedChange = PlayerChanges.ModManip;
                return true;
            case PairChangeType.ModdedPaths:
                mappedChange = PlayerChanges.ModFiles;
                return true;
            default:
                mappedChange = default;
                return false;
        }
    }

    public static bool TryGetObjectString(CharacterData data, PairChangeType type, ObjectKind objectKind, out string value)
    {
        switch (type)
        {
            case PairChangeType.Glamourer:
                if (data.GlamourerData.TryGetValue(objectKind, out var glamourerData))
                {
                    value = glamourerData ?? string.Empty;
                    return true;
                }

                break;
            case PairChangeType.CustomizePlus:
                if (data.CustomizePlusData.TryGetValue(objectKind, out var customizePlusData))
                {
                    value = customizePlusData ?? string.Empty;
                    return true;
                }

                break;
        }

        value = string.Empty;
        return false;
    }

    public static string GetSharedString(CharacterData data, PairChangeType type)
    {
        return type switch
        {
            PairChangeType.Heels => data.HeelsData,
            PairChangeType.Honorific => data.HonorificData,
            PairChangeType.Moodles => data.MoodlesData,
            PairChangeType.PetNames => data.PetNamesData,
            PairChangeType.Manipulation => data.ManipulationData,
            _ => string.Empty,
        };
    }
}
