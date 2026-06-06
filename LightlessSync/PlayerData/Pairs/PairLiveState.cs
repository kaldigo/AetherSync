using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.Utils;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> stores live pair state and can apply or export pair deltas </summary>
internal sealed class PairLiveState
{
    private readonly Dictionary<ObjectKind, string> _glamourerData = [];
    private readonly Dictionary<ObjectKind, string> _customizePlusData = [];
    private readonly Dictionary<ObjectKind, List<FileReplacementData>> _fileReplacements = [];

    private string _heelsData = string.Empty;
    private string _honorificData = string.Empty;
    private string _moodlesData = string.Empty;
    private string _petNamesData = string.Empty;
    private string _manipulationData = string.Empty;

    public void ReplaceWith(CharacterData data)
    {
        ReplaceObjectStringData(_glamourerData, data.GlamourerData);
        ReplaceObjectStringData(_customizePlusData, data.CustomizePlusData);
        ReplaceFileReplacementData(_fileReplacements, data.FileReplacements);

        _heelsData = data.HeelsData;
        _honorificData = data.HonorificData;
        _moodlesData = data.MoodlesData;
        _petNamesData = data.PetNamesData;
        _manipulationData = data.ManipulationData;
    }

    public void Clear()
    {
        _glamourerData.Clear();
        _customizePlusData.Clear();
        _fileReplacements.Clear();
        _heelsData = string.Empty;
        _honorificData = string.Empty;
        _moodlesData = string.Empty;
        _petNamesData = string.Empty;
        _manipulationData = string.Empty;
    }

    public PairLiveState CreateClone()
    {
        var clone = new PairLiveState();
        foreach (var (objectKind, value) in _glamourerData)
        {
            clone._glamourerData[objectKind] = value;
        }

        foreach (var (objectKind, value) in _customizePlusData)
        {
            clone._customizePlusData[objectKind] = value;
        }

        foreach (var (objectKind, replacements) in _fileReplacements)
        {
            clone._fileReplacements[objectKind] = CloneFileReplacementList(replacements);
        }

        clone._heelsData = _heelsData;
        clone._honorificData = _honorificData;
        clone._moodlesData = _moodlesData;
        clone._petNamesData = _petNamesData;
        clone._manipulationData = _manipulationData;
        return clone;
    }

    public CharacterData CreateCharacterDataSnapshot()
    {
        return new CharacterData
        {
            GlamourerData = CloneObjectStringData(_glamourerData),
            CustomizePlusData = CloneObjectStringData(_customizePlusData),
            FileReplacements = CloneFileReplacementData(_fileReplacements),
            HeelsData = _heelsData,
            HonorificData = _honorificData,
            MoodlesData = _moodlesData,
            PetNamesData = _petNamesData,
            ManipulationData = _manipulationData,
        };
    }

    public void ApplyReseed(CharacterData data, IReadOnlyCollection<ObjectKind> refreshedKinds)
    {
        foreach (var objectKind in refreshedKinds)
        {
            ApplyObjectStringValue(
                _glamourerData,
                objectKind,
                data.GlamourerData.TryGetValue(objectKind, out var glamourerData) ? glamourerData : string.Empty);
            ApplyObjectStringValue(
                _customizePlusData,
                objectKind,
                data.CustomizePlusData.TryGetValue(objectKind, out var customizePlusData) ? customizePlusData : string.Empty);
            ApplyFileReplacementValue(
                objectKind,
                data.FileReplacements.TryGetValue(objectKind, out var replacements)
                    ? replacements
                    : Array.Empty<FileReplacementData>());

            if (objectKind != ObjectKind.Player)
            {
                continue;
            }

            _heelsData = data.HeelsData;
            _honorificData = data.HonorificData;
            _moodlesData = data.MoodlesData;
            _petNamesData = data.PetNamesData;
            _manipulationData = data.ManipulationData;
        }
    }

