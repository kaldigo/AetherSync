using LightlessSync.Objects.Assets.Cache;

namespace LightlessSync.Objects.Assets;

internal sealed record StaticAssetDiscoveryReuseInput(
    IReadOnlyList<string>? CollisionPaths,
    IReadOnlyList<GameDataBgObjectAsset>? GameDataBgObjects,
    IReadOnlyList<ResolvedVfxPath>? ResolvedVfxPaths)
{
    public static StaticAssetDiscoveryReuseInput FromCache(
        ObjectAssetCacheSnapshot snapshot,
        ObjectAssetCacheSectionSet loadedSections)
        => new(
            loadedSections.Contains(ObjectAssetCacheSectionKind.StaticCollisionPaths)
                ? snapshot.StaticCollisionPaths
                : null,
            loadedSections.Contains(ObjectAssetCacheSectionKind.StaticBgObjects)
                ? snapshot.StaticGameDataBgObjects
                    .Select(static asset => new GameDataBgObjectAsset(
                        asset.ModelPath,
                        asset.Source,
                        asset.RowId,
                        asset.SourcePath,
                        asset.TerritoryIds,
                        asset.TerritoryNames,
                        asset.SearchTerms))
                    .ToArray()
                : null,
            loadedSections.Contains(ObjectAssetCacheSectionKind.StaticResolvedVfx)
                ? snapshot.StaticResolvedVfxEntries
                    .Select(static asset => new ResolvedVfxPath(
                        asset.Path,
                        asset.Family,
                        asset.Evidence,
                        asset.Sources,
                        asset.Contracts,
                        asset.SearchTerms,
                        asset.Analysis))
                    .ToArray()
                : null);
}

internal sealed record StaticAssetDiscoverySnapshot(
    string GameVersion,
    IReadOnlyList<string> StaticCollisionPaths,
    IReadOnlyDictionary<string, GameDataBgObjectAsset> StaticGameDataBgObjects,
    IReadOnlyDictionary<string, ResolvedVfxPath> StaticResolvedVfxPaths)
{
    public PathKnowledgeBase BuildKnowledgeBase()
    {
        PathKnowledgeBase knowledgeBase = new();

        foreach (string collisionPath in StaticCollisionPaths)
        {
            _ = knowledgeBase.AddPath(
                collisionPath,
                AssetPathSource.SqpackCollision,
                AssetPathContract.SqpackNamedLeak,
                ["sqpack collision"]);
        }

        foreach (GameDataBgObjectAsset gameDataBgObjectAsset in StaticGameDataBgObjects.Values)
        {
            _ = knowledgeBase.AddPath(
                gameDataBgObjectAsset.ModelPath,
                AssetPathSource.GameData,
                AssetPathContract.None,
                gameDataBgObjectAsset.SearchTerms);
        }

        foreach (ResolvedVfxPath resolvedVfxPath in StaticResolvedVfxPaths.Values)
        {
            _ = knowledgeBase.AddPath(
                resolvedVfxPath.Path,
                resolvedVfxPath.Sources,
                resolvedVfxPath.Contracts,
                resolvedVfxPath.SearchTerms,
                resolvedVfxPath.Family);
        }

        return knowledgeBase;
    }
}
