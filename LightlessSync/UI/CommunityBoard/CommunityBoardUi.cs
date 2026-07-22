using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.CommunityBoard;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI.CommunityBoard;

public partial class CommunityBoardUi : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly LightlessConfigService _configService;
    private readonly CommunityBoardManager _manager;
    private readonly ImageAssetService _imageAssets;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly UiSharedService _uiSharedService;
    private readonly CommunityBoardPromotionUi _promotion;
    private readonly AnimatedHeader _animatedHeader = new();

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
        CommunityBoardPromotionUi promotion,
        ImageAssetService imageAssets,
        DalamudUtilService dalamudUtilService,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Community Board###LightlessSyncCommunityBoard", performanceCollectorService)
    {
        _apiController = apiController;
        _uiSharedService = uiSharedService;
        _configService = configService;
        _manager = manager;
        _promotion = promotion;
        _imageAssets = imageAssets;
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
        _promotion.MarkSeen();
        _animatedHeader.EnableParticles = _configService.Current.EnableParticleEffects;
    }

    public override void OnClose()
    {
        _animatedHeader.ClearParticles();
        base.OnClose();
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

        DrawToolbar();
        ImGuiHelpers.ScaledDummy(4f);
        DrawMainColumn(ImGui.GetContentRegionAvail().Y);
    }

    private async Task RefreshAsync()
    {
        if (!_dalamudUtilService.TryGetCurrentWorld(out World world))
            return;

        _isManualRefreshing = true;
        try
        {
            await _manager.RefreshAsync(world).ConfigureAwait(false);
        }
        finally
        {
            _isManualRefreshing = false;
        }
    }

    private IEnumerable<PostingDto> FilteredPostings()
    {
        var ownUid = _apiController.UID;
        var trimmedSearch = _searchQuery.Trim();

        // Mods/admins receive every posting from the server. When Admin View is off we mirror
        // what a regular user would see by clipping to the caller's visible worlds.
        IReadOnlySet<World>? visibleScope = null;
        if (_apiController.IsModeratorOrAdmin && !_adminView && _manager.LastWorld is not null)
            visibleScope = _manager.VisibleWorlds;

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

    private IDalamudTextureWrap? GetTexture(PostingDto posting)
        => _imageAssets.GetTexture(_manager.GetImage(posting));
}
