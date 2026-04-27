using Dalamud.Plugin.Services;
using LightlessSync.Objects.Assets;
using Microsoft.Extensions.Logging;
using System.Diagnostics.CodeAnalysis;

namespace LightlessSync.Objects.Catalog;

/// <summary>
/// Provides cached object catalog data and preview model resolution.
/// </summary>
internal interface IObjectCatalogService
{
    /// <summary>
    /// Gets whether the catalog has finished loading.
    /// </summary>
    bool IsReady { get; }

    /// <summary>
    /// Gets whether the catalog is currently loading in the background.
    /// </summary>
    bool IsLoading { get; }

    /// <summary>
    /// Gets whether the most recent background load failed.
    /// </summary>
    bool HasFailed { get; }

    /// <summary>
    /// Gets the current warmup status text.
    /// </summary>
    string StatusText { get; }

    /// <summary>
    /// Starts background catalog warmup if needed.
    /// </summary>
    void EnsureWarmup();

    /// <summary>
    /// Gets the cached object catalog if it is already ready.
    /// </summary>
    /// <param name="catalog">The ready catalog when available.</param>
    /// <returns>true when the catalog is already ready.</returns>
    bool TryGetCatalog([NotNullWhen(true)] out ObjectCatalogData? catalog);

    /// <summary>
    /// Gets the cached object catalog, blocking until it is ready if needed.
    /// </summary>
    /// <returns>The current object catalog.</returns>
    ObjectCatalogData GetCatalog();

    /// <summary>
    /// Resolves preview model paths for the given catalog entry path.
    /// </summary>
    /// <param name="kind">The catalog kind to resolve.</param>
    /// <param name="path">The source asset path from the catalog entry.</param>
    /// <returns>The previewable model paths for that entry.</returns>
    IReadOnlyList<string> ResolvePreviewModelPaths(ObjectCatalogKind kind, string path);

    /// <summary>
    /// Resolves preview models for the given catalog entry path.
    /// </summary>
    /// <param name="kind">The catalog kind to resolve.</param>
    /// <param name="path">The source asset path from the catalog entry.</param>
    /// <returns>The previewable models for that entry.</returns>
    IReadOnlyList<PreviewModelInfo> ResolvePreviewModels(ObjectCatalogKind kind, string path);
}

internal sealed class ObjectCatalogService : IObjectCatalogService, IDisposable
{
    private readonly ILogger<ObjectCatalogService> _logger;
    private readonly ObjectWarmupState<ObjectCatalogData> _warmupState;
    private readonly Lock _updateLock = new();
    private readonly IObjectAssetIndex _assetIndex;
    private readonly ObjectCatalogBuilder _builder;

    private int _disposeRequested;
    private Task? _projectionUpdateTask;
    private bool _projectionUpdateRequested;
    private long _appliedBgObjectSectionVersion = -1;
    private long _appliedStandaloneVfxSectionVersion = -1;

    public ObjectCatalogService(
        ILogger<ObjectCatalogService> logger,
        IDataManager gameData,
        IObjectAssetIndex assetIndex)
    {
        _logger = logger;
        _assetIndex = assetIndex;
        _builder = new ObjectCatalogBuilder(gameData, assetIndex);
        _warmupState = new ObjectWarmupState<ObjectCatalogData>(
            logger,
            BuildCatalog,
            "waiting to load object catalog",
            "building object catalog",
            "object catalog ready",
            "object catalog load failed",
            "failed to build object catalog in background");
        _assetIndex.AssetsChanged += HandleCatalogAssetsChanged;
    }

    public bool IsReady
        => _warmupState.IsReady;

    public bool IsLoading
        => _warmupState.IsLoading;

    public bool HasFailed
        => _warmupState.HasFailed;

    public string StatusText
        => _warmupState.StatusText;

    public void EnsureWarmup()
        => _warmupState.EnsureWarmup();

    public bool TryGetCatalog([NotNullWhen(true)] out ObjectCatalogData? catalog)
        => _warmupState.TryGetValue(out catalog);

    public ObjectCatalogData GetCatalog()
        => _warmupState.GetValue();

