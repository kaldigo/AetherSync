using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.Services.CommunityBoard;

public sealed class CommunityBoardManager : DisposableMediatorSubscriberBase
{
    public const int RefreshCooldownSeconds = 60;

    private readonly ApiController _apiController;
    private readonly ImageAssetService _imageAssets;
    private readonly ConcurrentDictionary<PostingAssetKey, ImageAsset> _assets = new();
    private readonly Lock _stateLock = new();
    private readonly ImageAsset _defaultImage;
    private readonly ImageAsset _defaultBanner;

    private IReadOnlyList<PostingDto> _postings = [];
    private IReadOnlySet<World> _visibleWorlds = new HashSet<World>();
    private World? _lastWorld;
    private DateTime _lastRefreshUtc = DateTime.MinValue;
    private long _connectionGeneration;
    private int _version;
    private int _refreshPending;
    private bool _refreshing;
    private bool _disposed;

    public CommunityBoardManager(
        ILogger<CommunityBoardManager> logger,
        LightlessMediator mediator,
        ApiController apiController,
        ImageAssetService imageAssets)
        : base(logger, mediator)
    {
        _apiController = apiController;
        _imageAssets = imageAssets;
        _defaultImage = imageAssets.GetEmbedded(
            "profile:logo",
            static () => Convert.FromBase64String(LightlessProfileManager._lightlessLogo));
        _defaultBanner = imageAssets.GetEmbedded(
            "profile:banner",
            static () => Convert.FromBase64String(LightlessProfileManager._lightlessBanner));

        Mediator.Subscribe<ActiveServerChangedMessage>(this, _ => ClearConnectionState());
        Mediator.Subscribe<DisconnectedMessage>(this, _ => ClearConnectionState());
    }

    public IReadOnlyList<PostingDto> Postings
    {
        get
        {
            lock (_stateLock)
                return _postings;
        }
    }

    public IReadOnlySet<World> VisibleWorlds
    {
        get
        {
            lock (_stateLock)
                return _visibleWorlds;
        }
    }

    public World? LastWorld
    {
        get
        {
            lock (_stateLock)
                return _lastWorld;
        }
    }

    public int Version => Volatile.Read(ref _version);

    public void RequestRefresh(World world)
    {
        lock (_stateLock)
        {
            if (_disposed || (_lastWorld == world && TimeUntilNextRefreshLocked() > TimeSpan.Zero))
                return;
        }

        if (Interlocked.Exchange(ref _refreshPending, 1) != 0)
            return;

        _ = RefreshRequestedAsync(world);
    }

    public TimeSpan TimeUntilNextRefresh()
    {
        lock (_stateLock)
            return TimeUntilNextRefreshLocked();
    }

    private TimeSpan TimeUntilNextRefreshLocked()
    {
        if (_lastRefreshUtc == DateTime.MinValue)
            return TimeSpan.Zero;

        var remaining = TimeSpan.FromSeconds(RefreshCooldownSeconds) - (DateTime.UtcNow - _lastRefreshUtc);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    public PostingDto? OwnPosting
    {
        get
        {
            var uid = _apiController.UID;
            if (string.IsNullOrEmpty(uid)) return null;

            lock (_stateLock)
                return _postings.FirstOrDefault(p => string.Equals(p.UserUID, uid, StringComparison.Ordinal));
        }
    }

    public async Task RefreshAsync(World callerWorld, bool force = false)
    {
        lock (_stateLock)
        {
            if (_disposed || _refreshing
                || (!force && _lastWorld == callerWorld && TimeUntilNextRefreshLocked() > TimeSpan.Zero))
                return;

            _refreshing = true;
        }

        ApiConnectionSession? session = null;
        try
        {
            session = _apiController.ConnectionSession;
            if (session is null)
                return;

            long generation;
            lock (_stateLock)
            {
                if (_disposed)
                    return;

                generation = _connectionGeneration;
            }

            var list = await _apiController
                .CommunityBoardGetPostings(session, callerWorld, CancellationToken.None)
                .ConfigureAwait(false);
            IReadOnlyList<PostingDto> postings = list ?? [];
            lock (_stateLock)
            {
                if (_disposed || generation != _connectionGeneration
                    || !ReferenceEquals(session, _apiController.ConnectionSession))
                {
                    return;
                }

                _lastWorld = callerWorld;
                _visibleWorlds = FfxivTravelMap.GetVisibleWorlds(callerWorld).ToHashSet();
                _lastRefreshUtc = DateTime.UtcNow;
                _postings = postings;
                PruneAssets(postings);
                Interlocked.Increment(ref _version);
            }

            Mediator.Publish(new CommunityBoardUpdatedMessage());
        }
        catch (OperationCanceledException) when (session?.Lifetime.IsCancellationRequested == true)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to refresh community board");
        }
        finally
        {
            lock (_stateLock)
                _refreshing = false;
        }
    }

