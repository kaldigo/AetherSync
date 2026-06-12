using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.TextureCompression;

public sealed class TextureDownloadOptimizationService
{
    private readonly ILogger<TextureDownloadOptimizationService> _logger;
    private readonly FileCacheManager _fileCacheManager;
    private readonly TextureDerivedCacheService _derivedCacheService;
    private readonly TextureDownscaleService _downscaleService;

    public TextureDownloadOptimizationService(
        ILogger<TextureDownloadOptimizationService> logger,
        FileCacheManager fileCacheManager,
        TextureDerivedCacheService derivedCacheService,
        TextureDownscaleService downscaleService)
    {
        _logger = logger;
        _fileCacheManager = fileCacheManager;
        _derivedCacheService = derivedCacheService;
        _downscaleService = downscaleService;
    }

    public TextureDownloadOptimizationSession CreateSession(IEnumerable<FileReplacementData> replacements, bool scheduleTextures)
        => new(this, scheduleTextures ? BuildTextureLookup(replacements) : []);

    internal bool HasEnabledTextureProcessing
        => _downscaleService.HasEnabledTextureProcessing;

    internal IReadOnlyList<string> TrackStoredMaterial(string gamePath, string filePath)
        => _downscaleService.TrackStoredMaterial(gamePath, filePath);

    internal void ScheduleTexture(string hash, string filePath, string gamePath, CancellationToken token, string source, bool retryAfterActive = false)
    {
        if (!AssetPathClassifier.IsTexturePath(gamePath))
            return;

        var decision = _downscaleService.EvaluateScheduleDecision(hash, filePath, gamePath);
        if (decision.ShouldSchedule)
        {
            if (retryAfterActive)
                _downscaleService.ScheduleDownscaleAfterActive(hash, filePath, gamePath, token);
            else
                _downscaleService.ScheduleDownscale(hash, filePath, gamePath, token);

            return;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Skipping {Source} texture processing for {Hash}; {Reason} ({Decision})",
                source,
                hash,
                decision.Reason,
                decision.Kind);
        }
    }

    internal void ScheduleMaterialTextures(
        IReadOnlyList<string> texturePaths,
        IReadOnlyDictionary<string, List<TextureReference>> textureLookup,
        CancellationToken token)
    {
        if (texturePaths.Count == 0 || textureLookup.Count == 0)
            return;

        foreach (var texturePath in texturePaths)
        {
            if (!textureLookup.TryGetValue(TextureMapKindResolver.NormalizeLookupPath(texturePath), out var references))
                continue;

            foreach (var reference in references)
            {
                if (TryResolveTextureSourcePath(reference.Hash, out var sourcePath))
                    ScheduleTexture(reference.Hash, sourcePath, reference.GamePath, token, "material index", retryAfterActive: true);
            }
        }
    }

    private bool TryResolveTextureSourcePath(string hash, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(hash))
            return false;

        var cachePath = _fileCacheManager.GetCacheFilePath(hash, "tex");
        var preferredPath = _derivedCacheService.GetPreferredPath(hash, cachePath);
        if (!string.IsNullOrWhiteSpace(preferredPath) && File.Exists(preferredPath))
        {
            path = preferredPath;
            return true;
        }

        if (!File.Exists(cachePath))
            return false;

        path = cachePath;
        return true;
    }

    private static Dictionary<string, List<TextureReference>> BuildTextureLookup(IEnumerable<FileReplacementData> replacements)
    {
        Dictionary<string, List<TextureReference>> lookup = new(StringComparer.OrdinalIgnoreCase);
        foreach (var replacement in replacements)
        {
            if (string.IsNullOrWhiteSpace(replacement.Hash))
                continue;

            foreach (var gamePath in replacement.GamePaths ?? [])
            {
                if (!AssetPathClassifier.IsTexturePath(gamePath))
                    continue;

                var normalizedPath = TextureMapKindResolver.NormalizeLookupPath(gamePath);
                if (string.IsNullOrEmpty(normalizedPath))
                    continue;

                if (!lookup.TryGetValue(normalizedPath, out var references))
                    lookup[normalizedPath] = references = [];

                if (!references.Any(reference => string.Equals(reference.Hash, replacement.Hash, StringComparison.OrdinalIgnoreCase)))
                    references.Add(new TextureReference(replacement.Hash, gamePath));
            }
        }

        return lookup;
    }

    internal readonly record struct TextureReference(string Hash, string GamePath);
}

public sealed class TextureDownloadOptimizationSession
{
    private readonly TextureDownloadOptimizationService _service;
    private readonly IReadOnlyDictionary<string, List<TextureDownloadOptimizationService.TextureReference>> _textureLookup;

    internal TextureDownloadOptimizationSession(
        TextureDownloadOptimizationService service,
        IReadOnlyDictionary<string, List<TextureDownloadOptimizationService.TextureReference>> textureLookup)
    {
        _service = service;
        _textureLookup = textureLookup;
    }

    private bool IsActive => _textureLookup.Count > 0;

    public void ScheduleTexture(string hash, string filePath, string gamePath, CancellationToken token, string source)
    {
        if (IsActive && _service.HasEnabledTextureProcessing)
            _service.ScheduleTexture(hash, filePath, gamePath, token, source);
    }

    public void TrackStoredFile(string hash, string filePath, string gamePath, CancellationToken token)
    {
        if (!IsActive || !_service.HasEnabledTextureProcessing)
            return;

        var materialTextures = _service.TrackStoredMaterial(gamePath, filePath);

        _service.ScheduleTexture(hash, filePath, gamePath, token, "queued");
        _service.ScheduleMaterialTextures(materialTextures, _textureLookup, token);
    }
}