    public IReadOnlyList<string> ResolvePreviewModelPaths(ObjectCatalogKind kind, string path)
    {
        var normalizedPath = ObjectPathRules.NormalizeGamePath(path);
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            return [];
        }

        return GetCatalog().ResolvePreviewModelPaths(kind, normalizedPath);
    }

    public IReadOnlyList<PreviewModelInfo> ResolvePreviewModels(ObjectCatalogKind kind, string path)
    {
        var normalizedPath = ObjectPathRules.NormalizeGamePath(path);
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            return [];
        }

        return GetCatalog().ResolvePreviewModels(kind, normalizedPath);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeRequested, 1) != 0)
        {
            return;
        }

        _assetIndex.AssetsChanged -= HandleCatalogAssetsChanged;
    }

    private ObjectCatalogData BuildCatalog()
    {
        _assetIndex.EnsureWarmup();

        long bgObjectSectionVersion = _assetIndex.GetBgObjectSectionVersion();
        long standaloneVfxSectionVersion = _assetIndex.GetStandaloneVfxSectionVersion();
        ObjectCatalogData catalog = _builder.Build();
        _appliedBgObjectSectionVersion = bgObjectSectionVersion;
        _appliedStandaloneVfxSectionVersion = standaloneVfxSectionVersion;

        _logger.LogInformation(
            "built object catalog with {TotalCount} entries, {FurnitureCount} furniture entries, {BgObjectCount} bgobject entries, {VfxCount} vfx entries",
            catalog.EntryCount,
            catalog.Furniture.Count,
            catalog.BgObjects.Count,
            catalog.Vfx.Count);

        return catalog;
    }

    private void HandleCatalogAssetsChanged()
    {
        ScheduleProjectionUpdate();
    }

    private void ScheduleProjectionUpdate()
    {
        if (Volatile.Read(ref _disposeRequested) != 0)
        {
            return;
        }

        lock (_updateLock)
        {
            if (Volatile.Read(ref _disposeRequested) != 0)
            {
                return;
            }

            _projectionUpdateRequested = true;
            if (_projectionUpdateTask is { IsCompleted: false })
            {
                return;
            }

            _projectionUpdateTask = Task.Run(ProcessProjectionUpdates);
        }
    }

    private void ProcessProjectionUpdates()
    {
        while (Volatile.Read(ref _disposeRequested) == 0)
        {
            lock (_updateLock)
            {
                if (!_projectionUpdateRequested)
                {
                    _projectionUpdateTask = null;
                    return;
                }

                _projectionUpdateRequested = false;
            }

            try
            {
                ApplyProjectionUpdate(_warmupState.GetValue());
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "failed to update object catalog projection");
            }

            lock (_updateLock)
            {
                if (!_projectionUpdateRequested)
                {
                    _projectionUpdateTask = null;
                    return;
                }
            }
        }
    }

    private void ApplyProjectionUpdate(ObjectCatalogData catalog)
    {
        if (Volatile.Read(ref _disposeRequested) != 0)
        {
            return;
        }

        _assetIndex.EnsureWarmup();

        IReadOnlyList<ObjectCatalogEntry>? bgObjectEntries = null;
        IReadOnlyList<ObjectCatalogEntry>? vfxEntries = null;
        long bgObjectSectionVersion = _assetIndex.GetBgObjectSectionVersion();
        if (bgObjectSectionVersion != _appliedBgObjectSectionVersion)
        {
            bgObjectEntries = _builder.BuildBgObjectEntries();
        }

        long standaloneVfxSectionVersion = _assetIndex.GetStandaloneVfxSectionVersion();
        if (standaloneVfxSectionVersion != _appliedStandaloneVfxSectionVersion)
        {
            vfxEntries = _builder.BuildVfxEntries();
        }

        if (bgObjectEntries is null && vfxEntries is null)
        {
            return;
        }

        catalog.ReplaceSections(
            bgObjectEntries: bgObjectEntries,
            vfxEntries: vfxEntries);

        if (bgObjectEntries is not null)
        {
            _appliedBgObjectSectionVersion = bgObjectSectionVersion;
        }

        if (vfxEntries is not null)
        {
            _appliedStandaloneVfxSectionVersion = standaloneVfxSectionVersion;
        }
    }
}
