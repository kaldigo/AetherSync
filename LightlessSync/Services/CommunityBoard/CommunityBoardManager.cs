using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.Services.CommunityBoard;

public sealed class CommunityBoardManager : DisposableMediatorSubscriberBase
{
    public const int RefreshCooldownSeconds = 60;

    private readonly ApiController _apiController;
    private readonly ConcurrentDictionary<string, byte[]> _imageBytesByEtag = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private IReadOnlyList<PostingDto> _postings = Array.Empty<PostingDto>();
    private World? _lastWorld;
    private DateTime _lastRefreshUtc = DateTime.MinValue;
    private byte[]? _defaultImageBytes;
    private byte[]? _defaultBannerBytes;

    public byte[] DefaultImageBytes
        => _defaultImageBytes ??= Convert.FromBase64String(LightlessProfileManager._lightlessLogo);

    public byte[] DefaultBannerBytes
        => _defaultBannerBytes ??= Convert.FromBase64String(LightlessProfileManager._lightlessBanner);

    public CommunityBoardManager(ILogger<CommunityBoardManager> logger, LightlessMediator mediator,
        ApiController apiController) : base(logger, mediator)
    {
        _apiController = apiController;

        Mediator.Subscribe<DisconnectedMessage>(this, _ =>
        {
            _postings = Array.Empty<PostingDto>();
            _imageBytesByEtag.Clear();
            _lastWorld = null;
            _lastRefreshUtc = DateTime.MinValue;
            Mediator.Publish(new CommunityBoardUpdatedMessage());
        });
    }

    public IReadOnlyList<PostingDto> Postings => _postings;
    public World? LastWorld => _lastWorld;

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
        if (!force && TimeUntilNextRefresh() > TimeSpan.Zero)
            return;

        if (!await _refreshLock.WaitAsync(0).ConfigureAwait(false))
            return;

        try
        {
            _lastWorld = callerWorld;
            var list = await _apiController.CommunityBoardGetPostings(callerWorld).ConfigureAwait(false);
            _postings = list ?? new List<PostingDto>();
            _lastRefreshUtc = DateTime.UtcNow;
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

    public Task<byte[]?> GetImageBytesAsync(PostingDto posting)
        => FetchCachedAsync(posting.Guid, "img", posting.ImageUrl, posting.ImageETag);

    public Task<byte[]?> GetBannerBytesAsync(PostingDto posting)
        => FetchCachedAsync(posting.Guid, "banner", posting.BannerImageUrl, posting.BannerImageETag);

    public bool TryGetImageBytes(PostingDto posting, out byte[] bytes)
        => TryGetCached(posting.Guid, "img", posting.ImageUrl, posting.ImageETag, out bytes);

    public bool TryGetBannerBytes(PostingDto posting, out byte[] bytes)
        => TryGetCached(posting.Guid, "banner", posting.BannerImageUrl, posting.BannerImageETag, out bytes);

    public void InvalidateImage(Guid postingGuid)
    {
        var prefix = postingGuid.ToString("N");
        foreach (var key in _imageBytesByEtag.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            _imageBytesByEtag.TryRemove(key, out _);
    }

    private async Task<byte[]?> FetchCachedAsync(Guid guid, string slot, string? url, string? etag)
    {
        if (string.IsNullOrEmpty(url)) return null;

        var key = $"{guid:N}:{slot}:{etag ?? string.Empty}";
        if (_imageBytesByEtag.TryGetValue(key, out var cached))
            return cached;

        try
        {
            var bytes = await _apiController.GetProfileImageBytesAsync(url).ConfigureAwait(false);
            if (bytes.Length == 0) return null;
            _imageBytesByEtag[key] = bytes;
            return bytes;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed fetching posting {slot} for {guid}", slot, guid);
            return null;
        }
    }

    private bool TryGetCached(Guid guid, string slot, string? url, string? etag, out byte[] bytes)
    {
        if (string.IsNullOrEmpty(url))
        {
            bytes = Array.Empty<byte>();
            return false;
        }

        var key = $"{guid:N}:{slot}:{etag ?? string.Empty}";
        if (_imageBytesByEtag.TryGetValue(key, out var cached))
        {
            bytes = cached;
            return true;
        }

        bytes = Array.Empty<byte>();
        return false;
    }

    public PostingDto? FindByGuid(Guid postingGuid)
        => _postings.FirstOrDefault(p => p.Guid == postingGuid);

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        _refreshLock.Dispose();
        _imageBytesByEtag.Clear();
    }
}
