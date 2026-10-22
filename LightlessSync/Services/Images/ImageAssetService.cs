using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using LightlessSync.API.Routing;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Images;

/// <summary> downloads, validates, decodes, caches, and owns shared UI images </summary>
public sealed class ImageAssetService : IDisposable
{
    private const long CacheBudgetBytes = 96L * 1024 * 1024;
    private const int MaxConcurrentLoads = 4;
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromMinutes(1);

    private readonly ILogger<ImageAssetService> _logger;
    private readonly ITextureProvider _textureProvider;
    private readonly IFramework _framework;
    private readonly ImageAssetLoader _loader;
    private readonly SemaphoreSlim _loadLimit = new(MaxConcurrentLoads);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;
    private readonly Dictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly HashSet<IDalamudTextureWrap> _pendingTextureDisposals = new(ReferenceEqualityComparer.Instance);

    private long _cacheBytes;
    private long _useSequence;
    private bool _disposed;

    public ImageAssetService(
        ILogger<ImageAssetService> logger,
        ITextureProvider textureProvider,
        IFramework framework,
        HttpClient httpClient,
        [FromKeyedServices(GatewayDirectory.HttpClientKey)] HttpClient serviceHttpClient,
        TokenProvider tokenProvider,
        ServerConfigurationManager serverManager,
        ApiController apiController)
    {
        _logger = logger;
        _textureProvider = textureProvider;
        _framework = framework;
        _loader = new ImageAssetLoader(httpClient, serviceHttpClient, tokenProvider, serverManager, apiController);
        _disposeToken = _disposeCts.Token;
    }

    /// <summary> registers a lazily decoded image bundled with the plugin </summary>
    public ImageAsset GetEmbedded(string key, Func<byte[]> loadBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        string assetKey = $"embedded:{key}";
        RegisterSource(assetKey, ImageAssetSource.Embedded(loadBytes), replace: false);
        return new ImageAsset(assetKey);
    }

    /// <summary> registers replaceable in memory image data owned by the caller's scope </summary>
    public ImageAsset GetTransient(string scope, byte[] bytes, ImageAssetLimits limits)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentNullException.ThrowIfNull(bytes);
        limits.Validate();

