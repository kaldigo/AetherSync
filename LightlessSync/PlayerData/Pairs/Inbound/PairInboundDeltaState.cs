using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.Utils;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> immutable typed delta snapshot captured for one inbound apply pass </summary>
internal sealed class PairInboundDeltaState
{
    public Dictionary<ObjectKind, string> GlamourerData { get; } = [];
    public Dictionary<ObjectKind, string> CustomizePlusData { get; } = [];
    public Dictionary<ObjectKind, List<FileReplacementData>> FileReplacements { get; } = [];

    public bool IncludesHeelsData { get; private set; }
    public bool IncludesHonorificData { get; private set; }
    public bool IncludesMoodlesData { get; private set; }
    public bool IncludesPetNamesData { get; private set; }
    public bool IncludesManipulationData { get; private set; }

    public string HeelsData { get; private set; } = string.Empty;
    public string HonorificData { get; private set; } = string.Empty;
    public string MoodlesData { get; private set; } = string.Empty;
    public string PetNamesData { get; private set; } = string.Empty;
    public string ManipulationData { get; private set; } = string.Empty;

    public bool IsEmpty
        => GlamourerData.Count == 0
        && CustomizePlusData.Count == 0
        && FileReplacements.Count == 0
        && !IncludesHeelsData
        && !IncludesHonorificData
        && !IncludesMoodlesData
        && !IncludesPetNamesData
        && !IncludesManipulationData;

    public void SetObjectValue(PairChangeType type, ObjectKind objectKind, string data)
    {
        switch (type)
        {
            case PairChangeType.Glamourer:
                GlamourerData[objectKind] = data;
                break;
            case PairChangeType.CustomizePlus:
                CustomizePlusData[objectKind] = data;
                break;
        }
    }

    public void SetSharedValue(PairChangeType type, string data)
    {
        switch (type)
        {
            case PairChangeType.Heels:
                IncludesHeelsData = true;
                HeelsData = data;
                break;
            case PairChangeType.Honorific:
                IncludesHonorificData = true;
                HonorificData = data;
                break;
            case PairChangeType.Moodles:
                IncludesMoodlesData = true;
                MoodlesData = data;
                break;
            case PairChangeType.PetNames:
                IncludesPetNamesData = true;
                PetNamesData = data;
                break;
            case PairChangeType.Manipulation:
                IncludesManipulationData = true;
                ManipulationData = data;
                break;
        }
    }

    public void SetFileReplacements(ObjectKind objectKind, IReadOnlyCollection<FileReplacementData> replacements)
    {
        FileReplacements[objectKind] = PairLiveState.CloneFileReplacementList(replacements);
    }

    public bool TryGetObjectValue(PairChangeType type, ObjectKind objectKind, out string data)
    {
        if (type == PairChangeType.Glamourer && GlamourerData.TryGetValue(objectKind, out var glamourerData))
        {
            data = glamourerData ?? string.Empty;
            return true;
        }

        if (type == PairChangeType.CustomizePlus && CustomizePlusData.TryGetValue(objectKind, out var customizePlusData))
        {
            data = customizePlusData ?? string.Empty;
            return true;
        }

        data = string.Empty;
        return false;
    }

    public bool TryGetFileReplacements(ObjectKind objectKind, out IReadOnlyCollection<FileReplacementData> replacements)
    {
        if (FileReplacements.TryGetValue(objectKind, out var list))
        {
            replacements = list;
            return true;
        }

        replacements = Array.Empty<FileReplacementData>();
        return false;
    }

    public string GetSharedValue(PairChangeType type)
    {
        return type switch
        {
            PairChangeType.Heels => HeelsData,
            PairChangeType.Honorific => HonorificData,
            PairChangeType.Moodles => MoodlesData,
            PairChangeType.PetNames => PetNamesData,
            PairChangeType.Manipulation => ManipulationData,
            _ => string.Empty,
        };
    }

    public void ApplyTo(CharacterData target)
    {
        if (GlamourerData.Count > 0)
        {
            foreach (var (objectKind, data) in GlamourerData)
            {
                target.GlamourerData[objectKind] = data;
            }
        }

        if (CustomizePlusData.Count > 0)
        {
            foreach (var (objectKind, data) in CustomizePlusData)
            {
                target.CustomizePlusData[objectKind] = data;
            }
        }

        if (FileReplacements.Count > 0)
        {
            foreach (var (objectKind, replacements) in FileReplacements)
            {
                target.FileReplacements[objectKind] = PairLiveState.CloneFileReplacementList(replacements);
            }
        }

        if (IncludesHeelsData)
        {
            target.HeelsData = HeelsData;
        }

        if (IncludesHonorificData)
        {
            target.HonorificData = HonorificData;
        }

        if (IncludesMoodlesData)
        {
            target.MoodlesData = MoodlesData;
        }

        if (IncludesPetNamesData)
        {
            target.PetNamesData = PetNamesData;
        }

        if (IncludesManipulationData)
        {
            target.ManipulationData = ManipulationData;
        }
    }

}
