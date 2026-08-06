using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> default apply asset resolver for modded dictionary and forbidden hash decisions </summary>
internal sealed class PairAssetResolver
{
    private readonly ILogger _logger;
    private readonly FileCacheManager _fileDbManager;
    private readonly FileDownloadManager _downloadManager;
    private readonly TextureDerivedCacheService _textureDerivedCacheService;
    private readonly TextureDownscaleService _textureDownscaleService;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly PairAssetResolutionScheduler _scheduler;
    private readonly LightlessConfigService _configService;
    private readonly Func<string, string, bool> _shouldUseOriginalAsset;

    public PairAssetResolver(
        ILogger logger,
        FileCacheManager fileDbManager,
        FileDownloadManager downloadManager,
        TextureDerivedCacheService textureDerivedCacheService,
        TextureDownscaleService textureDownscaleService,
        ModelDecimationService modelDecimationService,
        PairAssetResolutionScheduler scheduler,
        LightlessConfigService configService,
        Func<string, string, bool> shouldUseOriginalAsset)
    {
        _logger = logger;
        _fileDbManager = fileDbManager;
        _downloadManager = downloadManager;
        _textureDerivedCacheService = textureDerivedCacheService;
        _textureDownscaleService = textureDownscaleService;
        _modelDecimationService = modelDecimationService;
        _scheduler = scheduler;
        _configService = configService;
        _shouldUseOriginalAsset = shouldUseOriginalAsset;
    }