        string assetKey = $"memory:{scope}";
        RegisterSource(assetKey, ImageAssetSource.InMemory(() => bytes, limits), replace: true);
        return new ImageAsset(assetKey);
    }

    /// <summary> registers a remote image and returns its stable cache handle </summary>
    public ImageAsset GetRemote(
        string scope,
        string? imageUrl,
        string? revision,
        ImageAsset fallback,
        ImageAssetLimits limits = default)
    {
        if (string.IsNullOrWhiteSpace(imageUrl))
            return fallback;

        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        limits = limits == default ? ImageAssetLimits.Default : limits;
        limits.Validate();

        Uri uri;
        ApiConnectionSession? session;
        try
        {
            (uri, session) = _loader.ResolveUri(imageUrl);
        }
        catch (Exception ex) when (ex is UriFormatException or InvalidOperationException or ArgumentException)
        {
            _logger.LogDebug(ex, "Rejected image asset URL for {AssetScope}", scope);
            return fallback;
        }

        string assetKey = $"remote:{scope}:{ImageAssetLoader.Hash(ImageAssetLoader.GetCacheIdentity(uri, revision))}";
        RegisterSource(assetKey, ImageAssetSource.Remote(uri, session, fallback, limits), replace: true);
        return new ImageAsset(assetKey);
    }

    /// <summary> returns the current texture or fallback without blocking the draw thread </summary>
    public IDalamudTextureWrap? GetTexture(ImageAsset asset)
    {
        CacheEntry? entry;
        lock (_lock)
        {
            entry = GetEntryLocked(asset);
            if (entry is null)
                return null;

            entry.LastUse = ++_useSequence;
            if (entry.Texture is not null)
                return entry.Texture;

            StartLoadLocked(entry);
        }

        return entry.Source.Fallback.IsEmpty ? null : GetTexture(entry.Source.Fallback);
    }

    public IDalamudTextureWrap? GetVisibleTexture(ImageAsset asset)
    {
        lock (_lock)
        {
            CacheEntry? entry = GetEntryLocked(asset);
            if (entry is null)
                return null;

            entry.LastUse = ++_useSequence;
            if (entry.Texture is null)
            {
                StartLoadLocked(entry);
                return null;
            }

            Task<bool> visibility = entry.VisibilityTask ??= CheckVisibilityAsync(entry);
            return visibility.IsCompletedSuccessfully && visibility.Result ? entry.Texture : null;
        }
    }

    /// <summary> returns cached encoded bytes and starts loading when needed </summary>
    public bool TryGetBytes(ImageAsset asset, out ReadOnlyMemory<byte> bytes)
    {
        CacheEntry? entry;
        lock (_lock)
        {
            entry = GetEntryLocked(asset);
            if (entry is null)
            {
                bytes = default;
                return false;
            }

            entry.LastUse = ++_useSequence;
            if (entry.Bytes is not null)
            {
                bytes = entry.Bytes;
                return true;
            }

            StartLoadLocked(entry);
        }

        bytes = default;
        return !entry.Source.Fallback.IsEmpty && TryGetBytes(entry.Source.Fallback, out bytes);
    }

    /// <summary> loads and returns encoded bytes without transferring ownership </summary>
    public Task<ReadOnlyMemory<byte>> GetBytesAsync(ImageAsset asset, CancellationToken cancellationToken = default)
        => GetBytesAsync(asset, useFallback: true, cancellationToken: cancellationToken);

    /// <summary> loads encoded bytes for the requested source without substituting its fallback </summary>
    public Task<ReadOnlyMemory<byte>> GetSourceBytesAsync(ImageAsset asset, CancellationToken cancellationToken = default)
        => GetBytesAsync(asset, useFallback: false, cancellationToken: cancellationToken);

    private async Task<ReadOnlyMemory<byte>> GetBytesAsync(
        ImageAsset asset,
        bool useFallback,
        CancellationToken cancellationToken)
    {
        CacheEntry? entry;
        Task loadTask;
        lock (_lock)
        {
            entry = GetEntryLocked(asset);
            if (entry is null)
                return default;

            entry.LastUse = ++_useSequence;
            loadTask = StartLoadLocked(entry);
        }

        await loadTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        ImageAsset fallback;
        lock (_lock)
        {
            if (!_entries.TryGetValue(entry.Key, out CacheEntry? current) || !ReferenceEquals(current, entry))
                return default;

            if (entry.Bytes is not null)
                return entry.Bytes;

            fallback = entry.Source.Fallback;
        }

        return !useFallback || fallback.IsEmpty
            ? default
            : await GetBytesAsync(fallback, useFallback: true, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary> eagerly loads an image and its fallback when necessary </summary>
    public async Task LoadAsync(ImageAsset asset, CancellationToken cancellationToken = default)
        => _ = await GetBytesAsync(asset, cancellationToken).ConfigureAwait(false);

    /// <summary> releases a non pinned image and its cached data </summary>
    public void Remove(ImageAsset asset)
    {
        if (asset.IsEmpty)
            return;

        IDalamudTextureWrap? texture = null;
        lock (_lock)
        {
            if (!_entries.TryGetValue(asset.Key, out CacheEntry? entry) || entry.Source.IsPinned)
                return;

            _entries.Remove(asset.Key);
            _cacheBytes -= entry.Size;
            texture = entry.Texture;
        }

        DisposeAfterDraw(texture);
    }

    private void RegisterSource(string key, ImageAssetSource source, bool replace)
    {
        IDalamudTextureWrap? replacedTexture = null;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(key, out CacheEntry? current))
            {
                if (!replace || current.Source.Equals(source))
                    return;

                _cacheBytes -= current.Size;
                replacedTexture = current.Texture;
                _entries[key] = new CacheEntry(key, source);
            }
            else
            {
                _entries.Add(key, new CacheEntry(key, source));
            }
        }

        DisposeAfterDraw(replacedTexture);
    }

    private CacheEntry? GetEntryLocked(ImageAsset asset)
    {
        if (_disposed || asset.IsEmpty || !_entries.TryGetValue(asset.Key, out CacheEntry? entry))
            return null;

        return entry;
    }

    private Task StartLoadLocked(CacheEntry entry)
    {
        if (entry.Texture is not null)
            return Task.CompletedTask;

        if (entry.LoadTask is { IsCompleted: false } running)
            return running;

        if (entry.FailedAt is { } failedAt && DateTime.UtcNow - failedAt < FailureRetryDelay)
            return Task.CompletedTask;

        return entry.LoadTask = Task.Run(() => LoadEntryAsync(entry));
    }

    private Task<bool> CheckVisibilityAsync(CacheEntry entry)
        => Task.Run(() =>
        {
            try
            {
                return ImageAssetLoader.HasVisiblePixels(entry.Bytes!);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed checking image visibility for {AssetKey}", entry.Key);
                return false;
            }
        });

    private async Task LoadEntryAsync(CacheEntry entry)
    {
        IDalamudTextureWrap? texture = null;
        List<IDalamudTextureWrap>? evictedTextures = null;
        try
        {
            await _loadLimit.WaitAsync(_disposeToken).ConfigureAwait(false);
            try
            {
                byte[] bytes = entry.Source.LoadBytes is { } loadBytes
                    ? loadBytes()
                    : await _loader.DownloadAsync(entry.Source, _disposeToken).ConfigureAwait(false);
                (int width, int height) = ImageAssetLoader.Validate(bytes, entry.Source.Limits);
                texture = await _textureProvider.CreateFromImageAsync(
                    bytes,
                    $"Lightless image asset: {entry.Key}",
                    _disposeToken).ConfigureAwait(false);

                lock (_lock)
                {
                    if (_disposed || !_entries.TryGetValue(entry.Key, out CacheEntry? current) || !ReferenceEquals(current, entry))
                        return;

                    entry.Bytes = bytes;
                    entry.Texture = texture;
                    entry.Size = bytes.LongLength + ((long)width * height * 4L);
                    entry.FailedAt = null;
                    entry.LastUse = ++_useSequence;
                    _cacheBytes += entry.Size;
                    texture = null;
                    evictedTextures = PruneLocked(entry);
                }

                if (evictedTextures is not null)
                    foreach (IDalamudTextureWrap evictedTexture in evictedTextures)
                        DisposeAfterDraw(evictedTexture);
            }
            finally
            {
                _loadLimit.Release();
            }
        }
        catch (OperationCanceledException) when (_disposeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(entry.Key, out CacheEntry? current) && ReferenceEquals(current, entry))
                    entry.FailedAt = DateTime.UtcNow;
            }

            _logger.LogDebug(ex, "Failed loading image asset {AssetKey}", entry.Key);
        }
        finally
        {
            if (texture is not null)
                DisposeAfterDraw(texture);
        }
    }

    private List<IDalamudTextureWrap>? PruneLocked(CacheEntry protectedEntry)
    {
        if (_cacheBytes <= CacheBudgetBytes)
            return null;

        List<IDalamudTextureWrap> evictedTextures = [];
        foreach (CacheEntry candidate in _entries.Values
                     .Where(entry => !ReferenceEquals(entry, protectedEntry) && !entry.Source.IsPinned && entry.Texture is not null)
                     .OrderBy(entry => entry.LastUse)
                     .ToArray())
        {
            _entries[candidate.Key] = new CacheEntry(candidate.Key, candidate.Source);
            _cacheBytes -= candidate.Size;
            evictedTextures.Add(candidate.Texture!);
            if (_cacheBytes <= CacheBudgetBytes)
                break;
        }

        return evictedTextures;
    }

    private void DisposeAfterDraw(IDalamudTextureWrap? texture)
    {
        if (texture is null)
            return;

        bool disposeNow;
        lock (_lock)
        {
            disposeNow = _disposed || _framework.IsFrameworkUnloading;
            if (!disposeNow && !_pendingTextureDisposals.Add(texture))
                return;
        }

        if (disposeNow)
        {
            texture.Dispose();
            return;
        }

        _ = DisposeAfterDrawAsync(texture);
    }

    private async Task DisposeAfterDrawAsync(IDalamudTextureWrap texture)
    {
        try
        {
            await _framework.RunOnTick(() => DisposePendingTexture(texture), delayTicks: 2).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            DisposePendingTexture(texture);
        }
        catch (Exception ex)
        {
            DisposePendingTexture(texture);
            _logger.LogWarning(ex, "Failed to defer image texture disposal");
        }
    }

    private void DisposePendingTexture(IDalamudTextureWrap texture)
    {
        lock (_lock)
        {
            if (!_pendingTextureDisposals.Remove(texture))
                return;
        }
        texture.Dispose();
    }

    public void Dispose()
    {
        IDalamudTextureWrap[] textures;
        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            textures = _entries.Values.Select(entry => entry.Texture).OfType<IDalamudTextureWrap>()
                .Concat(_pendingTextureDisposals).Distinct<IDalamudTextureWrap>(ReferenceEqualityComparer.Instance).ToArray();
            _pendingTextureDisposals.Clear();
            _entries.Clear();
            _cacheBytes = 0;
        }

        _disposeCts.Cancel();
        foreach (IDalamudTextureWrap texture in textures)
            texture.Dispose();

        _disposeCts.Dispose();
    }

    private sealed class CacheEntry(string key, ImageAssetSource source)
    {
        public string Key { get; } = key;
        public ImageAssetSource Source { get; } = source;
        public byte[]? Bytes;
        public IDalamudTextureWrap? Texture;
        public Task<bool>? VisibilityTask;
        public Task? LoadTask;
        public DateTime? FailedAt;
        public long LastUse;
        public long Size;
    }
}
