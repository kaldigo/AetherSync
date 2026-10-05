using System.Collections.Concurrent;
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

    public TextureDownloadOptimizationSession CreateSession(
        IEnumerable<FileReplacementData> replacements,
        bool scheduleTextures,
        AssetProcessingPriority priority = AssetProcessingPriority.Background,
        IReadOnlyDictionary<string, Xubc7TextureOutputPolicy>? xubc7OutputPolicies = null)
    {
        Dictionary<string, string[]> texturePathsByHash = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<TextureReference>> textureLookup = scheduleTextures
            ? BuildTextureLookup(replacements, out texturePathsByHash)
            : [];
        return new TextureDownloadOptimizationSession(this, textureLookup, priority,
            xubc7OutputPolicies ?? (textureLookup.Count > 0 ? ResolveXubc7OutputPolicies(replacements, scheduleTextures) : []),
            texturePathsByHash);
    }

    internal Dictionary<string, Xubc7TextureOutputPolicy> ResolveXubc7OutputPolicies(
        IEnumerable<FileReplacementData> replacements,
        bool allowDownscale,
        IReadOnlySet<string>? originalTextureHashes = null)
        => _downscaleService.ResolveXubc7OutputPolicies(replacements, allowDownscale, originalTextureHashes);

    internal bool HasEnabledTextureProcessing
        => _downscaleService.HasEnabledTextureProcessing;

    internal IReadOnlyList<string> TrackStoredMaterial(string gamePath, string filePath)
        => _downscaleService.TrackStoredMaterial(gamePath, filePath);

    internal bool ScheduleTexture(
        string hash,
        string filePath,
        IReadOnlyCollection<string> gamePaths,
        bool preserveOriginal,
        AssetProcessingPriority priority,
        CancellationToken token,
        string source)
    {
        PendingTextureReference? pending = PendingTextureReference.Create(hash, filePath, gamePaths, source);

        if (pending is null)
            return false;

        var (selectedGamePath, mapKind) = ResolvePendingMapKind(pending.Value, filePath);
        var decision = _downscaleService.EvaluateScheduleDecision(hash, filePath, selectedGamePath, mapKind);
        if (!decision.ShouldSchedule)
            return false;

        _downscaleService.ScheduleDownscale(hash, filePath, selectedGamePath, decision.MapKind, preserveOriginal, token, priority);
        return true;
    }

    private void ScheduleTexture(
        string hash,
        string filePath,
        string gamePath,
        TextureMapKind? mapKindOverride,
        AssetProcessingPriority priority,
        CancellationToken token,
        string source)
    {
        if (!AssetPathClassifier.IsTexturePath(gamePath))
            return;

        var decision = _downscaleService.EvaluateScheduleDecision(hash, filePath, gamePath, mapKindOverride);
        if (decision.ShouldSchedule)
        {
            _downscaleService.ScheduleDownscale(
                hash,
                filePath,
                gamePath,
                decision.MapKind,
                token,
                priority);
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

    internal void AddMaterialTextureCandidates(
        IReadOnlyList<string> texturePaths,
        IReadOnlyDictionary<string, List<TextureReference>> textureLookup,
        ConcurrentDictionary<string, PendingTextureReference> pendingTextures,
        IReadOnlyDictionary<string, Xubc7TextureOutputPolicy> xubc7OutputPolicies)
    {
        if (texturePaths.Count == 0 || textureLookup.Count == 0)
            return;

        foreach (var texturePath in texturePaths)
        {
            if (!textureLookup.TryGetValue(TextureMapKindResolver.NormalizeLookupPath(texturePath), out var references))
                continue;

            foreach (var reference in references)
            {
                var policy = xubc7OutputPolicies.TryGetValue(reference.Hash, out var outputPolicy)
                    ? outputPolicy
                    : Xubc7TextureOutputPolicy.Full;
                if (TryResolveTextureSourcePath(reference.Hash, policy, out var sourcePath))
                    AddPendingTexture(pendingTextures, reference.Hash, sourcePath, reference.GamePath, "material index");
            }
        }
    }

    private bool TryResolveTextureSourcePath(string hash, Xubc7TextureOutputPolicy policy, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(hash))
            return false;

        var cachePath = _fileCacheManager.GetCacheFilePath(hash, "tex");
        var preferredPath = _derivedCacheService.GetPreferredPath(hash, cachePath, policy);
        if (!string.IsNullOrWhiteSpace(preferredPath)
            && _derivedCacheService.IsCompatibleSourcePath(hash, preferredPath, policy) && File.Exists(preferredPath))
        {
            path = preferredPath;
            return true;
        }

        if (!File.Exists(cachePath))
            return false;

        path = cachePath;
        return true;
    }

    private static Dictionary<string, List<TextureReference>> BuildTextureLookup(
        IEnumerable<FileReplacementData> replacements, out Dictionary<string, string[]> texturePathsByHash)
    {
        Dictionary<string, List<TextureReference>> lookup = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, HashSet<string>> pathsByHash = new(StringComparer.OrdinalIgnoreCase);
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

                if (!pathsByHash.TryGetValue(replacement.Hash, out var hashPaths))
                    pathsByHash[replacement.Hash] = hashPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                hashPaths.Add(gamePath);

                if (!lookup.TryGetValue(normalizedPath, out var references))
                    lookup[normalizedPath] = references = [];

                if (!references.Any(reference => string.Equals(reference.Hash, replacement.Hash, StringComparison.OrdinalIgnoreCase)))
                    references.Add(new TextureReference(replacement.Hash, gamePath));
            }
        }

        texturePathsByHash = pathsByHash.ToDictionary(static entry => entry.Key, static entry => entry.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
        return lookup;
    }

    internal void SchedulePendingTexture(
        PendingTextureReference pending,
        Xubc7TextureOutputPolicy policy,
        AssetProcessingPriority priority,
        CancellationToken token)
    {
        var sourcePath = TryResolveTextureSourcePath(pending.Hash, policy, out var resolvedPath)
            ? resolvedPath
            : pending.FilePath;
        if (!_derivedCacheService.IsCompatibleSourcePath(pending.Hash, sourcePath, policy))
            return;

        var (gamePath, mapKind) = ResolvePendingMapKind(pending, sourcePath);
        ScheduleTexture(pending.Hash, sourcePath, gamePath, mapKind, priority, token, pending.Source);
    }

    private (string GamePath, TextureMapKind MapKind) ResolvePendingMapKind(PendingTextureReference pending, string sourcePath)
    {
        var selectedPath = pending.GamePaths.FirstOrDefault() ?? string.Empty;
        var selectedKind = TextureMapKind.Unknown;
        var hasUnknownKind = false;

        foreach (var gamePath in pending.GamePaths)
        {
            var kind = _downscaleService.DetermineMapKind(gamePath, sourcePath);
            if (kind == TextureMapKind.Unknown)
            {
                hasUnknownKind = true;
                continue;
            }

            if (selectedKind == TextureMapKind.Unknown)
            {
                selectedPath = gamePath;
                selectedKind = kind;
                continue;
            }

            if (selectedKind != kind)
                return (sourcePath, TextureMapKind.Unknown);
        }

        if (hasUnknownKind && pending.GamePaths.Length > 1)
            return (sourcePath, TextureMapKind.Unknown);

        return (selectedPath, selectedKind);
    }

    internal void AddPendingTexture(
        ConcurrentDictionary<string, PendingTextureReference> pendingTextures,
        string hash,
        string filePath,
        string gamePath,
        string source)
    {
        if (!AssetPathClassifier.IsTexturePath(gamePath))
            return;

        var pending = PendingTextureReference.Create(hash, filePath, gamePath, source);
        pendingTextures.AddOrUpdate(hash, pending, (_, existing) => existing.Add(filePath, gamePath, source));
    }

    internal readonly record struct TextureReference(string Hash, string GamePath);
    internal readonly record struct PendingTextureReference(string Hash, string FilePath, string Source, string[] GamePaths)
    {
        public static PendingTextureReference Create(string hash, string filePath, string gamePath, string source)
            => new(hash, filePath, source, [gamePath]);

        public static PendingTextureReference? Create(string hash, string filePath, IReadOnlyCollection<string> gamePaths, string source)
        {
            string? firstPath = null;
            HashSet<string>? seen = null;
            List<string>? paths = null;
            foreach (string gamePath in gamePaths)
            {
                if (!AssetPathClassifier.IsTexturePath(gamePath))
                    continue;

                if (firstPath is null)
                {
                    firstPath = gamePath;
                    continue;
                }

                seen ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase) { firstPath };
                if (seen.Add(gamePath))
                    (paths ??= [firstPath]).Add(gamePath);
            }

            return firstPath is null ? null : new PendingTextureReference(hash, filePath, source, paths?.ToArray() ?? [firstPath]);
        }

        public PendingTextureReference Add(string filePath, string gamePath, string source)
        {
            var paths = GamePaths.Any(path => string.Equals(path, gamePath, StringComparison.OrdinalIgnoreCase))
                ? GamePaths
                : [.. GamePaths, gamePath];
            var sourceLabel = string.Equals(Source, source, StringComparison.OrdinalIgnoreCase)
                ? Source
                : "session";
            var selectedPath = string.Equals(FilePath, filePath, StringComparison.Ordinal) || File.Exists(filePath) ? filePath : FilePath;
            return new PendingTextureReference(Hash, selectedPath, sourceLabel, paths);
        }
    }
}

