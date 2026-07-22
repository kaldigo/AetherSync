using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.Services.CommunityBoard;

public sealed class CommunityBoardManager : DisposableMediatorSubscriberBase
{
    public const int RefreshCooldownSeconds = 60;

    private readonly ApiController _apiController;
    private readonly ImageAssetService _imageAssets;
    private readonly ConcurrentDictionary<PostingAssetKey, ImageAsset> _assets = new();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly ImageAsset _defaultImage;
    private readonly ImageAsset _defaultBanner;

    private IReadOnlyList<PostingDto> _postings = [];
    private IReadOnlySet<World> _visibleWorlds = new HashSet<World>();
    private World? _lastWorld;
    private DateTime _lastRefreshUtc = DateTime.MinValue;
    private int _version;
    private int _refreshPending;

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

        Mediator.Subscribe<DisconnectedMessage>(this, _ =>
        {
            _postings = [];
            _visibleWorlds = new HashSet<World>();
            ClearAssets();
            _lastWorld = null;
            _lastRefreshUtc = DateTime.MinValue;
            Interlocked.Increment(ref _version);
            Mediator.Publish(new CommunityBoardUpdatedMessage());
        });
    }

    public IReadOnlyList<PostingDto> Postings => _postings;
    public IReadOnlySet<World> VisibleWorlds => _visibleWorlds;
    public World? LastWorld => _lastWorld;
    public int Version => Volatile.Read(ref _version);

    public void RequestRefresh(World world)
    {
        if ((_lastWorld == world && TimeUntilNextRefresh() > TimeSpan.Zero)
            || Interlocked.Exchange(ref _refreshPending, 1) != 0)
            return;

        _ = RefreshRequestedAsync(world);
    }

    public TimeSpan TimeUntilNextRefresh()
    {
        if (_lastRefreshUtc == DateTime.MinValue) return TimeSpan.Zero;
        var remaining = TimeSpan.FromSeconds(RefreshCooldownSeconds) - (DateTime.UtcNow - _lastRefreshUtc);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    public PostingDto? OwnPosting
    {
        get
        {
            var uid = _apiController.UID;
            if (string.IsNullOrEmpty(uid)) return null;
            return _postings.FirstOrDefault(p => string.Equals(p.UserUID, uid, StringComparison.Ordinal));
        }
    }

    public async Task RefreshAsync(World callerWorld, bool force = false)
    {
        if (!force && _lastWorld == callerWorld && TimeUntilNextRefresh() > TimeSpan.Zero)
            return;

        if (!await _refreshLock.WaitAsync(0).ConfigureAwait(false))
            return;

        try
        {
            if (_lastWorld != callerWorld)
            {
                _lastWorld = callerWorld;
                _visibleWorlds = FfxivTravelMap.GetVisibleWorlds(callerWorld).ToHashSet();
            }

            _lastRefreshUtc = DateTime.UtcNow;
            var list = await _apiController.CommunityBoardGetPostings(callerWorld).ConfigureAwait(false);
            _postings = list ?? [];
            PruneAssets();
            Interlocked.Increment(ref _version);
            Mediator.Publish(new CommunityBoardUpdatedMessage());
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to refresh community board");
        }
        finally
        {
            _refreshLock.Release();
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

    private void ClearAssets()
    {
        foreach (ImageAsset asset in _assets.Values)
            _imageAssets.Remove(asset);

        _assets.Clear();
    }

    private void PruneAssets()
    {
        var active = new HashSet<PostingAssetKey>(_postings.Count * 2);
        foreach (PostingDto posting in _postings)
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

        return _assets.GetOrAdd(
            key,
            _ => _imageAssets.GetRemote($"community:{posting.Guid:N}:{slot}", url, key.Revision, fallback, limits));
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
        => _postings.FirstOrDefault(p => p.Guid == postingGuid);

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
            return;

        ClearAssets();
        _refreshLock.Dispose();
    }

    private readonly record struct PostingAssetKey(Guid Posting, string Slot, string Url, string Revision);
}
