using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.CommunityBoard;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Numerics;

namespace LightlessSync.UI.CommunityBoard;

public partial class CommunityBoardUi : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly LightlessConfigService _configService;
    private readonly CommunityBoardManager _manager;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly UiSharedService _uiSharedService;
    private readonly AnimatedHeader _animatedHeader = new();

    private readonly ConcurrentDictionary<Guid, IDalamudTextureWrap?> _cardTextures = new();
    private readonly ConcurrentDictionary<Guid, byte[]> _cardBytes = new();
    private readonly HashSet<Guid> _imageFetchInFlight = new();
    private IDalamudTextureWrap? _defaultCardTexture;

    private readonly HashSet<World> _worldFilters = new();
    private string _searchQuery = string.Empty;
    private NsfwFilter _nsfwFilter = NsfwFilter.All;
    private bool _refreshRequestedOnOpen;
    private bool _isManualRefreshing;
    private bool _adminView;

    private enum NsfwFilter
    {
        All,
        SfwOnly,
        NsfwOnly,
    }

    public CommunityBoardUi(
        ILogger<CommunityBoardUi> logger,
        LightlessMediator mediator,
        ApiController apiController,
        UiSharedService uiSharedService,
        LightlessConfigService configService,
        CommunityBoardManager manager,
        DalamudUtilService dalamudUtilService,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Community Board###LightlessSyncCommunityBoard", performanceCollectorService)
    {
        _apiController = apiController;
        _uiSharedService = uiSharedService;
        _configService = configService;
        _manager = manager;
        _dalamudUtilService = dalamudUtilService;

        _animatedHeader.Height = 120f;
        _animatedHeader.EnableBottomGradient = true;
        _animatedHeader.GradientHeight = 150f;

        WindowBuilder.For(this)
            .AllowPinning(true)
            .AllowClickthrough(false)
            .SetSizeConstraints(new Vector2(900f, 620f), new Vector2(float.MaxValue, float.MaxValue))
            .Apply();

        Mediator.Subscribe<OpenCommunityBoardMessage>(this, _ => Toggle());
        Mediator.Subscribe<DisconnectedMessage>(this, _ => IsOpen = false);
        Mediator.Subscribe<CommunityBoardUpdatedMessage>(this, _ => { /* triggers redraw via mediator subscribe cycle */ });
    }

    public override void OnOpen()
    {
        _refreshRequestedOnOpen = true;
        _animatedHeader.EnableParticles = _configService.Current.EnableParticleEffects;
    }

    public override void OnClose()
    {
        _animatedHeader.ClearParticles();
        ClearTextures();
        base.OnClose();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        ClearTextures();
    }

    private void ClearTextures()
    {
        foreach (var (_, wrap) in _cardTextures)
            wrap?.Dispose();
        _cardTextures.Clear();
        _cardBytes.Clear();
        _imageFetchInFlight.Clear();
        _defaultCardTexture?.Dispose();
        _defaultCardTexture = null;
    }

    protected override void DrawInternal()
    {
        if (_refreshRequestedOnOpen)
        {
            _refreshRequestedOnOpen = false;
            _ = RefreshAsync();
        }

        var contentWidth = ImGui.GetContentRegionAvail().X;
        _animatedHeader.Draw(contentWidth, (_, _) => { });

        ImGuiHelpers.ScaledDummy(28f);
        using (_uiSharedService.UidFont.Push())
        {
            var title = "Community Board";
            var titleSize = ImGui.CalcTextSize(title);
            ImGui.SetCursorPosX((contentWidth - titleSize.X) * 0.5f);
            ImGui.TextUnformatted(title);
        }
        ImGuiHelpers.ScaledDummy(22f);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(14f);

        var bodyHeight = ImGui.GetContentRegionAvail().Y;
        DrawToolbar();
        ImGuiHelpers.ScaledDummy(4f);
        DrawMainColumn(ImGui.GetContentRegionAvail().Y);
    }

    private async Task RefreshAsync()
    {
        var world = ResolvePlayerWorld();
        if (world == null) return;
        _isManualRefreshing = true;
        try
        {
            await _manager.RefreshAsync(world.Value).ConfigureAwait(false);
        }
        finally
        {
            _isManualRefreshing = false;
        }
    }

    private World? ResolvePlayerWorld()
    {
        try
        {
            var id = _dalamudUtilService.GetWorldId();
            if (id == 0) return null;
            return (World)(int)id;
        }
        catch
        {
            return null;
        }
    }

    private IEnumerable<PostingDto> FilteredPostings()
    {
        var ownUid = _apiController.UID;
        var trimmedSearch = _searchQuery.Trim();

        // Mods/admins receive every posting from the server. When Admin View is off we mirror
        // what a regular user would see by clipping to the caller's visible worlds.
        HashSet<World>? visibleScope = null;
        if (_apiController.IsModeratorOrAdmin && !_adminView)
        {
            var player = ResolvePlayerWorld();
            if (player != null)
                visibleScope = FfxivTravelMap.GetVisibleWorlds(player.Value).ToHashSet();
        }

        foreach (var p in _manager.Postings)
        {
            if (string.Equals(p.UserUID, ownUid, StringComparison.Ordinal))
                continue;
            if (visibleScope != null && !visibleScope.Contains(p.ServerId))
                continue;
            if (_worldFilters.Count > 0 && !_worldFilters.Contains(p.ServerId))
                continue;
            if (_nsfwFilter == NsfwFilter.SfwOnly && p.IsNSFW) continue;
            if (_nsfwFilter == NsfwFilter.NsfwOnly && !p.IsNSFW) continue;
            if (trimmedSearch.Length > 0
                && (p.Title?.IndexOf(trimmedSearch, StringComparison.OrdinalIgnoreCase) ?? -1) < 0)
                continue;
            yield return p;
        }
    }

    private IDalamudTextureWrap? EnsureTexture(PostingDto posting)
    {
        if (string.IsNullOrEmpty(posting.ImageUrl))
            return _defaultCardTexture ??= _uiSharedService.LoadImage(_manager.DefaultImageBytes);

        if (_manager.TryGetImageBytes(posting, out var bytes))
        {
            if (!_cardBytes.TryGetValue(posting.Guid, out var prev) || !prev.SequenceEqual(bytes))
            {
                if (_cardTextures.TryGetValue(posting.Guid, out var oldWrap))
                    oldWrap?.Dispose();
                var wrap = _uiSharedService.LoadImage(bytes);
                _cardTextures[posting.Guid] = wrap;
                _cardBytes[posting.Guid] = bytes;
            }

            _cardTextures.TryGetValue(posting.Guid, out var existing);
            return existing;
        }

        QueueImageFetch(posting);
        return null;
    }

    private void QueueImageFetch(PostingDto posting)
    {
        lock (_imageFetchInFlight)
        {
            if (!_imageFetchInFlight.Add(posting.Guid)) return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _manager.GetImageBytesAsync(posting).ConfigureAwait(false);
            }
            finally
            {
                lock (_imageFetchInFlight)
                {
                    _imageFetchInFlight.Remove(posting.Guid);
                }
            }
        });
    }
}