    public string ComputeCompatibilityDataHash()
    {
        var data = new CompatibilityHashProjection(
            _customizePlusData,
            _fileReplacements,
            _glamourerData,
            _heelsData,
            _honorificData,
            _manipulationData,
            _moodlesData,
            _petNamesData);

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(data);
        return Convert.ToHexString(SHA256.HashData(jsonBytes));
    }

    public void ApplyInboundDelta(PairInboundDeltaState deltaState)
    {
        foreach (var (objectKind, data) in deltaState.GlamourerData)
        {
            ApplyObjectStringValue(_glamourerData, objectKind, data);
        }

        foreach (var (objectKind, data) in deltaState.CustomizePlusData)
        {
            ApplyObjectStringValue(_customizePlusData, objectKind, data);
        }

        foreach (var (objectKind, replacements) in deltaState.FileReplacements)
        {
            ApplyFileReplacementValue(objectKind, replacements);
        }

        if (deltaState.IncludesHeelsData)
        {
            _heelsData = deltaState.HeelsData;
        }

        if (deltaState.IncludesHonorificData)
        {
            _honorificData = deltaState.HonorificData;
        }

        if (deltaState.IncludesMoodlesData)
        {
            _moodlesData = deltaState.MoodlesData;
        }

        if (deltaState.IncludesPetNamesData)
        {
            _petNamesData = deltaState.PetNamesData;
        }

        if (deltaState.IncludesManipulationData)
        {
            _manipulationData = deltaState.ManipulationData;
        }
    }

    public PairInboundDeltaState CreateDeltaSnapshot(IReadOnlyList<PairInboundDeltaHint> deltaHints)
    {
        var snapshot = new PairInboundDeltaState();
        if (deltaHints.Count == 0)
        {
            return snapshot;
        }

        foreach (var hint in deltaHints)
        {
            switch (hint.Type)
            {
                case PairChangeType.Glamourer:
                    snapshot.SetObjectValue(PairChangeType.Glamourer, hint.ObjectKind, GetObjectData(_glamourerData, hint.ObjectKind));
                    break;
                case PairChangeType.CustomizePlus:
                    snapshot.SetObjectValue(PairChangeType.CustomizePlus, hint.ObjectKind, GetObjectData(_customizePlusData, hint.ObjectKind));
                    break;
                case PairChangeType.Heels:
                    snapshot.SetSharedValue(PairChangeType.Heels, _heelsData);
                    break;
                case PairChangeType.Honorific:
                    snapshot.SetSharedValue(PairChangeType.Honorific, _honorificData);
                    break;
                case PairChangeType.Moodles:
                    snapshot.SetSharedValue(PairChangeType.Moodles, _moodlesData);
                    break;
                case PairChangeType.PetNames:
                    snapshot.SetSharedValue(PairChangeType.PetNames, _petNamesData);
                    break;
                case PairChangeType.Manipulation:
                    snapshot.SetSharedValue(PairChangeType.Manipulation, _manipulationData);
                    break;
                case PairChangeType.ModdedPaths:
                    snapshot.SetFileReplacements(
                        hint.ObjectKind,
                        _fileReplacements.TryGetValue(hint.ObjectKind, out var replacements)
                            ? replacements
                            : Array.Empty<FileReplacementData>());
                    break;
            }
        }

        return snapshot;
    }

    public PairChangeType ApplyVisualBatch(PairVisualDeltaDto visualData)
    {
        var entries = visualData.Entries;
        if (entries is null || entries.Count == 0)
        {
            return PairChangeType.None;
        }

        var changedTypes = PairChangeType.None;
        foreach (var entry in entries)
        {
            if (TryApplySingleVisual(entry.TargetObject, entry.Type, entry.Data, out var changed) && changed)
            {
                changedTypes |= entry.Type;
            }
        }

        return changedTypes;
    }

