using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;
using System.Diagnostics.CodeAnalysis;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> default apply asset resolver for modded dictionary and forbidden hash decisions </summary>
internal sealed class PairAssetResolver
{
    private readonly ILogger                      _logger;
    private readonly FileCacheManager             _fileDbManager;
    private readonly FileDownloadManager          _downloadManager;
    private readonly TextureDerivedCacheService   _textureDerivedCacheService;
    private readonly TextureDownscaleService      _textureDownscaleService;
    private readonly ModelDecimationService       _modelDecimationService;
    private readonly PairAssetResolutionScheduler _scheduler;
    private readonly LightlessConfigService       _configService;

    public PairAssetResolver(
        ILogger<PairAssetResolver> logger,
        FileCacheManager fileDbManager,
        FileDownloadManager downloadManager,
        TextureDerivedCacheService textureDerivedCacheService,
        TextureDownscaleService textureDownscaleService,
        ModelDecimationService modelDecimationService,
        PairAssetResolutionScheduler scheduler,
        LightlessConfigService configService)
    {
        _logger                     = logger;
        _fileDbManager              = fileDbManager;
        _downloadManager            = downloadManager;
        _textureDerivedCacheService = textureDerivedCacheService;
        _textureDownscaleService    = textureDownscaleService;
        _modelDecimationService     = modelDecimationService;
        _scheduler                  = scheduler;
        _configService              = configService;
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
            session.Groups.Count);