    public PairAssetResolutionSession CreateResolutionSession(Guid applicationBase, PairModApplyState modApplyState)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairAssetPlan);
        var stopwatch = OperationTimingProfile.StartStopwatch();
        var workItemsByGamePath = new Dictionary<string, PairAssetResolutionWorkItem>(StringComparer.OrdinalIgnoreCase);
        var sequence = 0;

        foreach (var (objectKind, replacements) in modApplyState.FileReplacements)
        {
            foreach (var replacement in replacements)
            {
                if (replacement is null)
                {
                    continue;
                }

                var fileSwapPath = replacement.FileSwapPath ?? string.Empty;
                var hash = replacement.Hash ?? string.Empty;
                string? firstGamePath = null;
                HashSet<string>? seenPaths = null;

                foreach (var gamePath in replacement.GamePaths ?? [])
                {
                    if (string.IsNullOrWhiteSpace(gamePath))
                    {
                        continue;
                    }

                    if (firstGamePath is null)
                    {
                        firstGamePath = gamePath;
                    }
                    else
                    {
                        seenPaths ??= new HashSet<string>([firstGamePath], StringComparer.OrdinalIgnoreCase);
                        if (!seenPaths.Add(gamePath))
                        {
                            continue;
                        }
                    }

                    if (_configService.Current.BlockCharacterLegacyShpk
                        && Path.GetFileName(gamePath).Equals("characterlegacy.shpk", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var status = !string.IsNullOrWhiteSpace(fileSwapPath)
                        ? PairAssetResolutionStatus.Resolved
                        : string.IsNullOrWhiteSpace(hash)
                            ? PairAssetResolutionStatus.Invalid
                            : PairAssetResolutionStatus.Pending;

                    workItemsByGamePath[gamePath] = new PairAssetResolutionWorkItem(
                        ++sequence,
                        objectKind,
                        gamePath,
                        hash,
                        fileSwapPath,
                        status);
                }
            }
        }

        var workItems = workItemsByGamePath.Values
            .OrderBy(static item => item.Sequence)
            .ToList();

        var session = new PairAssetResolutionSession(applicationBase, workItems);

        _logger.LogDebug(
            "[BASE-{appBase}] Prepared asset resolution plan in {time}ms, work items: {count}, hashes: {hashCount}",
            applicationBase,
            stopwatch.ElapsedMilliseconds,
            workItems.Count,
            session.DownloadRepresentativesByHash.Count);

        return session;
    }

    public async Task<PairAssetResolutionResult> RealizePendingAsync(PairAssetResolutionSession session, CancellationToken token)
    {
        var stopwatch = OperationTimingProfile.StartStopwatch();
        var run = new ResolutionRunState();

        try
        {
            var pendingGroups = session.WorkItemsByHash.Values
                .Where(static group => group.Exists(static item => item.NeedsResolution))
                .ToList();

            foreach (var item in session.HashlessWorkItems)
            {
                if (!item.NeedsResolution)
                {
                    continue;
                }

                session.SetWorkItemState(item, PairAssetResolutionStatus.Invalid, string.Empty);
            }

            if (pendingGroups.Count > 0)
            {
                await _scheduler.RunAsync(
                    pendingGroups,
                    static group => group[0].Hash,
                    group => ResolveGroup(session, group, run, token),
                    token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _logger.LogDebug("[BASE-{appBase}] Asset resolution canceled", session.ApplicationBase);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[BASE-{appBase}] Something went wrong during asset realization", session.ApplicationBase);
        }

        if (run.HasCacheChanges)
        {
            _fileDbManager.RequestCheckpoint();
        }

        var result = BuildResolutionSnapshot(session);
        if (run.MissingHashes.Count > 0 || run.ForbiddenHashes.Count > 0)
        {
            _logger.LogDebug(
                "[BASE-{appBase}] Unresolved hash summary: missing={missingCount}, forbidden={forbiddenCount}",
                session.ApplicationBase,
                run.MissingHashes.Count,
                run.ForbiddenHashes.Count);
        }

        _logger.LogDebug(
            "[BASE-{appBase}] Realized asset plan in {time}ms, missing files: {count}, total files: {total}",
            session.ApplicationBase,
            stopwatch.ElapsedMilliseconds,
            result.MissingFiles.Count,
            session.ResolvedModdedPaths.Count);

        return result;
    }

    private void ResolveGroup(
        PairAssetResolutionSession session,
        List<PairAssetResolutionWorkItem> group,
        ResolutionRunState run,
        CancellationToken token)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairAssetResolutionWorker);
        var hash = group[0].Hash;
        var hashState = session.PassCache.GetHashResolutionState(hash);
        hashState.BeginResolutionPass();
        var sourcePath = ResolveGroupSourcePath(session.PassCache, hashState, hash, group, run);

        foreach (var item in group)
        {
            if (!item.NeedsResolution)
            {
                continue;
            }

            token.ThrowIfCancellationRequested();
            var itemSourcePath = sourcePath;
            if (string.IsNullOrWhiteSpace(itemSourcePath))
            {
                hashState.UpdateSourcePath(string.Empty);
                if (!TryResolveDerivedTexturePath(hash, item, out itemSourcePath)
                    && !TryResolveActualCachePath(hashState, hash, item, out itemSourcePath))
                {
                    MarkUnresolvedItem(session, item, run);
                    continue;
                }

                sourcePath = itemSourcePath;
                hashState.UpdateSourcePath(itemSourcePath);
            }

            string resolvedPath;
            bool isMissing;
            using (LightlessProfiler.Measure(ProfileZone.PairAssetPreferredPath))
            {
                resolvedPath = ResolvePreferredPath(session.PassCache, hashState, hash, itemSourcePath, item, out isMissing);
            }

            if (isMissing
                && TryResolveActualCachePath(hashState, hash, item, out var fallbackPath)
                && !string.Equals(fallbackPath, itemSourcePath, StringComparison.OrdinalIgnoreCase))
            {
                sourcePath = fallbackPath;
                hashState.UpdateSourcePath(fallbackPath);
                using (LightlessProfiler.Measure(ProfileZone.PairAssetFallbackPath))
                {
                    resolvedPath = ResolvePreferredPath(session.PassCache, hashState, hash, fallbackPath, item, out isMissing);
                }
            }

            if (isMissing)
            {
                MarkUnresolvedItem(session, item, run);
                continue;
            }

            TrackMaterialIfNeeded(item, resolvedPath);
            session.SetWorkItemState(item, PairAssetResolutionStatus.Resolved, resolvedPath);
        }
    }

    private string ResolveGroupSourcePath(
        PairAssetResolutionPassCache passCache,
        PairAssetHashResolutionState hashState,
        string hash,
        List<PairAssetResolutionWorkItem> group,
        ResolutionRunState run)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairAssetSourceLookup);
        var fileCache = GetCachedFileCacheByHash(passCache, hashState, hash);
        var sourcePath = ResolveSourcePath(hashState, fileCache);

        if (!RequiresExtensionMigration(fileCache))
        {
            hashState.UpdateSourcePath(sourcePath);
            return sourcePath;
        }

        var extension = group.Find(static item => item.NeedsResolution)?.GamePathExtensionWithoutDot
            ?? string.Empty;

        run.MarkMigrationChange();
        fileCache = _fileDbManager.MigrateFileHashToExtension(fileCache, extension);
        passCache.UpdatePrimaryFileCache(hash, fileCache);
        sourcePath = fileCache.ResolvedFilepath;
        hashState.UpdateSourcePath(sourcePath);
        return sourcePath;
    }

    private static string ResolveSourcePath(PairAssetHashResolutionState hashState, FileCacheEntity? fileCache)
        => hashState.TryGetLiveSourcePath(out var sourcePath)
            ? sourcePath
            : fileCache?.ResolvedFilepath ?? string.Empty;

    private static bool RequiresExtensionMigration([NotNullWhen(true)] FileCacheEntity? fileCache)
        => fileCache is { IsCacheEntry: true }
        && !string.IsNullOrWhiteSpace(fileCache.ResolvedFilepath)
        && string.IsNullOrEmpty(Path.GetExtension(fileCache.ResolvedFilepath));

    private static PairAssetResolutionResult BuildResolutionSnapshot(PairAssetResolutionSession session)
        => new(
            session.CreateMissingCriticalReplacementSnapshot(),
            session.GetMissingCriticalModCount(),
            0,
            session.GetMissingForbiddenModCount(),
            session.GetMissingInvalidModCount());

    private void MarkUnresolvedItem(
        PairAssetResolutionSession session,
        PairAssetResolutionWorkItem item,
        ResolutionRunState run)
    {
        if (_downloadManager.IsForbiddenHash(item.Hash))
        {
            session.SetWorkItemState(item, PairAssetResolutionStatus.Forbidden, string.Empty);
            run.ForbiddenHashes.TryAdd(item.Hash, 1);
            return;
        }

        EnsureHashCanBeRedownloaded(session.PassCache, item.Hash, run);
        session.SetWorkItemState(item, PairAssetResolutionStatus.Missing, string.Empty);
        run.MissingHashes.TryAdd(item.Hash, 1);
    }

    private FileCacheEntity? GetCachedFileCacheByHash(
        PairAssetResolutionPassCache passCache,
        PairAssetHashResolutionState hashState,
        string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return null;
        }

        if (passCache.PrimaryFileCacheByHash.TryGetValue(hash, out var cached))
        {
            if (hashState.PathExists(cached.ResolvedFilepath))
            {
                return cached;
            }

            passCache.PrimaryFileCacheByHash.TryRemove(hash, out _);
        }

        var fileCache = _fileDbManager.GetFileCacheByHash(hash);
        if (fileCache is not null)
        {
            passCache.PrimaryFileCacheByHash[hash] = fileCache;
        }

        return fileCache;
    }

    private IReadOnlyList<FileCacheEntity> GetCachedAllFileCachesByHash(PairAssetResolutionPassCache passCache, string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return Array.Empty<FileCacheEntity>();
        }

        return passCache.AllFileCachesByHash.GetOrAdd(
            hash,
            static (resolvedHash, manager) => manager.GetAllFileCachesByHash(resolvedHash, validate: false),
            _fileDbManager);
    }

    private string ResolvePreferredPath(
        PairAssetResolutionPassCache passCache,
        PairAssetHashResolutionState hashState,
        string hash,
        string originalPath,
        PairAssetResolutionWorkItem item,
        out bool isMissing)
    {
        isMissing = false;

        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(originalPath))
        {
            return originalPath;
        }

        var useOriginalAsset = _shouldUseOriginalAsset(hash, item.GamePath);
        var preferredPathKey = BuildPreferredResolvedPathKey(item, useOriginalAsset);
        if (hashState.TryGetPreferredResolution(preferredPathKey, originalPath, out var cachedPreferredPath))
        {
            isMissing = cachedPreferredPath is null;
            return cachedPreferredPath ?? string.Empty;
        }

        if (useOriginalAsset)
        {
            if (TryResolveForcedOriginalPath(passCache, hashState, hash, originalPath, item, out var forcedOriginalPath))
            {
                hashState.TrackPreferredResolution(preferredPathKey, originalPath, forcedOriginalPath);
                return forcedOriginalPath;
            }

            isMissing = true;
            hashState.TrackPreferredResolution(preferredPathKey, originalPath, null);
            return string.Empty;
        }

        if (item.IsTexturePath)
        {
            var textureSourcePath = _textureDerivedCacheService.GetPreferredPath(hash, originalPath);
            var preferredPath = _textureDownscaleService.GetPreferredPath(hash, textureSourcePath);
            if (!hashState.PathExists(preferredPath))
            {
                isMissing = true;
                hashState.TrackPreferredResolution(preferredPathKey, originalPath, null);
                return string.Empty;
            }

            hashState.TrackPreferredResolution(preferredPathKey, originalPath, preferredPath);
            return preferredPath;
        }

        if (item.IsModelPath)
        {
            var preferredPath = _modelDecimationService.GetPreferredPath(hash, originalPath, item.GamePath);
            if (!hashState.PathExists(preferredPath))
            {
                isMissing = true;
                hashState.TrackPreferredResolution(preferredPathKey, originalPath, null);
                return string.Empty;
            }

            hashState.TrackPreferredResolution(preferredPathKey, originalPath, preferredPath);
            return preferredPath;
        }

        if (!hashState.PathExists(originalPath))
        {
            isMissing = true;
            hashState.TrackPreferredResolution(preferredPathKey, originalPath, null);
            return string.Empty;
        }

        hashState.TrackPreferredResolution(preferredPathKey, originalPath, originalPath);
        return originalPath;
    }

    private void EnsureHashCanBeRedownloaded(
        PairAssetResolutionPassCache passCache,
        string hash,
        ResolutionRunState run)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return;
        }

        if (!run.InvalidatedHashes.TryAdd(hash, 1))
        {
            return;
        }

        passCache.InvalidateHash(hash);

        try
        {
            var cacheEntries = _fileDbManager.GetAllFileCachesByHash(hash, validate: false);
            foreach (var entry in cacheEntries)
            {
                if (entry is null)
                {
                    continue;
                }

                _fileDbManager.RemoveHashedFile(entry.Hash, entry.PrefixedFilePath, removeDerivedFiles: false);
                run.MarkInvalidatedHashChange();
            }
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Failed to invalidate cache entries for hash {Hash}", hash);
        }
    }

    private void TrackMaterialIfNeeded(PairAssetResolutionWorkItem item, string resolvedPath)
    {
        if (!item.GamePathExtension.Equals(".mtrl", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _textureDownscaleService.TrackStoredMaterial(item.GamePath, resolvedPath);
    }

    private bool TryResolveForcedOriginalPath(
        PairAssetResolutionPassCache passCache,
        PairAssetHashResolutionState hashState,
        string hash,
        string originalPath,
        PairAssetResolutionWorkItem item,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;

        if (TryUseOriginalCandidatePath(hashState, originalPath, item.GamePath))
        {
            resolvedPath = originalPath;
            hashState.TrackForcedOriginalPath(item.GamePath, originalPath);
            return true;
        }

        if (hashState.TryGetLiveForcedOriginalPath(item.GamePath, out var cachedForcedPath)
            && TryUseOriginalCandidatePath(hashState, cachedForcedPath, item.GamePath))
        {
            resolvedPath = cachedForcedPath;
            return true;
        }

        var cachedEntries = GetCachedAllFileCachesByHash(passCache, hash);
        foreach (var cacheEntry in cachedEntries)
        {
            var candidatePath = cacheEntry.ResolvedFilepath;
            if (!TryUseOriginalCandidatePath(hashState, candidatePath, item.GamePath))
            {
                continue;
            }

            resolvedPath = candidatePath;
            hashState.TrackForcedOriginalPath(item.GamePath, candidatePath);
            return true;
        }

        if (!TryResolveActualCachePath(hashState, hash, item, out var fallbackPath))
        {
            return false;
        }

        if (!TryUseOriginalCandidatePath(hashState, fallbackPath, item.GamePath))
        {
            return false;
        }

        resolvedPath = fallbackPath;
        hashState.TrackForcedOriginalPath(item.GamePath, fallbackPath);
        return true;
    }

    private bool TryResolveActualCachePath(
        PairAssetHashResolutionState hashState,
        string hash,
        PairAssetResolutionWorkItem item,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(item.GamePathExtensionWithoutDot))
        {
            return false;
        }

        if (hashState.TryGetActualCacheResolution(item.GamePathExtensionWithoutDot, out var cachedPath))
        {
            resolvedPath = cachedPath ?? string.Empty;
            return cachedPath is not null;
        }

        var candidatePath = _fileDbManager.ResolveBestCachePathByHash(hash, item.GamePathExtension, includeDerivedCacheEntries: false)
            ?? _fileDbManager.GetCacheFilePath(hash, item.GamePathExtensionWithoutDot.ToLowerInvariant());
        if (!hashState.PathExists(candidatePath))
        {
            hashState.TrackActualCacheResolution(item.GamePathExtensionWithoutDot, null);
            return false;
        }

        var recovered = _fileDbManager.RecoverCacheEntry(candidatePath, hash);
        if (recovered is null)
        {
            hashState.TrackActualCacheResolution(item.GamePathExtensionWithoutDot, null);
            return false;
        }

        resolvedPath = recovered.ResolvedFilepath;
        hashState.TrackActualCacheResolution(item.GamePathExtensionWithoutDot, resolvedPath);
        return true;
    }

    private bool TryResolveDerivedTexturePath(
        string hash,
        PairAssetResolutionWorkItem item,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (!item.IsTexturePath || !_textureDerivedCacheService.TryGetExistingXubc7Path(hash, out var derivedPath))
        {
            return false;
        }

        resolvedPath = derivedPath;
        return true;
    }

    private static bool TryUseOriginalCandidatePath(PairAssetHashResolutionState hashState, string? candidatePath, string gamePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || !hashState.PathExists(candidatePath))
        {
            return false;
        }

        if (candidatePath.EndsWith(".llz4", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (ModelDecimationCache.IsDerivedPath(candidatePath)
            || candidatePath.Contains($"{Path.DirectorySeparatorChar}xubc7{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || candidatePath.Contains($"{Path.DirectorySeparatorChar}downscaled{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || candidatePath.Contains($"{Path.AltDirectorySeparatorChar}xubc7{Path.AltDirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || candidatePath.Contains($"{Path.AltDirectorySeparatorChar}downscaled{Path.AltDirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var expectedExtension = Path.GetExtension(gamePath);
        if (!string.IsNullOrWhiteSpace(expectedExtension)
            && !candidatePath.EndsWith(expectedExtension, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static string BuildPreferredResolvedPathKey(PairAssetResolutionWorkItem item, bool useOriginalAsset)
        => useOriginalAsset
            ? $"original|{item.GamePath}"
            : item.IsTexturePath
                ? "texture|derived"
                : item.IsModelPath
                    ? $"model|{item.GamePath}"
                    : $"other|{item.GamePath}";

    private sealed class ResolutionRunState
    {
        private int _hasMigrationChanges;
        private int _hasInvalidatedHashChanges;

        public ConcurrentDictionary<string, byte> InvalidatedHashes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, byte> MissingHashes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, byte> ForbiddenHashes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool HasCacheChanges => _hasMigrationChanges != 0 || _hasInvalidatedHashChanges != 0;

        public void MarkMigrationChange()
            => Interlocked.Exchange(ref _hasMigrationChanges, 1);

        public void MarkInvalidatedHashChange()
            => Interlocked.Exchange(ref _hasInvalidatedHashChanges, 1);
    }
}

/// <summary> immutable result for one asset resolution pass </summary>
internal readonly record struct PairAssetResolutionResult(
    List<FileReplacementData> MissingFiles,
    int MissingCriticalMods,
    int MissingNonCriticalMods,
    int MissingForbiddenMods,
    int MissingInvalidMods);
