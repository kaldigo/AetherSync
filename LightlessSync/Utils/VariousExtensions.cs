using Dalamud.Game.ClientState.Objects.Types;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Pairs;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace LightlessSync.Utils;

public static class VariousExtensions
{
    public static string ToByteString(this int bytes, bool addSuffix = true)
    {
        string[] suffix = ["B", "KiB", "MiB", "GiB", "TiB"];
        int i;
        double dblSByte = bytes;
        for (i = 0; i < suffix.Length && bytes >= 1024; i++, bytes /= 1024)
        {
            dblSByte = bytes / 1024.0;
        }

        return addSuffix ? $"{dblSByte:0.00} {suffix[i]}" : $"{dblSByte:0.00}";
    }

    public static string ToByteString(this long bytes, bool addSuffix = true)
    {
        string[] suffix = ["B", "KiB", "MiB", "GiB", "TiB"];
        int i;
        double dblSByte = bytes;
        for (i = 0; i < suffix.Length && bytes >= 1024; i++, bytes /= 1024)
        {
            dblSByte = bytes / 1024.0;
        }

        return addSuffix ? $"{dblSByte:0.00} {suffix[i]}" : $"{dblSByte:0.00}";
    }

    public static void CancelDispose(this CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
            cts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // swallow it
        }
    }

    public static CancellationTokenSource CancelRecreate(this CancellationTokenSource? cts)
    {
        cts?.CancelDispose();
        return new CancellationTokenSource();
    }

    internal static PairApplyChangeSet CheckUpdatedData(this CharacterData newData, Guid applicationBase,
        CharacterData? oldData, ILogger logger, IPairPerformanceSubject cachedPlayer, bool forceApplyCustomization, bool forceApplyMods)
    {
        oldData ??= new();
        var updatedData = new PairApplyObjectChangeMap();
        var changeKinds = PairApplyChangeKinds.None;

        foreach (ObjectKind objectKind in Enum.GetValues<ObjectKind>())
        {
            oldData.FileReplacements.TryGetValue(objectKind, out var existingFileReplacements);
            newData.FileReplacements.TryGetValue(objectKind, out var newFileReplacements);
            oldData.GlamourerData.TryGetValue(objectKind, out var existingGlamourerData);
            newData.GlamourerData.TryGetValue(objectKind, out var newGlamourerData);

            bool hasNewButNotOldFileReplacements = newFileReplacements != null && existingFileReplacements == null;
            bool hasOldButNotNewFileReplacements = existingFileReplacements != null && newFileReplacements == null;

            bool hasNewButNotOldGlamourerData = newGlamourerData != null && existingGlamourerData == null;
            bool hasOldButNotNewGlamourerData = existingGlamourerData != null && newGlamourerData == null;

            bool hasNewAndOldFileReplacements = newFileReplacements != null && existingFileReplacements != null;
            bool hasNewAndOldGlamourerData = newGlamourerData != null && existingGlamourerData != null;

            if (hasNewButNotOldFileReplacements || hasOldButNotNewFileReplacements)
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (File replacement presence changed: NewButNotOldFiles:{hasNewButNotOldFileReplacements}," +
                    " OldButNotNewFiles:{hasOldButNotNewFileReplacements}) => {change}",
                    applicationBase,
                    cachedPlayer, objectKind, hasNewButNotOldFileReplacements, hasOldButNotNewFileReplacements, PlayerChanges.ModFiles);
                updatedData.Add(objectKind, PlayerChanges.ModFiles);
                PairApplyChangeSet.AccumulateChangeKinds(ref changeKinds, PlayerChanges.ModFiles);
            }

            if (hasNewAndOldFileReplacements)
            {
                bool listsAreEqual = HaveEqualFileReplacementSets(oldData.FileReplacements[objectKind], newData.FileReplacements[objectKind]);
                if (!listsAreEqual || forceApplyMods)
                {
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (FileReplacements not equal) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.ModFiles);
                    updatedData.Add(objectKind, PlayerChanges.ModFiles);
                    PairApplyChangeSet.AccumulateChangeKinds(ref changeKinds, PlayerChanges.ModFiles);
                }
            }

            if (hasNewButNotOldGlamourerData || hasOldButNotNewGlamourerData)
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Glamourer presence changed: NewButNotOldGlam:{hasNewButNotOldGlamourerData}, OldButNotNewGlam:{hasOldButNotNewGlamourerData}) => {change}",
                    applicationBase,
                    cachedPlayer,
                    objectKind,
                    hasNewButNotOldGlamourerData,
                    hasOldButNotNewGlamourerData,
                    PlayerChanges.Glamourer);
                updatedData.Add(objectKind, PlayerChanges.Glamourer);
                PairApplyChangeSet.AccumulateChangeKinds(ref changeKinds, PlayerChanges.Glamourer);
            }
            else if (hasNewAndOldGlamourerData)
            {
                bool glamourerDataDifferent = !string.Equals(oldData.GlamourerData[objectKind], newData.GlamourerData[objectKind], StringComparison.Ordinal);
                if (glamourerDataDifferent || forceApplyCustomization)
                {
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Glamourer different) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Glamourer);
                    updatedData.Add(objectKind, PlayerChanges.Glamourer);
                    PairApplyChangeSet.AccumulateChangeKinds(ref changeKinds, PlayerChanges.Glamourer);
                }
            }

            oldData.CustomizePlusData.TryGetValue(objectKind, out var oldCustomizePlusData);
            newData.CustomizePlusData.TryGetValue(objectKind, out var newCustomizePlusData);

            oldCustomizePlusData ??= string.Empty;
            newCustomizePlusData ??= string.Empty;

            bool customizeDataDifferent = !string.Equals(oldCustomizePlusData, newCustomizePlusData, StringComparison.Ordinal);
            if (customizeDataDifferent || (forceApplyCustomization && !string.IsNullOrEmpty(newCustomizePlusData)))
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff customize data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Customize);
                updatedData.Add(objectKind, PlayerChanges.Customize);
                PairApplyChangeSet.AccumulateChangeKinds(ref changeKinds, PlayerChanges.Customize);
            }

            if (objectKind != ObjectKind.Player) continue;

            bool manipDataDifferent = !string.Equals(oldData.ManipulationData, newData.ManipulationData, StringComparison.Ordinal);
            if (manipDataDifferent || forceApplyMods)
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff manip data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.ModManip);
                updatedData.Add(objectKind, PlayerChanges.ModManip);
                PairApplyChangeSet.AccumulateChangeKinds(ref changeKinds, PlayerChanges.ModManip);
            }

            bool heelsOffsetDifferent = !string.Equals(oldData.HeelsData, newData.HeelsData, StringComparison.Ordinal);
            if (heelsOffsetDifferent || (forceApplyCustomization && !string.IsNullOrEmpty(newData.HeelsData)))
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff heels data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Heels);
                updatedData.Add(objectKind, PlayerChanges.Heels);
                PairApplyChangeSet.AccumulateChangeKinds(ref changeKinds, PlayerChanges.Heels);
            }

            bool honorificDataDifferent = !string.Equals(oldData.HonorificData, newData.HonorificData, StringComparison.Ordinal);
            if (honorificDataDifferent || (forceApplyCustomization && !string.IsNullOrEmpty(newData.HonorificData)))
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff honorific data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Honorific);
                updatedData.Add(objectKind, PlayerChanges.Honorific);
                PairApplyChangeSet.AccumulateChangeKinds(ref changeKinds, PlayerChanges.Honorific);
            }

            bool moodlesDataDifferent = !string.Equals(oldData.MoodlesData, newData.MoodlesData, StringComparison.Ordinal);
            if (moodlesDataDifferent || (forceApplyCustomization && !string.IsNullOrEmpty(newData.MoodlesData)))
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff moodles data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Moodles);
                updatedData.Add(objectKind, PlayerChanges.Moodles);
                PairApplyChangeSet.AccumulateChangeKinds(ref changeKinds, PlayerChanges.Moodles);
            }

            bool petNamesDataDifferent = !string.Equals(oldData.PetNamesData, newData.PetNamesData, StringComparison.Ordinal);
            if (petNamesDataDifferent || (forceApplyCustomization && !string.IsNullOrEmpty(newData.PetNamesData)))
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff petnames data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.PetNames);
                updatedData.Add(objectKind, PlayerChanges.PetNames);
                PairApplyChangeSet.AccumulateChangeKinds(ref changeKinds, PlayerChanges.PetNames);
            }
        }

        return new PairApplyChangeSet(updatedData, changeKinds);
    }

    public static CharacterData DeepClone(this CharacterData data)
    {
        ArgumentNullException.ThrowIfNull(data);

        return new CharacterData
        {
            CustomizePlusData = CloneObjectStringDictionary(data.CustomizePlusData),
            FileReplacements = CloneFileReplacementDictionary(data.FileReplacements),
            GlamourerData = CloneObjectStringDictionary(data.GlamourerData),
            HeelsData = data.HeelsData,
            HonorificData = data.HonorificData,
            ManipulationData = data.ManipulationData,
            MoodlesData = data.MoodlesData,
            PetNamesData = data.PetNamesData,
        };
    }

    public static T DeepClone<T>(this T obj)
    {
        return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(obj))!;
    }

    private static Dictionary<ObjectKind, string> CloneObjectStringDictionary(IReadOnlyDictionary<ObjectKind, string> source)
    {
        var clone = new Dictionary<ObjectKind, string>(source.Count);
        foreach (var (key, value) in source)
        {
            clone[key] = value;
        }

        return clone;
    }

    private static Dictionary<ObjectKind, List<FileReplacementData>> CloneFileReplacementDictionary(
        IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> source)
    {
        var clone = new Dictionary<ObjectKind, List<FileReplacementData>>(source.Count);
        foreach (var (key, value) in source)
        {
            clone[key] = CloneFileReplacementList(value);
        }

        return clone;
    }

    private static List<FileReplacementData> CloneFileReplacementList(IReadOnlyList<FileReplacementData> source)
    {
        var clone = new List<FileReplacementData>(source.Count);
        foreach (var item in source)
        {
            clone.Add(CloneFileReplacementData(item));
        }

        return clone;
    }

    private static FileReplacementData CloneFileReplacementData(FileReplacementData source)
    {
        return new FileReplacementData
        {
            FileSwapPath = source.FileSwapPath,
            GamePaths = [.. source.GamePaths],
            Hash = source.Hash,
        };
    }

    private static bool HaveEqualFileReplacementSets(
        IReadOnlyCollection<FileReplacementData> existingReplacements,
        IReadOnlyCollection<FileReplacementData> newReplacements)
    {
        if (ReferenceEquals(existingReplacements, newReplacements))
        {
            return true;
        }

        if (existingReplacements.Count != newReplacements.Count)
        {
            return false;
        }

        var comparer = LightlessSync.PlayerData.Data.FileReplacementDataComparer.Instance;
        return !existingReplacements.Except(newReplacements, comparer).Any()
            && !newReplacements.Except(existingReplacements, comparer).Any();
    }

    public static unsafe int? ObjectTableIndex(this IGameObject? gameObject)
    {
        if (gameObject == null || gameObject.Address == IntPtr.Zero)
        {
            return null;
        }

        return ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)gameObject.Address)->ObjectIndex;
    }
}