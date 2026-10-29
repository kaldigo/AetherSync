using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;

namespace LightlessSync.Services;

/// <summary> collects and schedules optimization for a complete pair asset set </summary>
public sealed class PairAssetOptimizationScheduler(
    FileCacheManager fileCacheManager,
    TextureDerivedCacheService textureDerivedCacheService,
    TextureDownloadOptimizationService textureOptimizationService,
    TextureDownscaleService textureDownscaleService,
    ModelDecimationService modelDecimationService)
{
    public PairAssetOptimizationTargets CollectTargets(CharacterData data, bool includeTextures, bool includeModels)
        => PairAssetOptimizationTargets.Collect(data, includeTextures, includeModels);

    internal PairAssetOptimizationTargets CollectTargets(CharacterSyncSnapshot snapshot, bool includeTextures, bool includeModels)
        => PairAssetOptimizationTargets.Collect(snapshot, includeTextures, includeModels);

    public PairAssetOptimizationScheduleResult Schedule(
        PairAssetOptimizationTargets targets,
        bool optimizeTextures,
        bool optimizeModels,
        bool forceRebuild,
        Func<string, bool>? skipTexture,
        Func<string, bool>? skipModel,
        AssetProcessingPriority priority,
        CancellationToken cancellationToken)
    {
        if (!optimizeTextures && !optimizeModels)
            return PairAssetOptimizationScheduleResult.Empty;

        var scheduledTextures = new List<PairAssetOptimizationWork>();
        var scheduledModels = new List<PairAssetOptimizationWork>();
        var missingTextures = 0;
        var missingModels = 0;

        if (optimizeTextures)
        {
            var outputSettings = textureDownscaleService.CaptureXubc7OutputSettings();
            foreach (var target in targets.Textures)
            {
                if (skipTexture?.Invoke(target.Hash) == true)
                    continue;

                var outputPolicy = textureDownscaleService.ResolveXubc7OutputPolicy(outputSettings, target.GamePaths);
                var cachePath = fileCacheManager.GetCacheFilePath(target.Hash, "tex");
                var sourcePath = textureDerivedCacheService.GetPreferredPath(target.Hash, cachePath, outputPolicy);
                if (!textureDerivedCacheService.IsCompatibleSourcePath(target.Hash, sourcePath, outputPolicy)
                    || !File.Exists(sourcePath))
                {
                    missingTextures++;
                    continue;
                }

                if (!forceRebuild && HasPreferredTexture(target.Hash, sourcePath, target.GamePaths))
                    continue;

                if (forceRebuild)
                    textureDownscaleService.TryClearDownscaledTexture(target.Hash, deleteFile: true);

                var outputVersion = textureDownscaleService.GetOutputVersion(target.Hash);
                if (textureOptimizationService.ScheduleTexture(
                        target.Hash,
                        sourcePath,
                        target.GamePaths,
                        preserveOriginal: forceRebuild,
                        priority,
                        cancellationToken,
                        forceRebuild ? "manual pair reprocess" : "pair realization"))
                {
                    scheduledTextures.Add(new PairAssetOptimizationWork(target.Hash, outputVersion));
                }
            }
        }

        if (optimizeModels)
        {
            foreach (var target in targets.Models)
            {
                if (skipModel?.Invoke(target.Hash) == true)
                    continue;

                if (!TryGetSourcePath(target.Hash, "mdl", out var sourcePath))
                {
                    missingModels++;
                    continue;
                }

                var gamePath = SelectModelPath(target.GamePaths);
                if (!forceRebuild && HasPreferredModel(target.Hash, sourcePath, gamePath))
                    continue;

                if (forceRebuild)
                    modelDecimationService.TryClearDecimatedModel(target.Hash, deleteFile: true);

                var outputVersion = modelDecimationService.GetOutputVersion(target.Hash);
                var wasScheduled = forceRebuild
                    ? modelDecimationService.TryScheduleDecimationPreserveOriginal(
                        target.Hash,
                        sourcePath,
                        gamePath,
                        cancellationToken,
                        priority)
                    : modelDecimationService.TryScheduleDecimation(
                        target.Hash,
                        sourcePath,
                        gamePath,
                        cancellationToken,
                        priority);
                if (wasScheduled)
                    scheduledModels.Add(new PairAssetOptimizationWork(target.Hash, outputVersion));
            }
        }

        return new PairAssetOptimizationScheduleResult(
            scheduledTextures,
            scheduledModels,
            missingTextures,
            missingModels);
    }

    private bool TryGetSourcePath(string hash, string extension, out string path)
    {
        path = fileCacheManager.GetCacheFilePath(hash, extension);
        return File.Exists(path);
    }

    private bool HasPreferredTexture(string hash, string sourcePath, IReadOnlyList<string> gamePaths)
    {
        var preferredPath = textureDownscaleService.GetPreferredPath(hash, sourcePath, gamePaths, allowDownscale: true);
        return !string.Equals(preferredPath, sourcePath, StringComparison.OrdinalIgnoreCase)
            && File.Exists(preferredPath);
    }

    private bool HasPreferredModel(string hash, string sourcePath, string gamePath)
    {
        var preferredPath = modelDecimationService.GetPreferredPath(hash, sourcePath, gamePath);
        return !string.Equals(preferredPath, sourcePath, StringComparison.OrdinalIgnoreCase)
            && File.Exists(preferredPath);
    }

    private string SelectModelPath(IReadOnlyList<string> gamePaths)
        => gamePaths.FirstOrDefault(path => !modelDecimationService.IsDecimationAllowedForPath(path))
            ?? gamePaths.FirstOrDefault()
            ?? string.Empty;
}

