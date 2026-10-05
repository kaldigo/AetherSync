using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Integrations;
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

    public PairAssetResolver(
        ILogger logger,
        FileCacheManager fileDbManager,
        FileDownloadManager downloadManager,
        TextureDerivedCacheService textureDerivedCacheService,
        TextureDownscaleService textureDownscaleService,
        ModelDecimationService modelDecimationService, PairAssetResolutionScheduler scheduler,
        LightlessConfigService configService)
    {
        _logger = logger;
        _fileDbManager = fileDbManager;
        _downloadManager = downloadManager;
        _textureDerivedCacheService = textureDerivedCacheService;
        _textureDownscaleService = textureDownscaleService;
        _modelDecimationService = modelDecimationService;
        _scheduler = scheduler;
        _configService = configService;
    }

    public PairAssetResolutionSession CreateResolutionSession(Guid applicationBase, CharacterSyncSnapshot desiredSnapshot,
        IReadOnlySet<string> originalTextureHashes, IReadOnlySet<string> originalModelHashes,
        bool allowTextureDownscale = true)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairAssetPlan);
        var stopwatch = OperationTimingProfile.StartStopwatch();
        var workItemsByGamePath = new Dictionary<string, PairAssetResolutionWorkItem>(StringComparer.OrdinalIgnoreCase);
        var sequence = 0;

        foreach (var objectKind in PairTrackedObjectKinds.All)
        {
            var replacements = desiredSnapshot.GetFiles(PairChangeType.ModdedPaths, objectKind);
            foreach (var replacement in replacements)
            {
                var fileSwapPath = replacement.FileSwapPath;
                var hash = replacement.Hash;

                foreach (var gamePath in replacement.GamePaths)
                {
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

        var session = new PairAssetResolutionSession(applicationBase, workItems, originalTextureHashes, originalModelHashes)
        {
            AllowTextureDownscale = allowTextureDownscale,
        };

        _logger.LogDebug(
            "[BASE-{appBase}] Prepared asset resolution plan in {time}ms, work items: {count}, hashes: {hashCount}",
            applicationBase,
            stopwatch.ElapsedMilliseconds,
            workItems.Count,
            session.DownloadRepresentativesByHash.Count);

        return session;
    }

    public async Task<PairAssetResolutionResult> RealizePendingAsync(PairAssetResolutionSession session,
        CancellationToken token)
    {
        var stopwatch = OperationTimingProfile.StartStopwatch();
        var invalidatedHashes = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var missingHashes = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var forbiddenHashes = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var hasMigrationChanges = 0;
        var hasInvalidatedHashChanges = 0;
        var xubc7OutputSettings = _textureDownscaleService.CaptureXubc7OutputSettings(session.AllowTextureDownscale);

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
                    pendingGroups, static group => group[0].Hash, group =>
                    {
                        using var workerProfile = LightlessProfiler.Measure(ProfileZone.PairAssetResolutionWorker);
                        var hash = group[0].Hash;
                        var gamePaths = session.DownloadRepresentativesByHash[hash].GamePaths;
                        var xubc7OutputPolicy = session.OriginalTextureHashes.Contains(hash)
                            ? Xubc7TextureOutputPolicy.Full
                            : _textureDownscaleService.ResolveXubc7OutputPolicy(
                                xubc7OutputSettings, gamePaths);
                        var hashState = session.PassCache.GetHashResolutionState(hash);
                        hashState.BeginResolutionPass();
                        var sourcePath = ResolveGroupSourcePath(session.PassCache, hashState, hash, group,
                            ref hasMigrationChanges);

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
                                if (!TryResolveDerivedTexturePath(hash, item, xubc7OutputPolicy, out itemSourcePath))
                                {
                                    if (!TryResolveActualCachePath(hashState, hash, item, out itemSourcePath))
                                    {
                                        MarkUnresolvedItem(session, item, invalidatedHashes, missingHashes, forbiddenHashes,
                                            ref hasInvalidatedHashChanges);
                                        continue;
                                    }

                                    sourcePath = itemSourcePath;
                                    hashState.UpdateSourcePath(itemSourcePath);
                                }
                            }

                            var useOriginalAsset = session.ShouldUseOriginalAsset(item);
                            string resolvedPath;
                            bool isMissing;
                            using (LightlessProfiler.Measure(ProfileZone.PairAssetPreferredPath))
                            {
                                resolvedPath = ResolvePreferredPath(session.PassCache, hashState, hash, itemSourcePath, item,
                                    useOriginalAsset, xubc7OutputPolicy, session.AllowTextureDownscale,
                                    gamePaths, out isMissing);
                            }

                            if (isMissing && TryResolveActualCachePath(hashState, hash, item, out var fallbackPath))
                            {
                                sourcePath = fallbackPath;
                                hashState.UpdateSourcePath(fallbackPath);
                                using (LightlessProfiler.Measure(ProfileZone.PairAssetFallbackPath))
                                {
                                    resolvedPath = ResolvePreferredPath(session.PassCache, hashState, hash, fallbackPath,
                                        item, useOriginalAsset, xubc7OutputPolicy, session.AllowTextureDownscale,
                                        gamePaths, out isMissing);
                                }
                            }

                            if (isMissing)
                            {
                                MarkUnresolvedItem(session, item, invalidatedHashes, missingHashes, forbiddenHashes,
                                    ref hasInvalidatedHashChanges);
                                continue;
                            }

                            TrackMaterialIfNeeded(item, resolvedPath);
                            session.SetWorkItemState(item, PairAssetResolutionStatus.Resolved, resolvedPath);
                        }
                    }, token)
                    .ConfigureAwait(false);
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
            _fileDbManager.RequestCheckpoint();
        }

        var result = BuildResolutionSnapshot(session);
        if (missingHashes.Count > 0 || forbiddenHashes.Count > 0)
        {
            _logger.LogDebug("[BASE-{appBase}] Unresolved hash summary: missing={missingCount}, forbidden={forbiddenCount}",
                session.ApplicationBase, missingHashes.Count, forbiddenHashes.Count);
        }

        _logger.LogDebug("[BASE-{appBase}] Realized asset plan in {time}ms, missing files: {count}, total files: {total}",
            session.ApplicationBase, stopwatch.ElapsedMilliseconds, result.MissingFiles.Count,
            result.ModdedDictionary.Keys.Count);

        return result;
    }

    private string ResolveGroupSourcePath(PairAssetResolutionPassCache passCache, PairAssetHashResolutionState hashState,
        string hash, List<PairAssetResolutionWorkItem> group, ref int hasMigrationChanges)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairAssetSourceLookup);
        var fileCache = GetCachedFileCacheByHash(passCache, hash);
        var sourcePath = ResolveSourcePath(hashState, fileCache);

        if (!RequiresExtensionMigration(fileCache))
        {
            hashState.UpdateSourcePath(sourcePath);
            return sourcePath;
        }

        var extension = group.Find(static item => item.NeedsResolution)?.GamePathExtensionWithoutDot ?? string.Empty;

        Interlocked.Exchange(ref hasMigrationChanges, 1);
        fileCache = _fileDbManager.MigrateFileHashToExtension(fileCache, extension);
        passCache.UpdatePrimaryFileCache(hash, fileCache);
        sourcePath = fileCache.ResolvedFilepath;
        hashState.UpdateSourcePath(sourcePath);
        return sourcePath;
    }

    private static string ResolveSourcePath(PairAssetHashResolutionState hashState, FileCacheEntity? fileCache)
    {
        return hashState.TryGetLiveSourcePath(out var sourcePath) ? sourcePath : fileCache?.ResolvedFilepath ?? string.Empty;
    }

    private static bool RequiresExtensionMigration([NotNullWhen(true)] FileCacheEntity? fileCache)
        => fileCache is { IsCacheEntry: true }
        && !string.IsNullOrWhiteSpace(fileCache.ResolvedFilepath)
        && string.IsNullOrEmpty(Path.GetExtension(fileCache.ResolvedFilepath));

    public PairAssetResolutionResult GetResolutionSnapshot(PairAssetResolutionSession session)
    {
        return BuildResolutionSnapshot(session);
    }

    private static PairAssetResolutionResult BuildResolutionSnapshot(PairAssetResolutionSession session)
        => new(session.CreateMissingCriticalReplacementSnapshot(), session.CreateResolvedModdedPathSnapshot(),
            session.GetMissingCriticalModCount(),
            0,
            session.GetMissingForbiddenModCount(),
            session.GetMissingInvalidModCount());

    private void MarkUnresolvedItem(
        PairAssetResolutionSession session, PairAssetResolutionWorkItem item,
        ConcurrentDictionary<string, byte> invalidatedHashes, ConcurrentDictionary<string, byte> missingHashes,
        ConcurrentDictionary<string, byte> forbiddenHashes, ref int hasInvalidatedHashChanges)
    {
        if (_downloadManager.IsForbiddenHash(item.Hash))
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

            passCache.PrimaryFileCacheByHash.TryRemove(new KeyValuePair<string, FileCacheEntity>(hash, cached));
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
        string originalPath, PairAssetResolutionWorkItem item, bool useOriginalAsset,
        Xubc7TextureOutputPolicy xubc7OutputPolicy,
        bool allowDownscale,
        IEnumerable<string> gamePaths,
        out bool isMissing)
    {
        isMissing = false;

        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(originalPath))
        {
            return originalPath;
        }

        var preferredPathKey = BuildPreferredResolvedPathKey(item, useOriginalAsset, xubc7OutputPolicy);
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
            var textureSourcePath = _textureDerivedCacheService.GetPreferredPath(hash, originalPath, xubc7OutputPolicy);
            if (!_textureDerivedCacheService.IsCompatibleSourcePath(hash, textureSourcePath, xubc7OutputPolicy))
            {
                isMissing = true;
                return string.Empty;
            }

            var preferredPath = _textureDownscaleService.GetPreferredPath(hash, textureSourcePath, gamePaths, allowDownscale);
            if (!File.Exists(preferredPath))
            {
                isMissing = true;
                return string.Empty;
            }

            hashState.TrackPreferredResolvedPath(preferredPathKey, preferredPath);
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

            hashState.TrackPreferredResolvedPath(preferredPathKey, preferredPath);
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
        PairAssetResolutionPassCache passCache, string hash, ConcurrentDictionary<string, byte> invalidatedHashes,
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

        if (hashState.TryGetLiveForcedOriginalPath(item.GamePath, out var cachedForcedPath) &&
            TryUseOriginalCandidatePath(cachedForcedPath, item.GamePath))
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

        var candidatePath = hashState.GetOrAddActualCachePath(item.GamePathExtensionWithoutDot,
            () => _fileDbManager.ResolveBestCachePathByHash(hash, item.GamePathExtension, false) ??
                  _fileDbManager.GetCacheFilePath(hash, item.GamePathExtensionWithoutDot.ToLowerInvariant()));
        if (!File.Exists(candidatePath))
        {
            return false;
        }

        var recovered = _fileDbManager.RecoverCacheEntry(candidatePath, hash);
        if (recovered is null)
        {
            return false;
        }

        resolvedPath = recovered.ResolvedFilepath;
        return true;
    }

    private bool TryResolveDerivedTexturePath(
        string hash,
        PairAssetResolutionWorkItem item,
        Xubc7TextureOutputPolicy policy,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (!item.IsTexturePath || !_textureDerivedCacheService.TryGetExistingXubc7Path(hash, policy, out var derivedPath))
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

    private static string BuildPreferredResolvedPathKey(
        PairAssetResolutionWorkItem item, bool useOriginalAsset, Xubc7TextureOutputPolicy policy)
        => useOriginalAsset
            ? $"original|{item.GamePath}"
            : item.IsTexturePath
                ? $"texture|derived|{policy.MaxDimension}"
                : item.IsModelPath
                    ? $"model|{item.GamePath}"
                    : $"other|{item.GamePath}";
}

/// <summary>Result of resolving one set of modded paths.</summary>
internal readonly record struct PairAssetResolutionResult(
    List<FileReplacementData> MissingFiles,
    Dictionary<(string GamePath, string? Hash), string> ModdedDictionary,
    int MissingCriticalMods,
    int MissingNonCriticalMods,
    int MissingForbiddenMods,
    int MissingInvalidMods);
