using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using Penumbra.GameData.Files.Materials;

namespace LightlessSync.Services.TextureCompression;

public sealed class TextureMaterialLookupService
{
    private readonly ILogger<TextureMaterialLookupService> _logger;
    private readonly IDataManager _dataManager;
    private readonly Lock _sync = new();
    private readonly OrderedDictionary<string, CachedMaterialMap> _materialMapCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly OrderedDictionary<string, CachedDirectoryMaterials> _directoryMaterialCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly OrderedDictionary<string, TrackedMaterialSource> _trackedMaterialSources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, TextureMapKind>> _trackedTextureKinds = new(StringComparer.OrdinalIgnoreCase);

    private const int MaterialMapCacheLimit = 512;
    private const int DirectoryMaterialCacheLimit = 128;
    private const int TrackedMaterialSourceLimit = 512;

    public TextureMaterialLookupService(ILogger<TextureMaterialLookupService> logger, IDataManager dataManager)
    {
        _logger = logger;
        _dataManager = dataManager;
    }

    public IReadOnlyList<string> TrackStoredMaterial(string? gamePath, string? localMaterialPath)
    {
        if (!IsMaterialPath(gamePath) && !IsMaterialPath(localMaterialPath))
            return [];

        if (string.IsNullOrWhiteSpace(localMaterialPath))
            return [];

        var candidate = MaterialCandidate.Local(localMaterialPath);
        var sourceKey = GetMaterialCacheKey(candidate);
        if (string.IsNullOrEmpty(sourceKey))
            return [];

        if (!TryGetMaterialVersion(candidate, out var versionTicks, out var length, out _))
        {
            RemoveTrackedMaterialSource(sourceKey);
            return [];
        }

        lock (_sync)
        {
            if (_trackedMaterialSources.TryGetValue(sourceKey, out var tracked)
                && tracked.VersionTicks == versionTicks
                && tracked.Length == length)
                return GetKnownTexturePaths(tracked.Entries);
        }

        if (!TryGetMaterialMap(candidate, out var entries))
        {
            RemoveTrackedMaterialSource(sourceKey);
            return [];
        }

        StoreTrackedMaterialSource(sourceKey, versionTicks, length, entries);
        return GetKnownTexturePaths(entries);
    }

    internal bool TryGetTrackedKind(string normalizedGamePath, out TextureMapKind kind)
    {
        kind = TextureMapKind.Unknown;
        if (string.IsNullOrEmpty(normalizedGamePath))
            return false;

        lock (_sync)
        {
            if (!_trackedTextureKinds.TryGetValue(normalizedGamePath, out var sources) || sources.Count == 0)
                return false;

            foreach (var sourceKind in sources.Values)
            {
                if (kind == TextureMapKind.Unknown)
                {
                    kind = sourceKind;
                    continue;
                }

                if (kind != sourceKind)
                {
                    kind = TextureMapKind.Unknown;
                    return false;
                }
            }

            return kind != TextureMapKind.Unknown;
        }
    }