    public bool IsNoOpSingleVisual(PairChangeType type, string data)
    {
        return type switch
        {
            PairChangeType.Honorific => string.Equals(_honorificData, data, StringComparison.Ordinal),
            PairChangeType.Moodles => string.Equals(_moodlesData, data, StringComparison.Ordinal),
            PairChangeType.PetNames => string.Equals(_petNamesData, data, StringComparison.Ordinal),
            _ => false,
        };
    }

    public bool TryApplySingleVisual(ObjectKind objectKind, PairChangeType type, string data)
        => TryApplySingleVisual(objectKind, type, data, out _);

    public PairChangeType ApplyModBatch(PairModDeltaDto modData)
    {
        var changed = PairChangeType.None;
        foreach (var (objectKind, replacements) in modData.FileReplacements)
        {
            if (!ApplyFileReplacementValue(objectKind, replacements))
            {
                continue;
            }

            changed |= PairChangeType.ModdedPaths;
        }

        return changed;
    }

    public bool HasDifference(PairOutboundPendingUpdate update, PairLiveState baseline)
    {
        return update.Type switch
        {
            PairChangeType.Glamourer => !string.Equals(
                GetObjectData(_glamourerData, update.ObjectKind),
                GetObjectData(baseline._glamourerData, update.ObjectKind),
                StringComparison.Ordinal),
            PairChangeType.CustomizePlus => !string.Equals(
                GetObjectData(_customizePlusData, update.ObjectKind),
                GetObjectData(baseline._customizePlusData, update.ObjectKind),
                StringComparison.Ordinal),
            PairChangeType.Heels => !string.Equals(_heelsData, baseline._heelsData, StringComparison.Ordinal),
            PairChangeType.Honorific => !string.Equals(_honorificData, baseline._honorificData, StringComparison.Ordinal),
            PairChangeType.Moodles => !string.Equals(_moodlesData, baseline._moodlesData, StringComparison.Ordinal),
            PairChangeType.PetNames => !string.Equals(_petNamesData, baseline._petNamesData, StringComparison.Ordinal),
            PairChangeType.Manipulation => !string.Equals(_manipulationData, baseline._manipulationData, StringComparison.Ordinal),
            PairChangeType.ModdedPaths => !AreFileReplacementListsEqual(
                _fileReplacements.TryGetValue(update.ObjectKind, out var currentList) ? currentList : null,
                baseline._fileReplacements.TryGetValue(update.ObjectKind, out var baselineList) ? baselineList : null),
            _ => false,
        };
    }

    public PairVisualDeltaDto BuildVisualDelta(PairLiveState baseline)
    {
        var entries = new List<PairVisualDeltaEntryDto>(PairTrackedObjectKinds.All.Length * 2 + 5);
        foreach (var objectKind in PairTrackedObjectKinds.All)
        {
            var previousGlamourer = GetObjectData(baseline._glamourerData, objectKind);
            var currentGlamourer = GetObjectData(_glamourerData, objectKind);
            if (!string.Equals(previousGlamourer, currentGlamourer, StringComparison.Ordinal))
            {
                entries.Add(new PairVisualDeltaEntryDto(objectKind, PairChangeType.Glamourer, currentGlamourer));
            }

            var previousCustomizePlus = GetObjectData(baseline._customizePlusData, objectKind);
            var currentCustomizePlus = GetObjectData(_customizePlusData, objectKind);
            if (!string.Equals(previousCustomizePlus, currentCustomizePlus, StringComparison.Ordinal))
            {
                entries.Add(new PairVisualDeltaEntryDto(objectKind, PairChangeType.CustomizePlus, currentCustomizePlus));
            }
        }

        var heelsChanged = !string.Equals(baseline._heelsData, _heelsData, StringComparison.Ordinal);
        if (heelsChanged)
        {
            AddSharedEntry(entries, PairChangeType.Heels, _heelsData);
        }

        var honorificChanged = !string.Equals(baseline._honorificData, _honorificData, StringComparison.Ordinal);
        if (honorificChanged)
        {
            AddSharedEntry(entries, PairChangeType.Honorific, _honorificData);
        }

        var moodlesChanged = !string.Equals(baseline._moodlesData, _moodlesData, StringComparison.Ordinal);
        if (moodlesChanged)
        {
            AddSharedEntry(entries, PairChangeType.Moodles, _moodlesData);
        }

        var petNamesChanged = !string.Equals(baseline._petNamesData, _petNamesData, StringComparison.Ordinal);
        if (petNamesChanged)
        {
            AddSharedEntry(entries, PairChangeType.PetNames, _petNamesData);
        }

        var manipulationChanged = !string.Equals(baseline._manipulationData, _manipulationData, StringComparison.Ordinal);
        if (manipulationChanged)
        {
            AddSharedEntry(entries, PairChangeType.Manipulation, _manipulationData);
        }

        return new PairVisualDeltaDto
        {
            Entries = entries,
        };
    }

