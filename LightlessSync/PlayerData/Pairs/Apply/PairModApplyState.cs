using LightlessSync.API.Data;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> compact mod state used by download and penumbra apply stages </summary>
internal sealed class PairModApplyState : IPlayerPerformanceDataView
{
    public Dictionary<ObjectKind, List<FileReplacementData>> FileReplacements { get; } = [];
    public string? ReplacementSetCacheKey => null;

    public void SetFileReplacements(ObjectKind objectKind, IReadOnlyCollection<FileReplacementData> replacements)
    {
        FileReplacements[objectKind] = replacements
            .Select(static replacement => new FileReplacementData
            {
                FileSwapPath = replacement.FileSwapPath,
                GamePaths = [.. replacement.GamePaths],
                Hash = replacement.Hash,
            })
            .ToList();
    }

    public bool TryGetFileReplacements(ObjectKind objectKind, out IReadOnlyList<FileReplacementData>? replacements)
    {
        if (FileReplacements.TryGetValue(objectKind, out var list))
        {
            replacements = list;
            return true;
        }

        replacements = null;
        return false;
    }

    public PairModApplyState DeepClone()
    {
        var result = new PairModApplyState();
        foreach (var (objectKind, replacements) in FileReplacements)
        {
            result.SetFileReplacements(objectKind, replacements);
        }

        return result;
    }

    public static PairModApplyState FromCharacterData(CharacterData characterData)
    {
        var result = new PairModApplyState();
        foreach (var (objectKind, replacements) in characterData.FileReplacements)
        {
            result.SetFileReplacements(objectKind, replacements);
        }

        return result;
    }
}
