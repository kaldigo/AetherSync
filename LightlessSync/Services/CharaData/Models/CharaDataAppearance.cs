using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.PlayerData.Data;

namespace LightlessSync.Services.CharaData.Models;

internal sealed record CharaDataAppearance(string GlamourerData, string CustomizeData, string ManipulationData,
    List<GamePathEntry> Files, List<GamePathEntry> Swaps)
{
    public static CharaDataAppearance FromCharacterData(CharacterData data)
    {
        List<GamePathEntry> files = [];
        List<GamePathEntry> swaps = [];
        if (data.FileReplacements.TryGetValue(ObjectKind.Player, out var replacements))
        {
            foreach (var replacement in replacements)
            {
                var isSwap = !string.IsNullOrEmpty(replacement.FileSwapPath);
                var value = isSwap ? replacement.FileSwapPath : replacement.Hash;
                if (string.IsNullOrWhiteSpace(value))
                    throw new InvalidOperationException("A character file has no hash or swap target.");

                foreach (var path in replacement.GamePaths)
                {
                    if (string.IsNullOrWhiteSpace(path))
                        throw new InvalidOperationException("A character file has an empty game path.");

                    (isSwap ? swaps : files).Add(new GamePathEntry(value, path));
                }
            }
        }

        files = NormalizeFiles(files);
        swaps = NormalizeSwaps(swaps);
        var filePaths = files.Select(static file => file.GamePath).ToHashSet(StringComparer.Ordinal);
        foreach (var swap in swaps)
        {
            if (filePaths.Contains(swap.GamePath))
                throw new InvalidOperationException($"A character file and swap both replace {swap.GamePath}.");
        }

        return new CharaDataAppearance(data.GlamourerData.GetValueOrDefault(ObjectKind.Player) ?? string.Empty,
            data.CustomizePlusData.GetValueOrDefault(ObjectKind.Player) ?? string.Empty,
            data.ManipulationData, files, swaps);
    }

    public static List<GamePathEntry> NormalizeFiles(IEnumerable<GamePathEntry> entries)
    {
        return Normalize(entries, static value => value.Trim().ToUpperInvariant());
    }

    private static List<GamePathEntry> NormalizeSwaps(IEnumerable<GamePathEntry> entries)
    {
        return Normalize(entries, static value => FileReplacement.NormalizeGamePath(value.Trim()));
    }

    private static List<GamePathEntry> Normalize(IEnumerable<GamePathEntry> entries, Func<string, string> normalizeValue)
    {
        Dictionary<string, GamePathEntry> byGamePath = new(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var gamePath = FileReplacement.NormalizeGamePath((entry.GamePath ?? string.Empty).Trim());
            var value = normalizeValue(entry.HashOrFileSwap ?? string.Empty);
            if (string.IsNullOrEmpty(gamePath) || string.IsNullOrEmpty(value))
                continue;

            if (byGamePath.TryGetValue(gamePath, out var existing))
            {
                if (!string.Equals(existing.HashOrFileSwap, value, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Conflicting character data entries for {gamePath}.");

                continue;
            }

            byGamePath[gamePath] = new GamePathEntry(value, gamePath);
        }

        return byGamePath.Values.OrderBy(static entry => entry.GamePath, StringComparer.Ordinal).ToList();
    }
}