public sealed class TextureDownloadOptimizationSession
{
    private readonly TextureDownloadOptimizationService _service;
    private readonly IReadOnlyDictionary<string, List<TextureDownloadOptimizationService.TextureReference>> _textureLookup;
    private readonly AssetProcessingPriority _priority;
    private readonly IReadOnlyDictionary<string, Xubc7TextureOutputPolicy> _xubc7OutputPolicies;
    private readonly IReadOnlyDictionary<string, string[]> _texturePathsByHash;
    private readonly ConcurrentDictionary<string, TextureDownloadOptimizationService.PendingTextureReference> _pendingTextures = new(StringComparer.OrdinalIgnoreCase);

    internal TextureDownloadOptimizationSession(
        TextureDownloadOptimizationService service,
        IReadOnlyDictionary<string, List<TextureDownloadOptimizationService.TextureReference>> textureLookup,
        AssetProcessingPriority priority,
        IReadOnlyDictionary<string, Xubc7TextureOutputPolicy> xubc7OutputPolicies,
        IReadOnlyDictionary<string, string[]> texturePathsByHash)
    {
        _service = service;
        _textureLookup = textureLookup;
        _priority = priority;
        _xubc7OutputPolicies = xubc7OutputPolicies;
        _texturePathsByHash = texturePathsByHash;
    }

