using LightlessSync.Objects.Assets.Cache;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Objects.Assets;

internal sealed partial class ObjectAssetIndex
{
    private void TrySaveCacheImmediately(CatalogAssetState state, string successMessage)
    {
        if (state.DirtyCacheSections == ObjectAssetCacheSectionSet.None)
        {
            return;
        }

        ObjectAssetCacheSectionSet sectionsToSave = state.DirtyCacheSections;
        long capturedRevision = state.CacheRevision;
        ObjectAssetCacheSaveCapture capture = CaptureCacheSaveState(state, sectionsToSave);
        ObjectAssetCacheSaveRequest saveRequest = BuildCacheSaveRequest(capture);

        try
        {
            _cacheService.Save(saveRequest);
            if (state.CacheRevision == capturedRevision)
            {
                state.DirtyCacheSections &= ~sectionsToSave;
            }

            _logger.LogInformation(successMessage);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "failed to save rebuilt object asset cache immediately");
        }
    }

    private void LoadCachedRuntimeState(CatalogAssetState state, ObjectAssetCacheSnapshot snapshot)
    {
        foreach (ObjectAssetCacheBgModel bgModel in snapshot.BgModels)
        {
            if (!ObjectPathRules.IsCatalogModelPath(bgModel.Path))
            {
                continue;
            }

            ObservedBgModelState asset = ObservedBgModelState.FromCache(bgModel);
            state.BgModels[asset.Path] = asset;
            _ = AddKnowledgePath(state, asset.Path, AssetPathSource.Persisted, AssetPathContract.PersistedCache, asset.Sources);
        }

        foreach (ObjectAssetCacheTimelineReferencedVfxEntry timelineReferencedVfx in snapshot.TimelineReferencedVfxEntries)
        {
            string normalizedPath = ObjectPathRules.NormalizeGamePath(timelineReferencedVfx.Path);
            if (!ObjectPathRules.IsVfxPath(normalizedPath))
            {
                continue;
            }

            _ = MergeTimelineVfxReference(
                state,
                normalizedPath,
                new VfxTimelineReferenceInfo(timelineReferencedVfx.Evidence, timelineReferencedVfx.Context),
                AssetPathSource.Persisted,
                AssetPathContract.PersistedCache,
                ["persisted"],
                runtimeObserved: true);
        }

        foreach (ObjectAssetCacheStandaloneVfx vfxAsset in snapshot.StandaloneVfxAssets)
        {
            string normalizedPath = ObjectPathRules.NormalizeGamePath(vfxAsset.Path);
            if (!ObjectPathRules.IsVfxPath(normalizedPath))
            {
                continue;
            }

            _ = ObserveStandaloneVfxPath(
                state,
                normalizedPath,
                AssetPathSource.Persisted,
                AssetPathContract.PersistedCache,
                ["persisted"],
                vfxAsset.Evidence,
                runtimeObserved: true);
        }
    }

    private void ScheduleCacheSave()
    {
        lock (_stateLock)
        {
            _cacheSaveQueued = true;
            if (_cacheSaveTask is { IsCompleted: false })
            {
                return;
            }

            _cacheSaveTask = Task.Run(SaveCacheLoop);
        }
    }

    private void SaveCacheLoop()
    {
        while (Volatile.Read(ref _disposeRequested) == 0)
        {
            CatalogAssetState? state;
            ObjectAssetCacheSectionSet sectionsToSave;
            long capturedRevision;
            ObjectAssetCacheSaveCapture capture;

            lock (_stateLock)
            {
                state = _warmupState.TryGetValue(out CatalogAssetState? currentState)
                    ? currentState
                    : null;
                if (state is null || state.DirtyCacheSections == ObjectAssetCacheSectionSet.None)
                {
                    _cacheSaveQueued = false;
                    _cacheSaveTask = null;
                    return;
                }

                sectionsToSave = state.DirtyCacheSections;
                capturedRevision = state.CacheRevision;
                capture = CaptureCacheSaveState(state, sectionsToSave);
                _cacheSaveQueued = false;
            }

            bool writeSucceeded = false;
            try
            {
                _cacheService.Save(BuildCacheSaveRequest(capture));
                writeSucceeded = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "failed to save object asset cache");
            }

            lock (_stateLock)
            {
                if (writeSucceeded && state is not null && state.CacheRevision == capturedRevision)
                {
                    state.DirtyCacheSections &= ~sectionsToSave;
                }

                if (!_cacheSaveQueued && (state is null || state.DirtyCacheSections == ObjectAssetCacheSectionSet.None))
                {
                    _cacheSaveTask = null;
                    return;
                }
            }
        }
    }

    private void FlushCache(bool waitForPendingTask)
    {
        ScheduleCacheSave();

        Task? cacheSaveTask;
        lock (_stateLock)
        {
            cacheSaveTask = _cacheSaveTask;
        }

        if (waitForPendingTask)
        {
            try
            {
                cacheSaveTask?.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "failed to flush object asset cache");
            }
        }
    }

    private static ObjectAssetCacheSaveCapture CaptureCacheSaveState(CatalogAssetState state, ObjectAssetCacheSectionSet sections)
        => new(
            string.IsNullOrWhiteSpace(state.GameVersion) ? null : state.GameVersion,
            sections,
            sections.Contains(ObjectAssetCacheSectionKind.StaticCollisionPaths)
                ? state.StaticCollisionPaths.ToArray()
                : [],
            sections.Contains(ObjectAssetCacheSectionKind.StaticBgObjects)
                ? state.GameDataBgObjects.Values.ToArray()
                : [],
            sections.Contains(ObjectAssetCacheSectionKind.StaticResolvedVfx)
                ? state.StaticResolvedVfxPaths.Values.ToArray()
                : [],
            sections.Contains(ObjectAssetCacheSectionKind.BgModels)
                ? state.BgModels.Values.Select(static asset => asset.CaptureForSave()).ToArray()
                : [],
            sections.Contains(ObjectAssetCacheSectionKind.BgModels)
                ? state.GameDataBgObjects.Keys.ToArray()
                : [],
            sections.Contains(ObjectAssetCacheSectionKind.StandaloneVfx)
                ? state.VfxAssets.Values.Select(static asset => asset.CaptureForSave()).ToArray()
                : [],
            sections.Contains(ObjectAssetCacheSectionKind.StandaloneVfx)
                ? state.StaticResolvedVfxPaths.Keys.ToArray()
                : [],
            sections.Contains(ObjectAssetCacheSectionKind.TimelineReferencedVfx)
                ? state.RuntimeTimelineReferencedVfx.ToArray()
                : [],
            sections.Contains(ObjectAssetCacheSectionKind.TimelineReferencedVfx)
                ? state.StaticTimelineReferencedVfx.Keys.ToArray()
                : []);

    private static ObjectAssetCacheSaveRequest BuildCacheSaveRequest(ObjectAssetCacheSaveCapture capture)
    {
        HashSet<string> staticBgModelPaths = new(capture.StaticBgModelPaths, StringComparer.OrdinalIgnoreCase);
        HashSet<string> staticResolvedVfxPaths = new(capture.StaticResolvedVfxPaths, StringComparer.OrdinalIgnoreCase);
        HashSet<string> staticTimelinePaths = new(capture.StaticTimelineReferencedPaths, StringComparer.OrdinalIgnoreCase);

        return new ObjectAssetCacheSaveRequest(
            capture.GameVersion,
            capture.Sections,
            capture.StaticCollisionPaths,
            capture.StaticGameDataBgObjects
                .Select(static asset => new ObjectAssetCacheStaticBgObject(
                    asset.ModelPath,
                    asset.Source,
                    asset.RowId,
                    asset.SourcePath,
                    asset.TerritoryIds,
                    asset.TerritoryNames,
                    asset.SearchTerms))
                .ToArray(),
            capture.StaticResolvedVfxEntries
                .Select(static asset => new ObjectAssetCacheResolvedVfxEntry(
                    asset.Path,
                    asset.Family,
                    asset.Evidence,
                    asset.Sources,
                    asset.Contracts,
                    asset.SearchTerms,
                    asset.Analysis))
                .ToArray(),
            capture.BgModels
                .Where(static asset => asset.IsRuntimeObserved)
                .Where(asset => !staticBgModelPaths.Contains(asset.CacheModel.Path))
                .Select(static asset => asset.CacheModel)
                .ToArray(),
            capture.VfxAssets
                .Where(static asset => asset.SeenFromRuntime)
                .Where(asset => !staticResolvedVfxPaths.Contains(asset.Path))
                .Where(static asset => asset.SupportClass == VfxStandaloneSupportClass.SupportedStandalone)
                .Select(static asset => new ObjectAssetCacheStandaloneVfx(asset.Path, asset.Evidence))
                .ToArray(),
            capture.RuntimeTimelineReferencedVfx
                .Where(static pair => pair.Value.HasEvidence)
                .Where(pair => !staticTimelinePaths.Contains(pair.Key))
                .Select(static pair => new ObjectAssetCacheTimelineReferencedVfxEntry(pair.Key, pair.Value.NormalizedEvidence, pair.Value.Context))
                .ToArray());
    }

    private static bool RemoveStaticTimelineReferencedDuplicates(CatalogAssetState state)
    {
        if (state.StaticTimelineReferencedVfx.Count == 0 || state.RuntimeTimelineReferencedVfx.Count == 0)
        {
            return false;
        }

        bool removedAny = false;
        foreach (string path in state.StaticTimelineReferencedVfx.Keys)
        {
            removedAny |= state.RuntimeTimelineReferencedVfx.Remove(path);
        }

        if (removedAny)
        {
            MarkCacheSectionsDirty(state, ObjectAssetCacheSectionSet.TimelineReferencedVfx);
        }

        return removedAny;
    }

    private sealed record ObjectAssetCacheSaveCapture(
        string? GameVersion,
        ObjectAssetCacheSectionSet Sections,
        IReadOnlyList<string> StaticCollisionPaths,
        IReadOnlyList<GameDataBgObjectAsset> StaticGameDataBgObjects,
        IReadOnlyList<ResolvedVfxPath> StaticResolvedVfxEntries,
        IReadOnlyList<ObservedBgModelState.CacheSaveCapture> BgModels,
        IReadOnlyList<string> StaticBgModelPaths,
        IReadOnlyList<RuntimeVfxAssetState.CacheSaveCapture> VfxAssets,
        IReadOnlyList<string> StaticResolvedVfxPaths,
        IReadOnlyList<KeyValuePair<string, VfxTimelineReferenceInfo>> RuntimeTimelineReferencedVfx,
        IReadOnlyList<string> StaticTimelineReferencedPaths);
}