    public PairVisualDeltaDto BuildVisualDelta(IReadOnlyList<PairOutboundPendingUpdate> pendingUpdates)
    {
        var entries = new List<PairVisualDeltaEntryDto>(pendingUpdates.Count);
        var hasPlayerGlamourer = false;
        var hasPlayerCustomizePlus = false;
        var hasMinionOrMountGlamourer = false;
        var hasMinionOrMountCustomizePlus = false;
        var hasPetGlamourer = false;
        var hasPetCustomizePlus = false;
        var hasCompanionGlamourer = false;
        var hasCompanionCustomizePlus = false;
        var hasFashionAccessoryGlamourer = false;
        var hasFashionAccessoryCustomizePlus = false;
        var hasHeels = false;
        var hasHonorific = false;
        var hasMoodles = false;
        var hasPetNames = false;
        var hasManipulation = false;

        foreach (var pendingUpdate in pendingUpdates)
        {
            switch (pendingUpdate.Type)
            {
                case PairChangeType.Glamourer:
                    SetObjectKindFlag(
                        pendingUpdate.ObjectKind,
                        ref hasPlayerGlamourer,
                        ref hasMinionOrMountGlamourer,
                        ref hasPetGlamourer,
                        ref hasCompanionGlamourer,
                        ref hasFashionAccessoryGlamourer);
                    break;
                case PairChangeType.CustomizePlus:
                    SetObjectKindFlag(
                        pendingUpdate.ObjectKind,
                        ref hasPlayerCustomizePlus,
                        ref hasMinionOrMountCustomizePlus,
                        ref hasPetCustomizePlus,
                        ref hasCompanionCustomizePlus,
                        ref hasFashionAccessoryCustomizePlus);
                    break;
                case PairChangeType.Heels:
                    hasHeels = true;
                    break;
                case PairChangeType.Honorific:
                    hasHonorific = true;
                    break;
                case PairChangeType.Moodles:
                    hasMoodles = true;
                    break;
                case PairChangeType.PetNames:
                    hasPetNames = true;
                    break;
                case PairChangeType.Manipulation:
                    hasManipulation = true;
                    break;
            }
        }

        if (hasPlayerGlamourer)
        {
            entries.Add(new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.Glamourer, GetObjectData(_glamourerData, ObjectKind.Player)));
        }