    private bool IsActive => _textureLookup.Count > 0;

    public void ScheduleTexture(string hash, string filePath, string gamePath, CancellationToken token, string source)
    {
        if (!token.IsCancellationRequested && IsActive && _service.HasEnabledTextureProcessing)
            AddPendingTexture(hash, filePath, gamePath, source);
    }

    public void ScheduleDerivedTexture(string hash, string filePath, CancellationToken token, string source)
    {
        if (token.IsCancellationRequested || !IsActive || !_service.HasEnabledTextureProcessing
            || !_texturePathsByHash.TryGetValue(hash, out var gamePaths))
            return;

        TextureDownloadOptimizationService.PendingTextureReference pending = new(hash, filePath, source, gamePaths);
        _pendingTextures.AddOrUpdate(hash, pending, (_, existing) => pending with
        {
            FilePath = File.Exists(filePath) ? filePath : existing.FilePath,
            Source = string.Equals(existing.Source, source, StringComparison.OrdinalIgnoreCase) ? source : "session",
        });
    }

    public void TrackStoredFile(string hash, string filePath, string gamePath, CancellationToken token)
    {
        if (token.IsCancellationRequested || !IsActive || !_service.HasEnabledTextureProcessing)
            return;

        var materialTextures = _service.TrackStoredMaterial(gamePath, filePath);

        AddPendingTexture(hash, filePath, gamePath, "queued");
        _service.AddMaterialTextureCandidates(materialTextures, _textureLookup, _pendingTextures, _xubc7OutputPolicies);
    }

    public void Flush(CancellationToken token)
    {
        if (token.IsCancellationRequested || !IsActive || !_service.HasEnabledTextureProcessing || _pendingTextures.Count == 0)
            return;

        foreach (var hash in _pendingTextures.SnapshotKeys())
        {
            if (token.IsCancellationRequested)
                return;

            if (!_pendingTextures.TryRemove(hash, out var pending))
                continue;

            var policy = _xubc7OutputPolicies.TryGetValue(hash, out var outputPolicy)
                ? outputPolicy
                : Xubc7TextureOutputPolicy.Full;
            _service.SchedulePendingTexture(pending, policy, _priority, token);
        }
    }

    private void AddPendingTexture(string hash, string filePath, string gamePath, string source)
    {
        _service.AddPendingTexture(_pendingTextures, hash, filePath, gamePath, source);
    }
}