    public ImageAsset GetImage(PostingDto posting)
        => GetAsset(posting, "image", posting.ImageUrl, posting.ImageETag, _defaultImage, ImageAssetLimits.Thumbnail);

    public ImageAsset GetBanner(PostingDto posting)
        => GetAsset(posting, "banner", posting.BannerImageUrl, posting.BannerImageETag, _defaultBanner, ImageAssetLimits.Banner);

    public Task<byte[]?> GetImageBytesAsync(PostingDto posting)
        => GetBytesAsync(GetImage(posting), _defaultImage);

    public Task<byte[]?> GetBannerBytesAsync(PostingDto posting)
        => GetBytesAsync(GetBanner(posting), _defaultBanner);

    public void InvalidateImages(PostingDto posting)
    {
        foreach ((PostingAssetKey key, ImageAsset asset) in _assets)
        {
            if (key.Posting == posting.Guid && _assets.TryRemove(key, out _))
                _imageAssets.Remove(asset);
        }
    }

    private async Task RefreshRequestedAsync(World world)
    {
        try
        {
            await RefreshAsync(world).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _refreshPending, 0);
        }
    }

    private void ClearConnectionState()
    {
        lock (_stateLock)
        {
            if (_disposed)
                return;

            ClearConnectionStateLocked();
        }

        Mediator.Publish(new CommunityBoardUpdatedMessage());
    }

    private void ClearConnectionStateLocked()
    {
        _connectionGeneration++;
        _postings = [];
        _visibleWorlds = new HashSet<World>();
        _lastWorld = null;
        _lastRefreshUtc = DateTime.MinValue;
        ClearAssets();
        Interlocked.Increment(ref _version);
    }

    private void ClearAssets()
    {
        foreach (ImageAsset asset in _assets.Values)
            _imageAssets.Remove(asset);

        _assets.Clear();
    }

    private void PruneAssets(IReadOnlyList<PostingDto> postings)
    {
        var active = new HashSet<PostingAssetKey>(postings.Count * 2);
        foreach (PostingDto posting in postings)
        {
            AddAssetKey(active, posting, "image", posting.ImageUrl, posting.ImageETag);
            AddAssetKey(active, posting, "banner", posting.BannerImageUrl, posting.BannerImageETag);
        }

        foreach ((PostingAssetKey key, ImageAsset asset) in _assets)
        {
            if (!active.Contains(key) && _assets.TryRemove(key, out _))
                _imageAssets.Remove(asset);
        }
    }

    private static void AddAssetKey(HashSet<PostingAssetKey> keys, PostingDto posting, string slot, string? url, string? revision)
    {
        if (CreateAssetKey(posting, slot, url, revision) is { } key)
            keys.Add(key);
    }

    private ImageAsset GetAsset(
        PostingDto posting,
        string slot,
        string? url,
        string? revision,
        ImageAsset fallback,
        ImageAssetLimits limits)
    {
        if (CreateAssetKey(posting, slot, url, revision) is not { } key)
            return fallback;

        lock (_stateLock)
        {
            if (_disposed)
                return fallback;

            return _assets.GetOrAdd(
                key,
                _ => _imageAssets.GetRemote($"community:{posting.Guid:N}:{slot}", url, key.Revision, fallback, limits));
        }
    }

    private static PostingAssetKey? CreateAssetKey(PostingDto posting, string slot, string? url, string? revision)
        => string.IsNullOrWhiteSpace(url) ? null : new PostingAssetKey(posting.Guid, slot, url, revision ?? url);

    private async Task<byte[]?> GetBytesAsync(ImageAsset asset, ImageAsset fallback)
    {
        if (asset == fallback)
            return null;

        ReadOnlyMemory<byte> bytes = await _imageAssets.GetSourceBytesAsync(asset).ConfigureAwait(false);
        return bytes.IsEmpty ? null : bytes.ToArray();
    }

    public PostingDto? FindByGuid(Guid postingGuid)
    {
        lock (_stateLock)
            return _postings.FirstOrDefault(p => p.Guid == postingGuid);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
            return;

        lock (_stateLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            ClearConnectionStateLocked();
        }
    }

    private readonly record struct PostingAssetKey(Guid Posting, string Slot, string Url, string Revision);
}
