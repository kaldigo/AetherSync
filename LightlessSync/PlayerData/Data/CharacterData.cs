using LightlessSync.API.Data;

using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Data;

public class CharacterData
{
    public Dictionary<ObjectKind, string> CustomizePlusScale { get; set; } = [];
    public Dictionary<ObjectKind, HashSet<FileReplacement>> FileReplacements { get; set; } = [];
    public Dictionary<ObjectKind, string> GlamourerString { get; set; } = [];
    public string HeelsData { get; set; } = string.Empty;
    public string HonorificData { get; set; } = string.Empty;
    public string ManipulationString { get; set; } = string.Empty;
    public string MoodlesData { get; set; } = string.Empty;
    public string PetNamesData { get; set; } = string.Empty;

    public void SetFragment(ObjectKind kind, CharacterDataFragment? fragment)
    {
        if (kind == ObjectKind.Player)
        {
            var playerFragment = (fragment as CharacterDataFragmentPlayer);
            HeelsData = playerFragment?.HeelsData ?? string.Empty;
            HonorificData = playerFragment?.HonorificData ?? string.Empty;
            ManipulationString = playerFragment?.ManipulationString ?? string.Empty;
            MoodlesData = playerFragment?.MoodlesData ?? string.Empty;
            PetNamesData = playerFragment?.PetNamesData ?? string.Empty;
        }

        if (fragment is null)
        {
            CustomizePlusScale.Remove(kind);
            FileReplacements.Remove(kind);
            GlamourerString.Remove(kind);
        }
        else
        {
            CustomizePlusScale[kind] = fragment.CustomizePlusScale;
            FileReplacements[kind] = fragment.FileReplacements;
            GlamourerString[kind] = fragment.GlamourerString;
        }
    }

    public API.Data.CharacterData ToAPI()
    {
        Dictionary<ObjectKind, List<FileReplacementData>> fileReplacements = new(FileReplacements.Count);
        foreach (KeyValuePair<ObjectKind, HashSet<FileReplacement>> item in FileReplacements.OrderBy(static item => item.Key))
        {
            fileReplacements.Add(item.Key, BuildApiFileReplacementList(item.Value));
        }

        return new API.Data.CharacterData()
        {
            FileReplacements = fileReplacements,
            GlamourerData = GlamourerString
                .OrderBy(static item => item.Key)
                .ToDictionary(static item => item.Key, static item => item.Value),
            ManipulationData = ManipulationString,
            HeelsData = HeelsData,
            CustomizePlusData = CustomizePlusScale
                .OrderBy(static item => item.Key)
                .ToDictionary(static item => item.Key, static item => item.Value),
            HonorificData = HonorificData,
            MoodlesData = MoodlesData,
            PetNamesData = PetNamesData
        };
    }

    public static List<FileReplacementData> BuildApiFileReplacementList(IEnumerable<FileReplacement> replacements)
    {
        Dictionary<string, FileReplacementData> groupedReplacements = new(StringComparer.OrdinalIgnoreCase);
        List<FileReplacementData> fileSwaps = [];

        foreach (FileReplacement replacement in replacements)
        {
            if (replacement.IsFileSwap)
            {
                fileSwaps.Add(replacement.ToFileReplacementDto());
                continue;
            }

            if (!replacement.HasFileReplacement)
            {
                continue;
            }

            if (!groupedReplacements.TryGetValue(replacement.Hash, out FileReplacementData? existing))
            {
                HashSet<string> gamePaths = new(replacement.GamePaths, StringComparer.OrdinalIgnoreCase);
                groupedReplacements[replacement.Hash] = new FileReplacementData
                {
                    GamePaths = [.. gamePaths.OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)],
                    Hash = replacement.Hash,
                };
                continue;
            }

            HashSet<string> mergedGamePaths = new(existing.GamePaths, StringComparer.OrdinalIgnoreCase);
            foreach (string gamePath in replacement.GamePaths)
            {
                mergedGamePaths.Add(gamePath);
            }

            existing.GamePaths = [.. mergedGamePaths];
            Array.Sort(existing.GamePaths, StringComparer.OrdinalIgnoreCase);
        }

        return
        [
            .. groupedReplacements.Values.OrderBy(static replacement => replacement.Hash, StringComparer.OrdinalIgnoreCase),
            .. fileSwaps.OrderBy(static replacement => replacement.FileSwapPath, StringComparer.OrdinalIgnoreCase),
        ];
    }

    public Dictionary<ObjectKind, List<LocalFileReplacementData>> BuildLocalFileReplacementMap()
    {
        Dictionary<ObjectKind, List<LocalFileReplacementData>> fileReplacements = new(FileReplacements.Count);
        foreach (KeyValuePair<ObjectKind, HashSet<FileReplacement>> item in FileReplacements.OrderBy(static item => item.Key))
        {
            var localReplacements = BuildLocalFileReplacementList(item.Value);
            if (localReplacements.Count > 0)
            {
                fileReplacements.Add(item.Key, localReplacements);
            }
        }

        return fileReplacements;
    }

    public static List<LocalFileReplacementData> BuildLocalFileReplacementList(IEnumerable<FileReplacement> replacements)
    {
        return replacements
            .Where(static replacement => replacement.HasFileReplacement
                && !replacement.IsFileSwap
                && !string.IsNullOrWhiteSpace(replacement.Hash)
                && !string.IsNullOrWhiteSpace(replacement.ResolvedPath))
            .Select(static replacement => new LocalFileReplacementData(
                replacement.Hash,
                replacement.ResolvedPath,
                [.. replacement.GamePaths
                    .Where(static path => !string.IsNullOrWhiteSpace(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)]))
            .OrderBy(static replacement => replacement.Hash, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static replacement => replacement.ResolvedPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