        if (hasPlayerCustomizePlus)
        {
            entries.Add(new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.CustomizePlus, GetObjectData(_customizePlusData, ObjectKind.Player)));
        }

        if (hasMinionOrMountGlamourer)
        {
            entries.Add(new PairVisualDeltaEntryDto(ObjectKind.MinionOrMount, PairChangeType.Glamourer, GetObjectData(_glamourerData, ObjectKind.MinionOrMount)));
        }

        if (hasMinionOrMountCustomizePlus)
        {
            entries.Add(new PairVisualDeltaEntryDto(ObjectKind.MinionOrMount, PairChangeType.CustomizePlus, GetObjectData(_customizePlusData, ObjectKind.MinionOrMount)));
        }

        if (hasPetGlamourer)
        {
            entries.Add(new PairVisualDeltaEntryDto(ObjectKind.Pet, PairChangeType.Glamourer, GetObjectData(_glamourerData, ObjectKind.Pet)));
        }

        if (hasPetCustomizePlus)
        {
            entries.Add(new PairVisualDeltaEntryDto(ObjectKind.Pet, PairChangeType.CustomizePlus, GetObjectData(_customizePlusData, ObjectKind.Pet)));
        }

        if (hasCompanionGlamourer)
        {
            entries.Add(new PairVisualDeltaEntryDto(ObjectKind.Companion, PairChangeType.Glamourer, GetObjectData(_glamourerData, ObjectKind.Companion)));
        }

        if (hasCompanionCustomizePlus)
        {
            entries.Add(new PairVisualDeltaEntryDto(ObjectKind.Companion, PairChangeType.CustomizePlus, GetObjectData(_customizePlusData, ObjectKind.Companion)));
        }

        if (hasFashionAccessoryGlamourer)
        {
            entries.Add(new PairVisualDeltaEntryDto(ObjectKind.FashionAccessory, PairChangeType.Glamourer, GetObjectData(_glamourerData, ObjectKind.FashionAccessory)));
        }

        if (hasFashionAccessoryCustomizePlus)
        {
            entries.Add(new PairVisualDeltaEntryDto(ObjectKind.FashionAccessory, PairChangeType.CustomizePlus, GetObjectData(_customizePlusData, ObjectKind.FashionAccessory)));
        }

        if (hasHeels)
        {
            AddSharedEntry(entries, PairChangeType.Heels, _heelsData);
        }

        if (hasHonorific)
        {
            AddSharedEntry(entries, PairChangeType.Honorific, _honorificData);
        }

        if (hasMoodles)
        {
            AddSharedEntry(entries, PairChangeType.Moodles, _moodlesData);
        }

        if (hasPetNames)
        {
            AddSharedEntry(entries, PairChangeType.PetNames, _petNamesData);
        }

        if (hasManipulation)
        {
            AddSharedEntry(entries, PairChangeType.Manipulation, _manipulationData);
        }

        return new PairVisualDeltaDto
        {
            Entries = entries,
        };
    }

    public PairModDeltaDto BuildModDelta(PairLiveState baseline, IReadOnlyDictionary<ObjectKind, List<FileReplacementData>>? fileReplacementOverride = null)
    {
        var currentFileReplacements = fileReplacementOverride is null
            ? _fileReplacements
            : NormalizeFileReplacementData(fileReplacementOverride);
        var delta = new Dictionary<ObjectKind, List<FileReplacementData>>();

        foreach (var objectKind in PairTrackedObjectKinds.All)
        {
            baseline._fileReplacements.TryGetValue(objectKind, out var previousList);
            currentFileReplacements.TryGetValue(objectKind, out var currentList);
            if (AreFileReplacementListsEqual(previousList, currentList))
            {
                continue;
            }

            if (currentList is null || currentList.Count == 0)
            {
                delta[objectKind] = [];
                continue;
            }

            delta[objectKind] = CloneFileReplacementList(currentList);
        }

        return new PairModDeltaDto
        {
            FileReplacements = delta,
        };
    }

    public PairModDeltaDto BuildModDelta(IReadOnlyList<PairOutboundPendingUpdate> pendingUpdates)
    {
        var delta = new Dictionary<ObjectKind, List<FileReplacementData>>();
        var sawPlayer = false;
        var sawMinionOrMount = false;
        var sawPet = false;
        var sawCompanion = false;
        var sawFashionAccessory = false;
        foreach (var pendingUpdate in pendingUpdates)
        {
            if (pendingUpdate.Type != PairChangeType.ModdedPaths
                || !TryMarkObjectKindSeen(
                    pendingUpdate.ObjectKind,
                    ref sawPlayer,
                    ref sawMinionOrMount,
                    ref sawPet,
                    ref sawCompanion,
                    ref sawFashionAccessory))
            {
                continue;
            }

            if (!_fileReplacements.TryGetValue(pendingUpdate.ObjectKind, out var currentList) || currentList.Count == 0)
            {
                delta[pendingUpdate.ObjectKind] = [];
                continue;
            }

            delta[pendingUpdate.ObjectKind] = CloneFileReplacementList(currentList);
        }

        return new PairModDeltaDto
        {
            FileReplacements = delta,
        };
    }

    public bool TryBuildSingleVisualDelta(PairOutboundPendingUpdate pendingUpdate, out PairVisualDeltaEntryDto singleEntry)
    {
        singleEntry = default!;
        if (!pendingUpdate.Type.IsSingleVisualType())
        {
            return false;
        }

        string? data = pendingUpdate.Type switch
        {
            PairChangeType.Glamourer => GetObjectData(_glamourerData, pendingUpdate.ObjectKind),
            PairChangeType.CustomizePlus => GetObjectData(_customizePlusData, pendingUpdate.ObjectKind),
            PairChangeType.Heels => _heelsData,
            PairChangeType.Honorific => _honorificData,
            PairChangeType.Moodles => _moodlesData,
            PairChangeType.PetNames => _petNamesData,
            PairChangeType.Manipulation => _manipulationData,
            _ => null,
        };

        if (data is null)
        {
            return false;
        }

        singleEntry = new PairVisualDeltaEntryDto(pendingUpdate.ObjectKind, pendingUpdate.Type, data);
        return true;
    }

    public bool TryGetObjectValue(PairChangeType type, ObjectKind objectKind, out string data)
    {
        switch (type)
        {
            case PairChangeType.Glamourer:
                data = GetObjectData(_glamourerData, objectKind);
                return true;
            case PairChangeType.CustomizePlus:
                data = GetObjectData(_customizePlusData, objectKind);
                return true;
            default:
                data = string.Empty;
                return false;
        }
    }

    public string GetSharedValue(PairChangeType type)
    {
        return type switch
        {
            PairChangeType.Heels => _heelsData,
            PairChangeType.Honorific => _honorificData,
            PairChangeType.Moodles => _moodlesData,
            PairChangeType.PetNames => _petNamesData,
            PairChangeType.Manipulation => _manipulationData,
            _ => string.Empty,
        };
    }

    public bool TryGetFileReplacements(ObjectKind objectKind, out IReadOnlyList<FileReplacementData> replacements)
    {
        if (_fileReplacements.TryGetValue(objectKind, out var list))
        {
            replacements = list;
            return true;
        }

        replacements = Array.Empty<FileReplacementData>();
        return false;
    }

    public IReadOnlyList<ObjectKind> GetFileReplacementKinds()
    {
        return _fileReplacements.Keys.ToArray();
    }

    private bool TryApplySingleVisual(ObjectKind objectKind, PairChangeType type, string data, out bool changed)
    {
        changed = false;
        if (!type.IsSingleVisualType())
        {
            return false;
        }

        switch (type)
        {
            case PairChangeType.Glamourer:
                changed = ApplyObjectStringValue(_glamourerData, objectKind, data);
                return true;
            case PairChangeType.CustomizePlus:
                changed = ApplyObjectStringValue(_customizePlusData, objectKind, data);
                return true;
            case PairChangeType.Heels:
                changed = ApplySharedStringValue(ref _heelsData, data);
                return true;
            case PairChangeType.Honorific:
                changed = ApplySharedStringValue(ref _honorificData, data);
                return true;
            case PairChangeType.Moodles:
                changed = ApplySharedStringValue(ref _moodlesData, data);
                return true;
            case PairChangeType.PetNames:
                changed = ApplySharedStringValue(ref _petNamesData, data);
                return true;
            case PairChangeType.Manipulation:
                changed = ApplySharedStringValue(ref _manipulationData, data);
                return true;
            default:
                return false;
        }
    }

    private static void ReplaceObjectStringData(Dictionary<ObjectKind, string> target, IReadOnlyDictionary<ObjectKind, string> source)
    {
        target.Clear();
        foreach (var (objectKind, value) in source)
        {
            if (!string.IsNullOrEmpty(value))
            {
                target[objectKind] = value;
            }
        }
    }

    private static Dictionary<ObjectKind, string> CloneObjectStringData(IReadOnlyDictionary<ObjectKind, string> source)
    {
        var clone = new Dictionary<ObjectKind, string>(source.Count);
        foreach (var (objectKind, value) in source)
        {
            clone[objectKind] = value;
        }

        return clone;
    }

    private static bool ApplyObjectStringValue(Dictionary<ObjectKind, string> target, ObjectKind objectKind, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return target.Remove(objectKind);
        }

        if (target.TryGetValue(objectKind, out var currentValue)
            && string.Equals(currentValue, value, StringComparison.Ordinal))
        {
            return false;
        }

        target[objectKind] = value;
        return true;
    }

    private static bool ApplySharedStringValue(ref string target, string value)
    {
        if (string.Equals(target, value, StringComparison.Ordinal))
        {
            return false;
        }

        target = value;
        return true;
    }

    private static string GetObjectData(Dictionary<ObjectKind, string> source, ObjectKind objectKind)
    {
        return source.TryGetValue(objectKind, out var value) ? value : string.Empty;
    }

    private static void SetObjectKindFlag(
        ObjectKind objectKind,
        ref bool player,
        ref bool minionOrMount,
        ref bool pet,
        ref bool companion,
        ref bool fashionAccessory)
    {
        switch (objectKind)
        {
            case ObjectKind.Player:
                player = true;
                break;
            case ObjectKind.MinionOrMount:
                minionOrMount = true;
                break;
            case ObjectKind.Pet:
                pet = true;
                break;
            case ObjectKind.Companion:
                companion = true;
                break;
            case ObjectKind.FashionAccessory:
                fashionAccessory = true;
                break;
        }
    }

    private static bool TryMarkObjectKindSeen(
        ObjectKind objectKind,
        ref bool sawPlayer,
        ref bool sawMinionOrMount,
        ref bool sawPet,
        ref bool sawCompanion,
        ref bool sawFashionAccessory)
    {
        switch (objectKind)
        {
            case ObjectKind.Player:
                if (sawPlayer)
                {
                    return false;
                }

                sawPlayer = true;
                return true;
            case ObjectKind.MinionOrMount:
                if (sawMinionOrMount)
                {
                    return false;
                }

                sawMinionOrMount = true;
                return true;
            case ObjectKind.Pet:
                if (sawPet)
                {
                    return false;
                }

                sawPet = true;
                return true;
            case ObjectKind.Companion:
                if (sawCompanion)
                {
                    return false;
                }

                sawCompanion = true;
                return true;
            case ObjectKind.FashionAccessory:
                if (sawFashionAccessory)
                {
                    return false;
                }

                sawFashionAccessory = true;
                return true;
            default:
                return false;
        }
    }

    private static void ReplaceFileReplacementData(
        Dictionary<ObjectKind, List<FileReplacementData>> target,
        IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> source)
    {
        target.Clear();
        foreach (var (objectKind, replacements) in source)
        {
            if (replacements.Count == 0)
            {
                continue;
            }

            target[objectKind] = CloneFileReplacementList(replacements);
        }
    }

    private static Dictionary<ObjectKind, List<FileReplacementData>> CloneFileReplacementData(
        IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> source)
    {
        var clone = new Dictionary<ObjectKind, List<FileReplacementData>>(source.Count);
        foreach (var (objectKind, replacements) in source)
        {
            clone[objectKind] = CloneFileReplacementList(replacements);
        }

        return clone;
    }

    private static Dictionary<ObjectKind, List<FileReplacementData>> NormalizeFileReplacementData(
        IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> source)
    {
        var normalized = new Dictionary<ObjectKind, List<FileReplacementData>>();
        foreach (var (objectKind, replacements) in source)
        {
            if (replacements.Count == 0)
            {
                continue;
            }

            normalized[objectKind] = CloneFileReplacementList(replacements);
        }

        return normalized;
    }

    private bool ApplyFileReplacementValue(ObjectKind objectKind, IReadOnlyList<FileReplacementData> replacements)
    {
        _fileReplacements.TryGetValue(objectKind, out var currentList);
        if (replacements.Count == 0)
        {
            if (currentList is null || currentList.Count == 0)
            {
                return false;
            }

            _fileReplacements.Remove(objectKind);
            return true;
        }

        if (AreFileReplacementListsEqual(currentList, replacements))
        {
            return false;
        }

        _fileReplacements[objectKind] = CloneFileReplacementList(replacements);
        return true;
    }

    private static bool AreFileReplacementListsEqual(
        IReadOnlyList<FileReplacementData>? previousList,
        IReadOnlyList<FileReplacementData>? currentList)
    {
        var previousCount = previousList?.Count ?? 0;
        var currentCount = currentList?.Count ?? 0;
        if (previousCount == 0 && currentCount == 0)
        {
            return true;
        }

        if (previousList is null || currentList is null || previousCount != currentCount)
        {
            return false;
        }

        var comparer = LightlessSync.PlayerData.Data.FileReplacementDataComparer.Instance;
        for (var i = 0; i < previousCount; i++)
        {
            if (!comparer.Equals(previousList[i], currentList[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static void AddSharedEntry(
        ICollection<PairVisualDeltaEntryDto> entries,
        PairChangeType type,
        string data)
    {
        entries.Add(PairChangeTypeRules.CreateVisualEntry(type, ObjectKind.Player, data));
    }

    internal static List<FileReplacementData> CloneFileReplacementList(IEnumerable<FileReplacementData> replacements)
    {
        if (replacements is IReadOnlyCollection<FileReplacementData> collection)
        {
            var clone = new List<FileReplacementData>(collection.Count);
            foreach (var replacement in collection)
            {
                clone.Add(replacement.DeepClone());
            }

            return clone;
        }

        List<FileReplacementData> fallback = [];
        foreach (var replacement in replacements)
        {
            fallback.Add(replacement.DeepClone());
        }

        return fallback;
    }

    private sealed class CompatibilityHashProjection
    {
        public CompatibilityHashProjection(
            Dictionary<ObjectKind, string> customizePlusData,
            Dictionary<ObjectKind, List<FileReplacementData>> fileReplacements,
            Dictionary<ObjectKind, string> glamourerData,
            string heelsData,
            string honorificData,
            string manipulationData,
            string moodlesData,
            string petNamesData)
        {
            CustomizePlusData = customizePlusData;
            FileReplacements = fileReplacements;
            GlamourerData = glamourerData;
            HeelsData = heelsData;
            HonorificData = honorificData;
            ManipulationData = manipulationData;
            MoodlesData = moodlesData;
            PetNamesData = petNamesData;
        }

        [JsonPropertyOrder(0)]
        public Dictionary<ObjectKind, string> CustomizePlusData { get; }
        [JsonPropertyOrder(1)]
        public Dictionary<ObjectKind, List<FileReplacementData>> FileReplacements { get; }
        [JsonPropertyOrder(2)]
        public Dictionary<ObjectKind, string> GlamourerData { get; }
        [JsonPropertyOrder(3)]
        public string HeelsData { get; }
        [JsonPropertyOrder(4)]
        public string HonorificData { get; }
        [JsonPropertyOrder(5)]
        public string ManipulationData { get; }
        [JsonPropertyOrder(6)]
        public string MoodlesData { get; }
        [JsonPropertyOrder(7)]
        public string PetNamesData { get; }
    }
}
