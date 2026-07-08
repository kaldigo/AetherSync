using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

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
    private readonly LightlessConfigService _configService;
    private readonly Func<string, string, bool> _shouldUseOriginalAsset;

    public PairAssetResolver(
        ILogger logger,
        FileCacheManager fileDbManager,
        FileDownloadManager downloadManager,
        TextureDerivedCacheService textureDerivedCacheService,
        TextureDownscaleService textureDownscaleService,
        ModelDecimationService modelDecimationService,
        LightlessConfigService configService,
        Func<string, string, bool> shouldUseOriginalAsset)
    {
        _logger = logger;
        _fileDbManager = fileDbManager;
        _downloadManager = downloadManager;
        _textureDerivedCacheService = textureDerivedCacheService;
        _textureDownscaleService = textureDownscaleService;
        _modelDecimationService = modelDecimationService;
        _configService = configService;
        _shouldUseOriginalAsset = shouldUseOriginalAsset;
    }

    public PairAssetResolutionSession CreateResolutionSession(Guid applicationBase, PairModApplyState modApplyState)
    {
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

                var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var fileSwapPath = replacement.FileSwapPath ?? string.Empty;
                var hash = replacement.Hash ?? string.Empty;

                foreach (var gamePath in replacement.GamePaths ?? [])
                {
                    if (string.IsNullOrWhiteSpace(gamePath) || !seenPaths.Add(gamePath))
                    {
                        continue;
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

    public PairAssetResolutionResult RealizePending(PairAssetResolutionSession session, CancellationToken token)
    {
        var stopwatch = OperationTimingProfile.StartStopwatch();
        var invalidatedHashes = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var missingHashes = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var forbiddenHashes = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var hasMigrationChanges = 0;
        var hasInvalidatedHashChanges = 0;

        try
        {
            List<List<PairAssetResolutionWorkItem>> pendingGroups = [];
            foreach (var group in session.WorkItemsByHash.Values)
            {
                var hasPending = false;
                foreach (var item in group)
                {
                    if (item.NeedsResolution)
                    {
                        hasPending = true;
                        break;
                    }
                }

                if (hasPending)
                {
                    pendingGroups.Add(group);
                }
            }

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
                var parallelOptions = new ParallelOptions
                {
                    CancellationToken = token,
                    MaxDegreeOfParallelism = 4,
                };

                Parallel.ForEach(pendingGroups, parallelOptions, group =>
                {
                    foreach (var item in group)
                    {
                        if (!item.NeedsResolution)
                        {
                            continue;
                        }

                        token.ThrowIfCancellationRequested();

                        var hash = item.Hash;
                        if (string.IsNullOrWhiteSpace(hash))
                        {
                            session.SetWorkItemState(item, PairAssetResolutionStatus.Invalid, string.Empty);
                            continue;
                        }

                        var hashState = session.PassCache.GetHashResolutionState(hash);
                        var fileCache = GetCachedFileCacheByHash(session.PassCache, hash);
                        var originalPath = hashState.TryGetLiveSourcePath(out var cachedSourcePath)
                            ? cachedSourcePath
                            : fileCache?.ResolvedFilepath ?? string.Empty;

                        if (fileCache != null
                            && fileCache.IsCacheEntry
                            && !string.IsNullOrWhiteSpace(fileCache.ResolvedFilepath)
                            && string.IsNullOrEmpty(Path.GetExtension(fileCache.ResolvedFilepath)))
                        {
                            lock (session.PassCache.GetHashLock(hash))
                            {
                                fileCache = GetCachedFileCacheByHash(session.PassCache, hash);
                                originalPath = hashState.TryGetLiveSourcePath(out cachedSourcePath)
                                    ? cachedSourcePath
                                    : fileCache?.ResolvedFilepath ?? string.Empty;
                                if (fileCache != null
                                    && fileCache.IsCacheEntry
                                    && !string.IsNullOrWhiteSpace(fileCache.ResolvedFilepath)
                                    && string.IsNullOrEmpty(Path.GetExtension(fileCache.ResolvedFilepath)))
                                {
                                    Interlocked.Exchange(ref hasMigrationChanges, 1);
                                    fileCache = _fileDbManager.MigrateFileHashToExtension(fileCache, item.GamePathExtensionWithoutDot);
                                    session.PassCache.UpdatePrimaryFileCache(hash, fileCache);
                                    originalPath = fileCache.ResolvedFilepath;
                                }
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(originalPath))
                        {
                            hashState.UpdateSourcePath(originalPath);
                        }

                        var sourcePath = originalPath;
                        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                        {
                            hashState.UpdateSourcePath(string.Empty);
                            if (!TryResolveDerivedTexturePath(hash, item, out sourcePath)
                                && !TryResolveActualCachePath(hashState, hash, item, out sourcePath))
                            {
                                MarkUnresolvedItem(session, item, invalidatedHashes, missingHashes, forbiddenHashes, ref hasInvalidatedHashChanges);
                                continue;
                            }

                            hashState.UpdateSourcePath(sourcePath);
                        }

                        var resolvedPath = ResolvePreferredPath(session.PassCache, hashState, hash, sourcePath, item, out var isMissing);
                        if (isMissing && TryResolveActualCachePath(hashState, hash, item, out var fallbackPath))
                        {
                            hashState.UpdateSourcePath(fallbackPath);
                            resolvedPath = ResolvePreferredPath(session.PassCache, hashState, hash, fallbackPath, item, out isMissing);
                        }

                        if (isMissing)
                        {
                            MarkUnresolvedItem(session, item, invalidatedHashes, missingHashes, forbiddenHashes, ref hasInvalidatedHashChanges);
                            continue;
                        }

                        TrackMaterialIfNeeded(item, resolvedPath);
                        session.SetWorkItemState(item, PairAssetResolutionStatus.Resolved, resolvedPath);
                    }
                });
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

        if (hasMigrationChanges != 0 || hasInvalidatedHashChanges != 0)
        {
            _fileDbManager.RequestCsvCheckpoint();
        }

        var result = BuildResolutionSnapshot(session);
        if (missingHashes.Count > 0 || forbiddenHashes.Count > 0)
        {
            _logger.LogDebug(
                "[BASE-{appBase}] Unresolved hash summary: missing={missingCount}, forbidden={forbiddenCount}",
                session.ApplicationBase,
                missingHashes.Count,
                forbiddenHashes.Count);
        }

        _logger.LogDebug(
            "[BASE-{appBase}] Realized asset plan in {time}ms, missing files: {count}, total files: {total}",
            session.ApplicationBase,
            stopwatch.ElapsedMilliseconds,
            result.MissingFiles.Count,
            result.ModdedDictionary.Keys.Count);

        return result;
    }

    public PairAssetResolutionResult GetResolutionSnapshot(PairAssetResolutionSession session)
        => BuildResolutionSnapshot(session);

    private PairAssetResolutionResult BuildResolutionSnapshot(PairAssetResolutionSession session)
    {
        var moddedDictionary = session.CreateResolvedModdedPathSnapshot();
        var missingFiles = session.CreateMissingCriticalReplacementSnapshot();
        var missingForbiddenMods = session.GetMissingForbiddenModCount();
        var missingCriticalMods = session.GetMissingCriticalModCount();
        var missingInvalidMods = session.GetMissingInvalidModCount();
        const int missingNonCriticalMods = 0;

        return new PairAssetResolutionResult(
            missingFiles,
            moddedDictionary,
            missingCriticalMods,
            missingNonCriticalMods,
            missingForbiddenMods,
            missingInvalidMods);
    }

    private void MarkUnresolvedItem(
        PairAssetResolutionSession session,
        PairAssetResolutionWorkItem item,
        ConcurrentDictionary<string, byte> invalidatedHashes,
        ConcurrentDictionary<string, byte> missingHashes,
        ConcurrentDictionary<string, byte> forbiddenHashes,
        ref int hasInvalidatedHashChanges)
    {
        if (IsForbiddenHash(item.Hash))
        {
            session.SetWorkItemState(item, PairAssetResolutionStatus.Forbidden, string.Empty);
            forbiddenHashes.TryAdd(item.Hash, 1);
            return;
        }

        EnsureHashCanBeRedownloaded(session.PassCache, item.Hash, invalidatedHashes, ref hasInvalidatedHashChanges);
        session.SetWorkItemState(item, PairAssetResolutionStatus.Missing, string.Empty);
        missingHashes.TryAdd(item.Hash, 1);
    }

    private FileCacheEntity? GetCachedFileCacheByHash(PairAssetResolutionPassCache passCache, string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return null;
        }

        if (passCache.PrimaryFileCacheByHash.TryGetValue(hash, out var cached))
        {
            if (!string.IsNullOrWhiteSpace(cached.ResolvedFilepath) && File.Exists(cached.ResolvedFilepath))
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
        if (hashState.TryGetLivePreferredResolvedPath(preferredPathKey, out var cachedPreferredPath))
        {
            return cachedPreferredPath;
        }

        if (useOriginalAsset)
        {
            if (TryResolveForcedOriginalPath(passCache, hashState, hash, originalPath, item, out var forcedOriginalPath))
            {
                hashState.TrackPreferredResolvedPath(preferredPathKey, forcedOriginalPath);
                return forcedOriginalPath;
            }

            isMissing = true;
            return string.Empty;
        }

        if (item.IsTexturePath)
        {
            var textureSourcePath = _textureDerivedCacheService.GetPreferredPath(hash, originalPath);
            var preferredPath = _textureDownscaleService.GetPreferredPath(hash, textureSourcePath);
            if (!File.Exists(preferredPath))
            {
                isMissing = true;
                return string.Empty;
            }

            TrackPreferredResolvedPath(hashState, preferredPathKey, item, originalPath, preferredPath);
            return preferredPath;
        }

        if (item.IsModelPath)
        {
            var preferredPath = _modelDecimationService.GetPreferredPath(hash, originalPath, item.GamePath);
            if (!File.Exists(preferredPath))
            {
                isMissing = true;
                return string.Empty;
            }

            TrackPreferredResolvedPath(hashState, preferredPathKey, item, originalPath, preferredPath);
            return preferredPath;
        }

        if (!File.Exists(originalPath))
        {
            isMissing = true;
            return string.Empty;
        }

        hashState.TrackPreferredResolvedPath(preferredPathKey, originalPath);
        return originalPath;
    }

    private void EnsureHashCanBeRedownloaded(
        PairAssetResolutionPassCache passCache,
        string hash,
        ConcurrentDictionary<string, byte> invalidatedHashes,
        ref int hasInvalidatedHashChanges)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return;
        }

        if (!invalidatedHashes.TryAdd(hash, 1))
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
                Interlocked.Exchange(ref hasInvalidatedHashChanges, 1);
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

        if (TryUseOriginalCandidatePath(originalPath, item.GamePath))
        {
            resolvedPath = originalPath;
            hashState.TrackForcedOriginalPath(item.GamePath, originalPath);
            return true;
        }

        if (hashState.TryGetLiveForcedOriginalPath(item.GamePath, out var cachedForcedPath)
            && TryUseOriginalCandidatePath(cachedForcedPath, item.GamePath))
        {
            resolvedPath = cachedForcedPath;
            return true;
        }

        var cachedEntries = GetCachedAllFileCachesByHash(passCache, hash);
        foreach (var cacheEntry in cachedEntries)
        {
            var candidatePath = cacheEntry.ResolvedFilepath;
            if (!TryUseOriginalCandidatePath(candidatePath, item.GamePath))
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

        if (!TryUseOriginalCandidatePath(fallbackPath, item.GamePath))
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

        var candidatePath = hashState.GetOrAddActualCachePath(
            item.GamePathExtensionWithoutDot,
            () => _fileDbManager.ResolveBestCachePathByHash(hash, item.GamePathExtension, includeDerivedCacheEntries: false)
                ?? _fileDbManager.GetCacheFilePath(hash, item.GamePathExtensionWithoutDot.ToLowerInvariant()));
        if (!File.Exists(candidatePath))
        {
            return false;
        }

        resolvedPath = candidatePath;

        try
        {
            _fileDbManager.CreateCacheEntryWithKnownHash(candidatePath, hash, hash);
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Failed to recreate cache entry for hash {Hash} at {Path}", hash, candidatePath);
        }

        return true;
    }

    private bool TryResolveDerivedTexturePath(
        string hash,
        PairAssetResolutionWorkItem item,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (!item.IsTexturePath || !_textureDerivedCacheService.TryGetExistingXuastcPath(hash, out var derivedPath))
        {
            return false;
        }

        resolvedPath = derivedPath;
        return true;
    }

    private static bool TryUseOriginalCandidatePath(string? candidatePath, string gamePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || !File.Exists(candidatePath))
        {
            return false;
        }

        if (candidatePath.EndsWith(".llz4", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (candidatePath.Contains($"{Path.DirectorySeparatorChar}xuastc{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || candidatePath.Contains($"{Path.DirectorySeparatorChar}downscaled{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || candidatePath.Contains($"{Path.DirectorySeparatorChar}decimated{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || candidatePath.Contains($"{Path.AltDirectorySeparatorChar}xuastc{Path.AltDirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || candidatePath.Contains($"{Path.AltDirectorySeparatorChar}downscaled{Path.AltDirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || candidatePath.Contains($"{Path.AltDirectorySeparatorChar}decimated{Path.AltDirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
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
    {
        if (useOriginalAsset)
        {
            return $"original|{item.GamePath}";
        }

        if (item.IsTexturePath)
        {
            return "texture|derived";
        }

        if (item.IsModelPath)
        {
            return $"model|{item.GamePath}";
        }

        return $"other|{item.GamePath}";
    }

    private static void TrackPreferredResolvedPath(
        PairAssetHashResolutionState hashState,
        string preferredPathKey,
        PairAssetResolutionWorkItem item,
        string originalPath,
        string preferredPath)
    {
        if (!ShouldTrackPreferredResolvedPath(item, originalPath, preferredPath))
        {
            return;
        }

        hashState.TrackPreferredResolvedPath(preferredPathKey, preferredPath);
    }

    private static bool ShouldTrackPreferredResolvedPath(
        PairAssetResolutionWorkItem item,
        string originalPath,
        string preferredPath)
    {
        if (string.IsNullOrWhiteSpace(preferredPath))
        {
            return false;
        }

        if (!item.IsTexturePath && !item.IsModelPath)
        {
            return true;
        }

        return !string.Equals(originalPath, preferredPath, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsForbiddenHash(string hash)
    {
        return _downloadManager.IsForbiddenHash(hash);
    }
}

/// <summary> immutable result for one modded dictionary resolution pass </summary>
internal readonly record struct PairAssetResolutionResult(
    List<FileReplacementData> MissingFiles,
    Dictionary<(string GamePath, string? Hash), string> ModdedDictionary,
    int MissingCriticalMods,
    int MissingNonCriticalMods,
    int MissingForbiddenMods,
    int MissingInvalidMods);