    internal string[] GetDirectoryMaterialCandidates(string textureDirectory)
    {
        long versionTicks;
        try
        {
            versionTicks = Directory.GetLastWriteTimeUtc(textureDirectory).Ticks;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to inspect material directory {Path}", textureDirectory);
            return [];
        }

        lock (_sync)
        {
            if (_directoryMaterialCache.TryGetValue(textureDirectory, out var cached)
                && cached.VersionTicks == versionTicks)
                return cached.Candidates;
        }

        string[] candidates;
        try
        {
            candidates = Directory.GetFiles(textureDirectory, "*.mtrl", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to enumerate material candidates for {Path}", textureDirectory);
            return [];
        }

        lock (_sync)
        {
            _directoryMaterialCache[textureDirectory] = new CachedDirectoryMaterials(versionTicks, candidates);
            TrimOldest(_directoryMaterialCache, DirectoryMaterialCacheLimit);
        }

        return candidates;
    }

    internal bool TryInferKind(MaterialCandidate candidate, string normalizedGamePath, string? fileName, out TextureMapKind kind)
    {
        kind = TextureMapKind.Unknown;
        if (!TryGetMaterialMap(candidate, out var entries))
            return false;

        var targetName = fileName ?? string.Empty;
        var hasGamePath = !string.IsNullOrEmpty(normalizedGamePath);
        var hasTargetName = !string.IsNullOrEmpty(targetName);

        foreach (var entry in entries)
        {
            if (hasGamePath && string.Equals(entry.TexturePath, normalizedGamePath, StringComparison.OrdinalIgnoreCase))
            {
                kind = entry.Kind;
                return true;
            }

            if (hasTargetName && string.Equals(entry.FileName, targetName, StringComparison.OrdinalIgnoreCase))
            {
                kind = entry.Kind;
                return true;
            }
        }

        return false;
    }

    private bool TryGetMaterialMap(MaterialCandidate candidate, out MaterialMapEntry[] entries)
    {
        entries = [];
        var cacheKey = GetMaterialCacheKey(candidate);
        if (string.IsNullOrEmpty(cacheKey))
            return false;

        if (!TryGetMaterialVersion(candidate, out var versionTicks, out var length, out var localPath))
        {
            RemoveCachedMaterial(cacheKey);
            return false;
        }

        lock (_sync)
        {
            if (_materialMapCache.TryGetValue(cacheKey, out var cached)
                && cached.VersionTicks == versionTicks
                && cached.Length == length)
            {
                entries = cached.Entries;
                return cached.Valid;
            }
        }

        try
        {
            byte[] data;
            if (candidate.Source == MaterialSource.Game)
            {
                var gameFile = _dataManager.GetFile(candidate.Path);
                if (gameFile == null || gameFile.Data.Length <= 0)
                    return StoreCachedMaterial(cacheKey, versionTicks, length, [], valid: false);

                data = gameFile.Data;
            }
            else
            {
                data = File.ReadAllBytes(localPath);
                if (data.Length <= 0)
                    return StoreCachedMaterial(cacheKey, versionTicks, length, [], valid: false);
            }

            var material = new MtrlFile(data);
            if (!material.Valid)
                return StoreCachedMaterial(cacheKey, versionTicks, length, [], valid: false);

            entries = ExtractMaterialMap(material);
            return StoreCachedMaterial(cacheKey, versionTicks, length, entries, valid: entries.Length > 0);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load material {Path}", candidate.Path);
            return StoreCachedMaterial(cacheKey, versionTicks, length, [], valid: false);
        }
    }

    private bool StoreCachedMaterial(string cacheKey, long versionTicks, long length, MaterialMapEntry[] entries, bool valid)
    {
        lock (_sync)
        {
            _materialMapCache[cacheKey] = new CachedMaterialMap(versionTicks, length, entries, valid);
            TrimOldest(_materialMapCache, MaterialMapCacheLimit);
        }

        return valid;
    }

    private void RemoveCachedMaterial(string cacheKey)
    {
        lock (_sync)
            _materialMapCache.Remove(cacheKey);
    }

    private void StoreTrackedMaterialSource(string sourceKey, long versionTicks, long length, MaterialMapEntry[] entries)
    {
        lock (_sync)
        {
            RemoveTrackedMaterialSourceLocked(sourceKey);
            _trackedMaterialSources[sourceKey] = new TrackedMaterialSource(versionTicks, length, entries);
            TrimOldestTrackedMaterialSourcesLocked();

            foreach (var entry in entries)
            {
                if (entry.Kind == TextureMapKind.Unknown || string.IsNullOrEmpty(entry.TexturePath))
                    continue;

                if (!_trackedTextureKinds.TryGetValue(entry.TexturePath, out var sources))
                    _trackedTextureKinds[entry.TexturePath] = sources = new Dictionary<string, TextureMapKind>(StringComparer.OrdinalIgnoreCase);

                sources[sourceKey] = entry.Kind;
            }
        }
    }

    private void TrimOldestTrackedMaterialSourcesLocked()
    {
        while (_trackedMaterialSources.Count > TrackedMaterialSourceLimit)
            RemoveTrackedMaterialSourceLocked(_trackedMaterialSources.GetAt(0).Key);
    }

    private void RemoveTrackedMaterialSource(string sourceKey)
    {
        lock (_sync)
            RemoveTrackedMaterialSourceLocked(sourceKey);
    }

    private void RemoveTrackedMaterialSourceLocked(string sourceKey)
    {
        if (!_trackedMaterialSources.Remove(sourceKey, out var tracked))
            return;

        foreach (var entry in tracked.Entries)
        {
            if (!_trackedTextureKinds.TryGetValue(entry.TexturePath, out var sources))
                continue;

            sources.Remove(sourceKey);
            if (sources.Count == 0)
                _trackedTextureKinds.Remove(entry.TexturePath);
        }
    }

    private static MaterialMapEntry[] ExtractMaterialMap(MtrlFile material)
    {
        List<MaterialMapEntry> entries = [];
        foreach (var sampler in material.ShaderPackage.Samplers)
        {
            if (!TextureMapKindResolver.TryMapSamplerId(sampler.SamplerId, out var kind))
                continue;

            if (!TextureMapKindResolver.TryResolveTexturePath(material, sampler.TextureIndex, out var texturePath))
                continue;

            texturePath = TextureMapKindResolver.NormalizeLookupPath(texturePath);
            if (string.IsNullOrEmpty(texturePath))
                continue;

            entries.Add(new MaterialMapEntry(texturePath, Path.GetFileName(texturePath), kind));
        }

        return [.. entries];
    }

    private static string[] GetKnownTexturePaths(MaterialMapEntry[] entries)
        => entries
            .Where(static entry => entry.Kind != TextureMapKind.Unknown && !string.IsNullOrEmpty(entry.TexturePath))
            .Select(static entry => entry.TexturePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static void TrimOldest<TKey, TValue>(OrderedDictionary<TKey, TValue> cache, int limit)
        where TKey : notnull
    {
        while (cache.Count > limit)
            cache.RemoveAt(0);
    }

    private static string GetMaterialCacheKey(MaterialCandidate candidate)
        => candidate.Source == MaterialSource.Game
            ? $"game:{candidate.Path}"
            : $"local:{GetFullPathOrSelf(candidate.Path)}";

    private static bool TryGetMaterialVersion(MaterialCandidate candidate, out long versionTicks, out long length, out string localPath)
    {
        versionTicks = 0;
        length = 0;
        localPath = candidate.Path;

        if (candidate.Source == MaterialSource.Game)
            return true;

        try
        {
            var info = new FileInfo(candidate.Path);
            if (!info.Exists || info.Length <= 0)
                return false;

            localPath = info.FullName;
            versionTicks = info.LastWriteTimeUtc.Ticks;
            length = info.Length;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string GetFullPathOrSelf(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    internal static bool IsMaterialPath(string? path)
        => !string.IsNullOrWhiteSpace(path)
            && path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase);

    internal readonly record struct MaterialCandidate(string Path, MaterialSource Source)
    {
        public static MaterialCandidate Game(string path) => new(path, MaterialSource.Game);
        public static MaterialCandidate Local(string path) => new(path, MaterialSource.Local);
    }

    internal enum MaterialSource
    {
        Game,
        Local
    }

    private readonly record struct MaterialMapEntry(string TexturePath, string FileName, TextureMapKind Kind);
    private readonly record struct CachedMaterialMap(long VersionTicks, long Length, MaterialMapEntry[] Entries, bool Valid);
    private readonly record struct CachedDirectoryMaterials(long VersionTicks, string[] Candidates);
    private readonly record struct TrackedMaterialSource(long VersionTicks, long Length, MaterialMapEntry[] Entries);
}