        return session;
    }

    public async Task<PairAssetResolutionProgress> RealizePendingAsync(PairAssetResolutionSession session,
        CancellationToken token)
    {
        var stopwatch = OperationTimingProfile.StartStopwatch();
        var xubc7OutputSettings = _textureDownscaleService.CaptureXubc7OutputSettings(session.AllowTextureDownscale);

        try
        {
            var pendingGroups = session.Groups.Values
                .Where(static group => group.Items.Exists(static item => item.NeedsResolution))
                .ToList();

            foreach (var item in session.HashlessWorkItems)
            {
                if (!item.NeedsResolution)
                {
                    continue;
                }

                session.SetWorkItemState(item, PairAssetResolutionStatus.Invalid, string.Empty);
            }

            List<GroupCursor>? deferred = null;
            await _scheduler.RunAsync(pendingGroups, static group => group.Download.Hash, group =>
            {
                var state = group.State;
                state.BeginResolutionPass();
                ResolveGroupSourcePath(group);
                var policy = session.OriginalTextureHashes.Contains(group.Download.Hash)
                    ? Xubc7TextureOutputPolicy.Full
                    : _textureDownscaleService.ResolveXubc7OutputPolicy(xubc7OutputSettings, group.Download.GamePaths);
                ResolveGroup(new(group, state, policy, 0, false));
            }, token).ConfigureAwait(false);

            while (deferred is { } batch)
            {
                deferred = null;
                using (OperationTimingProfile.MeasureCurrent("resolve.recovery"))
                {
                    var candidates = batch.Select(static work => (work.State.PendingRecoveryPath!, work.Group.Download.Hash)).ToArray();
                    var verified = await _fileDbManager.RecoverCacheEntriesAsync(candidates, token).ConfigureAwait(false);
                    for (var i = 0; i < batch.Count; i++)
                    {
                        var work = batch[i];
                        work.State.CompleteRecovery(work.Group.Items[work.Index].GamePathExtension, verified[i]);
                    }
                }
                await _scheduler.RunAsync(batch, static work => work.Group.Download.Hash, ResolveGroup, token)
                    .ConfigureAwait(false);
            }

            void ResolveGroup(GroupCursor work)
            {
                using var profile = LightlessProfiler.Measure(ProfileZone.PairAssetResolutionWorker);
                var invalidated = work.Invalidated;
                for (var index = work.Index; index < work.Group.Items.Count; index++)
                {
                    var item = work.Group.Items[index];
                    if (!item.NeedsResolution)
                        continue;

                    token.ThrowIfCancellationRequested();
                    var path = ResolveItem(session, work, item);
                    if (work.State.PendingRecoveryPath is not null)
                    {
                        lock (pendingGroups)
                            (deferred ??= []).Add(work with { Index = index, Invalidated = invalidated });
                        return;
                    }

                    if (path is null)
                    {
                        if (_downloadManager.IsForbiddenHash(item.Hash))
                        {
                            session.SetWorkItemState(item, PairAssetResolutionStatus.Forbidden, string.Empty);
                            continue;
                        }

                        if (!invalidated)
                        {
                            invalidated = true;
                            RemoveEntriesForRedownload(work.Group);
                        }
                        session.SetWorkItemState(item, PairAssetResolutionStatus.Missing, string.Empty);
                        continue;
                    }

                    TrackMaterialIfNeeded(item, path);
                    session.SetWorkItemState(item, PairAssetResolutionStatus.Resolved, path);
                }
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

        var result = session.CaptureProgress();
        if (result.MissingFiles.Count > 0 || result.MissingForbiddenMods > 0)
        {
            _logger.LogDebug("[BASE-{appBase}] Unresolved hash summary: missing={missingCount}, forbidden={forbiddenCount}",
                session.ApplicationBase, result.MissingFiles.Count, result.MissingForbiddenMods);
        }

        _logger.LogDebug("[BASE-{appBase}] Realized asset plan in {time}ms, missing files: {count}, total files: {total}",
            session.ApplicationBase, stopwatch.ElapsedMilliseconds, result.MissingFiles.Count,
            session.ResolvedPathCount);

        return result;
    }

    private readonly record struct GroupCursor(PairAssetResolutionGroup Group,
        PairAssetHashResolutionState State, Xubc7TextureOutputPolicy Policy, int Index, bool Invalidated);

    private string? ResolveItem(PairAssetResolutionSession session, in GroupCursor work, PairAssetResolutionWorkItem item)
    {
        var state = work.State;
        var source = state.SourcePath;
        if (string.IsNullOrWhiteSpace(source) && !TryResolveDerivedTexturePath(item, work.Policy, out source))
        {
            if (!TryResolveActualCachePath(state, item, out source))
                return null;
            state.SourcePath = source;
        }

        using (LightlessProfiler.Measure(ProfileZone.PairAssetPreferredPath))
        {
            if (ResolvePreferredPath(session, state, item, source, work.Policy) is { } preferred)
                return preferred;
        }

        if (!TryResolveActualCachePath(state, item, out var fallback))
            return null;
        state.SourcePath = fallback;
        using (LightlessProfiler.Measure(ProfileZone.PairAssetFallbackPath))
        {
            return ResolvePreferredPath(session, state, item, fallback, work.Policy);
        }
    }

    private void ResolveGroupSourcePath(PairAssetResolutionGroup group)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairAssetSourceLookup);
        var state = group.State;
        var fileCache = group.GetPrimaryFile(_fileDbManager);
        if (!RequiresExtensionMigration(fileCache))
        {
            if (!state.PathExists(state.SourcePath))
                state.SourcePath = fileCache?.ResolvedFilepath ?? string.Empty;
            return;
        }

        var extension = group.Items.Find(static item => item.NeedsResolution)?.GamePathExtension ?? string.Empty;
        var migrated = _fileDbManager.MigrateFileHashToExtension(fileCache, extension);
        fileCache = migrated ?? _fileDbManager.GetFileCacheByHash(group.Download.Hash);
        group.UpdatePrimaryFile(fileCache);
        state.SourcePath = fileCache?.ResolvedFilepath ?? string.Empty;
    }

    private static bool RequiresExtensionMigration([NotNullWhen(true)] FileCacheEntity? fileCache)
        => fileCache is { IsCacheEntry: true }
        && !string.IsNullOrWhiteSpace(fileCache.ResolvedFilepath)
        && string.IsNullOrEmpty(Path.GetExtension(fileCache.ResolvedFilepath));

    internal string? ResolvePreferredPath(PairAssetResolutionSession session, PairAssetHashResolutionState hashState,
        PairAssetResolutionWorkItem item, string originalPath, Xubc7TextureOutputPolicy policy)
    {
        var hash = item.Hash;
        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(originalPath))
            return null;

        var useOriginalAsset = session.ShouldUseOriginalAsset(item);
        var preferredPathKey = BuildPreferredResolvedPathKey(item, useOriginalAsset, policy);
        if (hashState.TryGetLivePreferredResolvedPath(preferredPathKey, out var cachedPreferredPath))
        {
            return cachedPreferredPath;
        }

        string preferredPath;
        if (useOriginalAsset)
        {
            if (!TryResolveForcedOriginalPath(session.Groups[hash], hashState, originalPath, item, out preferredPath))
                return null;
        }
        else if (item.IsTexturePath)
        {
            var textureSourcePath = _textureDerivedCacheService.GetPreferredPath(hash, originalPath, policy);
            if (!_textureDerivedCacheService.IsCompatibleSourcePath(hash, textureSourcePath, policy))
                return null;
            preferredPath = _textureDownscaleService.GetPreferredPath(hash, textureSourcePath,
                session.Groups[hash].Download.GamePaths, session.AllowTextureDownscale);
            if (!File.Exists(preferredPath))
                return null;
        }
        else if (item.IsModelPath)
        {
            preferredPath = _modelDecimationService.GetPreferredPath(hash, originalPath, item.GamePath);
            if (!File.Exists(preferredPath))
                return null;
        }
        else
        {
            if (!hashState.PathExists(originalPath))
                return null;
            preferredPath = originalPath;
        }

        hashState.TrackPreferredResolvedPath(preferredPathKey, preferredPath);
        return preferredPath;
    }

    private void RemoveEntriesForRedownload(PairAssetResolutionGroup group)
    {
        group.Invalidate();
        var hash = group.Download.Hash;
        try
        {
            var cacheEntries = _fileDbManager.GetAllFileCachesByHash(hash, validate: false);
            foreach (var entry in cacheEntries)
            {
                _fileDbManager.RemoveIndexedEntry(entry, removeDerivedFiles: false);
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
        PairAssetResolutionGroup group,
        PairAssetHashResolutionState hashState,
        string originalPath,
        PairAssetResolutionWorkItem item,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;

        if (TryUseOriginalCandidatePath(originalPath, item.GamePathExtension))
        {
            resolvedPath = originalPath;
            hashState.TrackForcedOriginalPath(item.GamePath, originalPath);
            return true;
        }

        if (hashState.TryGetLiveForcedOriginalPath(item.GamePath, out var cachedForcedPath) &&
            TryUseOriginalCandidatePath(cachedForcedPath, item.GamePathExtension))
        {
            resolvedPath = cachedForcedPath;
            return true;
        }

        var cachedEntries = group.GetAllFiles(_fileDbManager);
        foreach (var cacheEntry in cachedEntries)
        {
            var candidatePath = cacheEntry.ResolvedFilepath;
            if (!TryUseOriginalCandidatePath(candidatePath, item.GamePathExtension))
            {
                continue;
            }

            resolvedPath = candidatePath;
            hashState.TrackForcedOriginalPath(item.GamePath, candidatePath);
            return true;
        }

        if (!TryResolveActualCachePath(hashState, item, out var fallbackPath))
        {
            return false;
        }

        if (!TryUseOriginalCandidatePath(fallbackPath, item.GamePathExtension))
        {
            return false;
        }

        resolvedPath = fallbackPath;
        hashState.TrackForcedOriginalPath(item.GamePath, fallbackPath);
        return true;
    }

    private bool TryResolveActualCachePath(
        PairAssetHashResolutionState hashState,
        PairAssetResolutionWorkItem item,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        var hash = item.Hash;
        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(item.GamePathExtension))
        {
            return false;
        }

        var candidatePath = hashState.GetVerifiedCachePath(item.GamePathExtension,
            () => _fileDbManager.ResolveBestCachePathByHash(hash, item.GamePathExtension, false));
        if (candidatePath is null)
        {
            return false;
        }

        resolvedPath = candidatePath;
        return true;
    }

    private bool TryResolveDerivedTexturePath(
        PairAssetResolutionWorkItem item,
        Xubc7TextureOutputPolicy policy,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (!item.IsTexturePath || !_textureDerivedCacheService.TryGetExistingXubc7Path(item.Hash, policy, out var derivedPath))
        {
            return false;
        }

        resolvedPath = derivedPath;
        return true;
    }

    private static bool TryUseOriginalCandidatePath(string? candidatePath, string expectedExtension)
        => !string.IsNullOrWhiteSpace(candidatePath)
            && !candidatePath.EndsWith(FileCacheManager.WrappedUploadExtension, StringComparison.OrdinalIgnoreCase)
            && !ManagedAssetPathUtils.IsDerivedAssetPath(candidatePath)
            && (expectedExtension.Length == 0 || ManagedAssetPathUtils.HasExtension(candidatePath, expectedExtension))
            && File.Exists(candidatePath);

    private string BuildPreferredResolvedPathKey(
        PairAssetResolutionWorkItem item, bool useOriginalAsset, Xubc7TextureOutputPolicy policy)
        => useOriginalAsset
            ? $"original|{item.GamePath}"
            : item.IsTexturePath
                ? $"texture|derived|{policy.MaxDimension}"
                : item.IsModelPath
                    ? _modelDecimationService.IsDecimationAllowedForPath(item.GamePath)
                        ? "model|allowed"
                        : "model|excluded"
                    : "other";
}

/// <summary> Unresolved files and counts after an asset resolution pass. </summary>
internal readonly record struct PairAssetResolutionProgress(
    List<FileReplacementData> MissingFiles,
    int MissingCriticalMods,
    int MissingNonCriticalMods,
    int MissingForbiddenMods,
    int MissingInvalidMods);
