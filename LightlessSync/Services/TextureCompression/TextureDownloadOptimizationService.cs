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
        => new(this, replacements, scheduleTextures, priority, xubc7OutputPolicies);

    internal Dictionary<string, Xubc7TextureOutputPolicy> ResolveXubc7OutputPolicies(
        IEnumerable<FileReplacementData> replacements,
        bool allowDownscale,
        IReadOnlySet<string>? originalTextureHashes = null)
        => _downscaleService.ResolveXubc7OutputPolicies(replacements, allowDownscale, originalTextureHashes);

    internal bool HasEnabledTextureProcessing
        => _downscaleService.HasEnabledTextureProcessing;

    internal IReadOnlyList<string> TrackStoredMaterial(string gamePath, string filePath)
        => _downscaleService.TrackStoredMaterial(gamePath, filePath);

    internal bool TryTrackCachedMaterial(string hash, string gamePath)
    {
        string? path = _fileCacheManager.GetFileCacheByHash(hash)?.ResolvedFilepath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return false;
        TrackStoredMaterial(gamePath, path);
        return true;
    }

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
        string source,
        TextureDownscaleService.DownloadCompression? download = null)
    {
        if (!AssetPathClassifier.IsTexturePath(gamePath))
            return;

        var decision = _downscaleService.EvaluateScheduleDecision(hash, filePath, gamePath, mapKindOverride);
        if (decision.ShouldSchedule)
        {
            if (download is not null)
            {
                download.Schedule(hash, filePath, gamePath, decision.MapKind, priority, token);
                return;
            }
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

    internal bool TryResolveTextureSourcePath(string hash, Xubc7TextureOutputPolicy policy, out string path)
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

    internal static Dictionary<string, List<string>> BuildTextureLookup(
        IEnumerable<FileReplacementData> replacements, out Dictionary<string, string[]> texturePathsByHash)
    {
        Dictionary<string, List<string>> lookup = new(StringComparer.OrdinalIgnoreCase);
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

                if (!references.Contains(replacement.Hash, StringComparer.OrdinalIgnoreCase))
                    references.Add(replacement.Hash);
            }
        }

        texturePathsByHash = pathsByHash.ToDictionary(static entry => entry.Key, static entry => entry.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
        return lookup;
    }

    internal void SchedulePendingTexture(
        PendingTextureReference pending,
        Xubc7TextureOutputPolicy policy,
        AssetProcessingPriority priority,
        CancellationToken token,
        TextureDownscaleService.DownloadCompression? download = null)
    {
        var sourcePath = TryResolveTextureSourcePath(pending.Hash, policy, out var resolvedPath)
            ? resolvedPath
            : pending.FilePath;
        if (!_derivedCacheService.IsCompatibleSourcePath(pending.Hash, sourcePath, policy))
            return;

        var (gamePath, mapKind) = ResolvePendingMapKind(pending, sourcePath);
        ScheduleTexture(pending.Hash, sourcePath, gamePath, mapKind, priority, token, pending.Source, download);
    }

    internal TextureDownscaleService.DownloadCompression? TryBeginDownload(string hash, string[] paths, CancellationToken token)
    {
        var (gamePath, mapKind) = ResolveDownloadMapKind(hash, paths);
        return _downscaleService.TryBeginDownloadCompression(hash, gamePath, mapKind, token);
    }

    internal (string GamePath, TextureMapKind MapKind) ResolveDownloadMapKind(string hash, string[] paths)
    {
        var path = _fileCacheManager.GetCacheFilePath(hash, "tex");
        return ResolvePendingMapKind(new PendingTextureReference(hash, path, "download", paths), path);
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

    internal readonly record struct PendingTextureReference(string Hash, string FilePath, string Source, string[] GamePaths)
    {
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

    }
}

public sealed class TextureDownloadOptimizationSession
{
    private readonly TextureDownloadOptimizationService _service;
    private readonly IReadOnlyDictionary<string, List<string>> _textureLookup;
    private readonly AssetProcessingPriority _priority;
    private readonly IReadOnlyDictionary<string, Xubc7TextureOutputPolicy> _xubc7OutputPolicies;
    private readonly IReadOnlyDictionary<string, string[]> _texturePathsByHash;
    private readonly ConcurrentDictionary<string, TextureDownloadOptimizationService.PendingTextureReference> _pendingTextures = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _pendingMaterials = new(StringComparer.OrdinalIgnoreCase);

    internal TextureDownloadOptimizationSession(
        TextureDownloadOptimizationService service,
        IEnumerable<FileReplacementData> replacements,
        bool scheduleTextures,
        AssetProcessingPriority priority,
        IReadOnlyDictionary<string, Xubc7TextureOutputPolicy>? xubc7OutputPolicies)
    {
        _service = service;
        _priority = priority;
        Dictionary<string, string[]> texturePathsByHash = new(StringComparer.OrdinalIgnoreCase);
        _textureLookup = scheduleTextures
            ? TextureDownloadOptimizationService.BuildTextureLookup(replacements, out texturePathsByHash)
            : new Dictionary<string, List<string>>();
        _texturePathsByHash = texturePathsByHash;
        _xubc7OutputPolicies = xubc7OutputPolicies
            ?? (IsActive ? service.ResolveXubc7OutputPolicies(replacements, scheduleTextures) : new Dictionary<string, Xubc7TextureOutputPolicy>());
        if (!IsActive)
            return;

        foreach (FileReplacementData replacement in replacements)
        {
            string? materialPath = replacement.GamePaths?.FirstOrDefault(TextureMaterialLookupService.IsMaterialPath);
            if (materialPath is not null && !string.IsNullOrWhiteSpace(replacement.Hash)
                && !service.TryTrackCachedMaterial(replacement.Hash, materialPath))
                _pendingMaterials.TryAdd(replacement.Hash, 0);
        }
    }

    private bool IsActive => _textureLookup.Count > 0;

    public void ScheduleTexture(string hash, string filePath, string gamePath, CancellationToken token, string source)
    {
        if (!token.IsCancellationRequested && IsActive && _service.HasEnabledTextureProcessing && AssetPathClassifier.IsTexturePath(gamePath))
        {
            AddPendingTexture(hash, filePath, source);
            FlushReady(token);
        }
    }

    public void ScheduleDerivedTexture(string hash, string filePath, CancellationToken token, string source)
    {
        if (token.IsCancellationRequested || !IsActive || !_service.HasEnabledTextureProcessing)
            return;
        AddPendingTexture(hash, filePath, source);
        FlushReady(token);
    }

    public void TrackStoredFile(string hash, string filePath, string gamePath, CancellationToken token)
        => TrackStoredFile(hash, filePath, gamePath, token, null);

    internal TextureDownscaleService.DownloadCompression? TryBeginDownload(string hash, CancellationToken token)
        => IsActive && _pendingMaterials.IsEmpty && _texturePathsByHash.TryGetValue(hash, out var paths)
            ? _service.TryBeginDownload(hash, paths, token) : null;

    internal bool CanReplaceOriginal(string hash, TextureDownscaleService.DownloadCompression download)
        => download.CanReplaceOriginal(hash) && IsActive && _pendingMaterials.IsEmpty
            && _texturePathsByHash.TryGetValue(hash, out var paths)
            && download.MatchesSelection(_service.ResolveDownloadMapKind(hash, paths));

    internal void TrackStoredFile(string hash, string filePath, string gamePath, CancellationToken token,
        TextureDownscaleService.DownloadCompression? download)
    {
        if (token.IsCancellationRequested || !IsActive || !_service.HasEnabledTextureProcessing)
            return;

        var materialTextures = _service.TrackStoredMaterial(gamePath, filePath);

        if (AssetPathClassifier.IsTexturePath(gamePath))
        {
            if (download is not null && _pendingMaterials.IsEmpty && _texturePathsByHash.TryGetValue(hash, out var paths))
            {
                _pendingTextures.TryRemove(hash, out _);
                SchedulePendingTexture(new(hash, filePath, "queued", paths), token, download);
            }
            else
                AddPendingTexture(hash, filePath, "queued");
        }
        foreach (string texturePath in materialTextures)
        {
            if (!_textureLookup.TryGetValue(TextureMapKindResolver.NormalizeLookupPath(texturePath), out var references))
                continue;

            foreach (string textureHash in references)
            {
                Xubc7TextureOutputPolicy policy = _xubc7OutputPolicies.TryGetValue(textureHash, out var outputPolicy)
                    ? outputPolicy : Xubc7TextureOutputPolicy.Full;
                if (_service.TryResolveTextureSourcePath(textureHash, policy, out string sourcePath))
                    AddPendingTexture(textureHash, sourcePath, "material index");
            }
        }

        if (TextureMaterialLookupService.IsMaterialPath(gamePath))
            _pendingMaterials.TryRemove(hash, out _);
        FlushReady(token);
    }

    private void FlushReady(CancellationToken token)
    {
        if (_pendingMaterials.IsEmpty)
            Flush(token);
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

            SchedulePendingTexture(pending, token);
        }
    }

    private void SchedulePendingTexture(TextureDownloadOptimizationService.PendingTextureReference pending,
        CancellationToken token, TextureDownscaleService.DownloadCompression? download = null)
    {
        var policy = _xubc7OutputPolicies.TryGetValue(pending.Hash, out var outputPolicy)
            ? outputPolicy : Xubc7TextureOutputPolicy.Full;
        _service.SchedulePendingTexture(pending, policy, _priority, token, download);
    }

    private void AddPendingTexture(string hash, string filePath, string source)
    {
        if (!_texturePathsByHash.TryGetValue(hash, out string[]? paths))
            return;
        TextureDownloadOptimizationService.PendingTextureReference pending = new(hash, filePath, source, paths);
        _pendingTextures.AddOrUpdate(hash, pending, (_, existing) => pending with
        {
            FilePath = File.Exists(filePath) ? filePath : existing.FilePath,
            Source = string.Equals(existing.Source, source, StringComparison.OrdinalIgnoreCase) ? source : "session",
        });
    }
}
