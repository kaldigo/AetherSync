namespace LightlessSync.Objects.Assets.Cache;

/// <summary> checks whether a saved object asset cache snapshot can be reused </summary>
internal interface IObjectAssetCacheInvalidationService
{
    /// <summary> gets the current live game version used for object asset cache invalidation </summary>
    string CurrentGameVersion { get; }

    /// <summary> gets reusable cache sections for the current game build </summary>
    /// <param name="manifest">the loaded cache manifest when one is available</param>
    /// <param name="requestedSections">the cache sections the caller wants to reuse</param>
    /// <returns>the reusable cache sections for the current game build</returns>
    ObjectAssetCacheSectionSet GetReusableSections(
        ObjectAssetCacheManifest? manifest,
        ObjectAssetCacheSectionSet requestedSections);
}

internal sealed class ObjectAssetCacheInvalidationService : IObjectAssetCacheInvalidationService
{
    private readonly IObjectAssetGameVersionService _gameVersionService;

    public ObjectAssetCacheInvalidationService(IObjectAssetGameVersionService gameVersionService)
    {
        _gameVersionService = gameVersionService;
    }

    public string CurrentGameVersion
        => _gameVersionService.GetCurrentGameVersion();

    public ObjectAssetCacheSectionSet GetReusableSections(
        ObjectAssetCacheManifest? manifest,
        ObjectAssetCacheSectionSet requestedSections)
    {
        string currentGameVersion = CurrentGameVersion;
        if (manifest is null
         || requestedSections == ObjectAssetCacheSectionSet.None
         || string.IsNullOrWhiteSpace(currentGameVersion)
         || !string.Equals(manifest.GameVersion, currentGameVersion, StringComparison.OrdinalIgnoreCase))
        {
            return ObjectAssetCacheSectionSet.None;
        }

        if (!manifest.TryBuildSectionMap(out IReadOnlyDictionary<ObjectAssetCacheSectionKind, ObjectAssetCacheManifestSection>? sectionMap, out _))
        {
            return ObjectAssetCacheSectionSet.None;
        }

        ObjectAssetCacheSectionSet reusableSections = ObjectAssetCacheSectionSet.None;
        foreach (ObjectAssetCacheSectionKind kind in Enum.GetValues<ObjectAssetCacheSectionKind>())
        {
            if (!requestedSections.Contains(kind)
             || !sectionMap.TryGetValue(kind, out ObjectAssetCacheManifestSection? section))
            {
                continue;
            }

            if (section.Length <= 0 || string.IsNullOrWhiteSpace(section.Hash))
            {
                continue;
            }

            reusableSections |= kind.ToSectionSet();
        }

        return reusableSections;
    }
}