/// <summary> one scheduled optimization and the output version observed before it started </summary>
public readonly record struct PairAssetOptimizationWork(string Hash, long OutputVersion);

/// <summary> optimization work scheduled from a complete pair asset set </summary>
public sealed class PairAssetOptimizationScheduleResult
{
    public PairAssetOptimizationScheduleResult(
        IReadOnlyList<PairAssetOptimizationWork> textureWork,
        IReadOnlyList<PairAssetOptimizationWork> modelWork,
        int missingTextureSources,
        int missingModelSources)
    {
        TextureWork = textureWork;
        ModelWork = modelWork;
        TextureHashes = textureWork.Select(static work => work.Hash).ToArray();
        ModelHashes = modelWork.Select(static work => work.Hash).ToArray();
        MissingTextureSources = missingTextureSources;
        MissingModelSources = missingModelSources;
    }

    public static PairAssetOptimizationScheduleResult Empty { get; } = new([], [], 0, 0);

    public IReadOnlyList<PairAssetOptimizationWork> TextureWork { get; }
    public IReadOnlyList<PairAssetOptimizationWork> ModelWork { get; }
    public IReadOnlyList<string> TextureHashes { get; }
    public IReadOnlyList<string> ModelHashes { get; }
    public int MissingTextureSources { get; }
    public int MissingModelSources { get; }
}

/// <summary> one hash and every game path that defines its optimization policy </summary>
public sealed record PairAssetOptimizationTarget(string Hash, IReadOnlyList<string> GamePaths);

/// <summary> complete texture and model targets collected from pair character data </summary>
public sealed record PairAssetOptimizationTargets(
    IReadOnlyList<PairAssetOptimizationTarget> Textures,
    IReadOnlyList<PairAssetOptimizationTarget> Models)
{
    internal static PairAssetOptimizationTargets Collect(CharacterData data, bool includeTextures, bool includeModels)
    {
        var textures = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var models = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var replacements in data.FileReplacements.Values)
        {
            foreach (var replacement in replacements)
            {
                if (string.IsNullOrWhiteSpace(replacement.Hash))
                    continue;

                AddReplacement(textures, models, replacement.Hash,
                    replacement.GamePaths.AsSpan(0, replacement.GamePaths.Length), includeTextures, includeModels);
            }
        }

        return BuildTargets(textures, models);
    }

    internal static PairAssetOptimizationTargets Collect(CharacterSyncSnapshot snapshot, bool includeTextures, bool includeModels)
    {
        Dictionary<string, HashSet<string>> textures = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, HashSet<string>> models = new(StringComparer.OrdinalIgnoreCase);
        foreach (var objectKind in PairTrackedObjectKinds.All)
        {
            foreach (NormalizedFileReplacement replacement in snapshot.GetFiles(PairChangeType.ModdedPaths, objectKind))
            {
                if (!string.IsNullOrWhiteSpace(replacement.Hash))
                    AddReplacement(textures, models, replacement.Hash, replacement.GamePaths.AsSpan(), includeTextures, includeModels);
            }
        }

        return BuildTargets(textures, models);
    }

    private static void AddReplacement(Dictionary<string, HashSet<string>> textures, Dictionary<string, HashSet<string>> models,
        string hash, ReadOnlySpan<string> gamePaths, bool includeTextures, bool includeModels)
    {
        foreach (string gamePath in gamePaths)
        {
            if (includeTextures)
                AddPath(textures, hash, gamePath);

            if (includeModels && AssetPathClassifier.IsModelPath(gamePath))
                AddPath(models, hash, gamePath);
        }

        if (includeTextures && gamePaths.Length == 0)
            AddPath(textures, hash, string.Empty);
    }

    private static PairAssetOptimizationTargets BuildTargets(Dictionary<string, HashSet<string>> textures,
        Dictionary<string, HashSet<string>> models)
    {
        return new PairAssetOptimizationTargets(
            BuildTargets(textures.Where(static pair => ContainsTexturePath(pair.Value))),
            BuildTargets(models));
    }

    private static bool ContainsTexturePath(HashSet<string> paths)
    {
        foreach (string path in paths)
        {
            if (AssetPathClassifier.IsTexturePath(path))
                return true;
        }

        return false;
    }

    private static void AddPath(Dictionary<string, HashSet<string>> targets, string hash, string gamePath)
    {
        if (!targets.TryGetValue(hash, out var paths))
            targets[hash] = paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        paths.Add(gamePath);
    }

    private static IReadOnlyList<PairAssetOptimizationTarget> BuildTargets(IEnumerable<KeyValuePair<string, HashSet<string>>> targets)
        => targets.Select(pair => new PairAssetOptimizationTarget(pair.Key, pair.Value.ToArray())).ToArray();
}
