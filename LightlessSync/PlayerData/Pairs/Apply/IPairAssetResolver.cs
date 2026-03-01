using LightlessSync.API.Data;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> resolves modded path dictionaries and missing file state for apply </summary>
internal interface IPairAssetResolver
{
    PairAssetResolutionResult TryCalculateModdedDictionary(Guid applicationBase, CharacterData charaData, CancellationToken token);
    HashSet<string> SnapshotForbiddenHashes();
    bool IsForbiddenHash(string hash, HashSet<string>? forbiddenHashes = null);
}
