using Microsoft.Extensions.Logging;

namespace LightlessSync.Objects.Assets;

internal sealed class ObjectAssetStaticDiscovery
{
    private readonly ILogger<ObjectAssetStaticDiscovery> _logger;
    private readonly IObjectAssetGameData _gameData;
    private readonly SqpackIndexStore _sqpackIndexStore;
    private readonly GameDataBgObjectResolver _gameDataBgObjectResolver;
    private readonly GameDataVfxResolver _gameDataVfxResolver;
    private readonly RootExlResolver _rootExlResolver;
    private readonly RootExlVfxFamilyResolver _rootExlVfxFamilyResolver;
    private readonly NativeVfxFamilyResolver _nativeVfxFamilyResolver;

    public ObjectAssetStaticDiscovery(
        ILogger<ObjectAssetStaticDiscovery> logger,
        IObjectAssetGameData gameData,
        SqpackIndexStore sqpackIndexStore,
        GameDataBgObjectResolver gameDataBgObjectResolver,
        GameDataVfxResolver gameDataVfxResolver,
        RootExlResolver rootExlResolver,
        RootExlVfxFamilyResolver rootExlVfxFamilyResolver,
        NativeVfxFamilyResolver nativeVfxFamilyResolver)
    {
        _logger = logger;
        _gameData = gameData;
        _sqpackIndexStore = sqpackIndexStore;
        _gameDataBgObjectResolver = gameDataBgObjectResolver;
        _gameDataVfxResolver = gameDataVfxResolver;
        _rootExlResolver = rootExlResolver;
        _rootExlVfxFamilyResolver = rootExlVfxFamilyResolver;
        _nativeVfxFamilyResolver = nativeVfxFamilyResolver;
    }

    public StaticAssetDiscoverySnapshot Discover(
        string gameVersion,
        StaticAssetDiscoveryReuseInput? reuseInput = null)
    {
        SqpackIndexSnapshot? indexSnapshot = null;
        if (reuseInput?.CollisionPaths is null || reuseInput.ResolvedVfxPaths is null)
        {
            indexSnapshot = _sqpackIndexStore.Load();
        }

        IReadOnlyList<string> resolvedCollisionPaths = BuildStaticCollisionPaths(
            reuseInput?.CollisionPaths
            ?? indexSnapshot!.NamedPaths
                .Select(static path => path.Path)
                .ToArray());

        IReadOnlyDictionary<string, GameDataBgObjectAsset> resolvedGameDataBgObjectAssets = BuildStaticGameDataBgObjects(
            reuseInput?.GameDataBgObjects
            ?? _gameDataBgObjectResolver.Resolve());

        IReadOnlyDictionary<string, ResolvedVfxPath> resolvedVfxAssets = BuildStaticResolvedVfxPaths(reuseInput?.ResolvedVfxPaths ?? []);
        if (reuseInput?.ResolvedVfxPaths is null)
        {
            resolvedVfxAssets = ResolveDiscoveredVfxPaths(indexSnapshot!);
        }

        string resolvedGameVersion = !string.IsNullOrWhiteSpace(gameVersion)
            ? gameVersion
            : indexSnapshot?.GameVersion ?? string.Empty;

        int analyzedVfxCount = resolvedVfxAssets.Values.Count(static asset => asset.Analysis is not null);

        _logger.LogInformation(
            "built static asset discovery snapshot with {CollisionPathCount} sqpack named paths, {GameDataBgObjectCount} game data bgobject models, {ResolvedVfxCount} resolved vfx paths, and {AnalyzedVfxCount} analyzed vfx paths",
            resolvedCollisionPaths.Count,
            resolvedGameDataBgObjectAssets.Count,
            resolvedVfxAssets.Count,
            analyzedVfxCount);

        return new StaticAssetDiscoverySnapshot(
            resolvedGameVersion,
            resolvedCollisionPaths,
            resolvedGameDataBgObjectAssets,
            resolvedVfxAssets);
    }

    private IReadOnlyDictionary<string, ResolvedVfxPath> ResolveDiscoveredVfxPaths(SqpackIndexSnapshot indexSnapshot)
    {
        List<ResolvedVfxPath> staticResolvedVfxPaths = [];
        staticResolvedVfxPaths.AddRange(_gameDataVfxResolver.Resolve(indexSnapshot));

        RootExlDatasetIndex? rootExlDatasetIndex = _rootExlResolver.Load();
        if (rootExlDatasetIndex is not null)
        {
            staticResolvedVfxPaths.AddRange(_rootExlVfxFamilyResolver.Resolve(rootExlDatasetIndex, indexSnapshot));
        }

        staticResolvedVfxPaths.AddRange(_nativeVfxFamilyResolver.Resolve(indexSnapshot));
        return BuildStaticResolvedVfxPaths(staticResolvedVfxPaths);
    }

    private static IReadOnlyList<string> BuildStaticCollisionPaths(IReadOnlyList<string> paths)
    {
        HashSet<string> collisionPaths = new(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
        {
            string normalizedPath = ObjectPathRules.NormalizeGamePath(path);
            if (ObjectPathRules.IsRelevantSqpackCatalogSeedPath(normalizedPath))
            {
                _ = collisionPaths.Add(normalizedPath);
            }
        }

        return collisionPaths
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyDictionary<string, GameDataBgObjectAsset> BuildStaticGameDataBgObjects(IReadOnlyList<GameDataBgObjectAsset> assets)
    {
        Dictionary<string, GameDataBgObjectAsset> gameDataAssets = new(StringComparer.OrdinalIgnoreCase);
        foreach (GameDataBgObjectAsset asset in assets)
        {
            string normalizedPath = ObjectPathRules.NormalizeGamePath(asset.ModelPath);
            if (string.IsNullOrWhiteSpace(normalizedPath))
            {
                continue;
            }

            gameDataAssets[normalizedPath] = string.Equals(normalizedPath, asset.ModelPath, StringComparison.OrdinalIgnoreCase)
                ? asset
                : asset with { ModelPath = normalizedPath };
        }

        return gameDataAssets;
    }

    private IReadOnlyDictionary<string, ResolvedVfxPath> BuildStaticResolvedVfxPaths(IReadOnlyList<ResolvedVfxPath> assets)
    {
        Dictionary<string, ResolvedVfxPathAccumulator> resolvedVfxPaths = new(StringComparer.OrdinalIgnoreCase);
        foreach (ResolvedVfxPath asset in assets)
        {
            _ = VfxResolvedPathUtility.TryMergeResolvedPath(
                resolvedVfxPaths,
                _gameData,
                asset);
        }

        foreach (ResolvedVfxPathAccumulator resolvedVfxPath in resolvedVfxPaths.Values)
        {
            if (resolvedVfxPath.Analysis is not null
             || !ObjectPathRules.IsVfxPath(resolvedVfxPath.Path)
             || !_gameData.FileExists(resolvedVfxPath.Path))
            {
                continue;
            }

            if (VfxAssetAnalyzer.TryAnalyzeAvfx(_gameData, resolvedVfxPath.Path, out VfxAnalysis analysis))
            {
                resolvedVfxPath.Merge(
                    KnownVfxFamily.None,
                    RuntimeVfxEvidence.None,
                    AssetPathSource.None,
                    AssetPathContract.None,
                    [],
                    analysis);
            }
        }

        return ResolvedVfxPathAccumulator.BuildSnapshot(resolvedVfxPaths.Values)
            .ToDictionary(static asset => asset.Path, static asset => asset, StringComparer.OrdinalIgnoreCase);
    }
}
