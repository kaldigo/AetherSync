using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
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
    private readonly HashSet<World> _effectiveWorldFilters = new();
    private string _searchQuery = string.Empty;
    private CommunityBoardNsfwFilter _nsfwFilter = CommunityBoardNsfwFilter.All;
    private bool _refreshRequestedOnOpen;
    private bool _isManualRefreshing;
    private bool _adminView;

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

        _worldFilters.UnionWith(_configService.Current.CommunityBoardWorldFilters);
        _nsfwFilter = _configService.Current.CommunityBoardNsfwFilter;
        RecomputeEffectiveWorldFilters();

        _animatedHeader.Height = 120f;
        _animatedHeader.EnableBottomGradient = true;
        _animatedHeader.GradientHeight = 150f;

        WindowBuilder.For(this)
            .AllowPinning(true)
            .AllowClickthrough(false)
            .SetSizeConstraints(new Vector2(900f, 620f), new Vector2(float.MaxValue, float.MaxValue))
            .Apply();

        SubscribeUi<OpenCommunityBoardMessage>(_ => Toggle());
        SubscribeUi<DisconnectedMessage>(_ => IsOpen = false);
        SubscribeUi<CommunityBoardUpdatedMessage>(_ => RecomputeEffectiveWorldFilters());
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
        if (_isManualRefreshing) return;
        if (!_dalamudUtilService.TryGetCurrentWorld(out World world))
            return;

        _isManualRefreshing = true;
        try
        {
            await _manager.RefreshAsync(world).ConfigureAwait(false);
        }
        finally
        {
            QueueUiAction(() => _isManualRefreshing = false);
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
            if (_effectiveWorldFilters.Count > 0 && !_effectiveWorldFilters.Contains(p.ServerId))
                continue;
            if (_nsfwFilter == CommunityBoardNsfwFilter.SfwOnly && p.IsNSFW) continue;
            if (_nsfwFilter == CommunityBoardNsfwFilter.NsfwOnly && !p.IsNSFW) continue;
            if (trimmedSearch.Length > 0
                && (p.Title?.IndexOf(trimmedSearch, StringComparison.OrdinalIgnoreCase) ?? -1) < 0)
                continue;
            yield return p;
        }
    }

    private void RecomputeEffectiveWorldFilters()
    {
        _effectiveWorldFilters.Clear();
        if (_worldFilters.Count == 0)
            return;

        IReadOnlySet<World> visible = _manager.VisibleWorlds;
        if (visible.Count == 0 || (_adminView && _apiController.IsModeratorOrAdmin))
        {
            _effectiveWorldFilters.UnionWith(_worldFilters);
            return;
        }

        foreach (World world in _worldFilters)
        {
            if (visible.Contains(world))
                _effectiveWorldFilters.Add(world);
        }
    }

    private void PersistFilters()
    {
        var config = _configService.Current;
        config.CommunityBoardWorldFilters = _worldFilters.ToList();
        config.CommunityBoardNsfwFilter = _nsfwFilter;
        _configService.Save();
    }

    private void OnWorldFiltersChanged()
    {
        RecomputeEffectiveWorldFilters();
        PersistFilters();
    }

    private bool HasActiveFilters
        => _worldFilters.Count > 0
           || _nsfwFilter != CommunityBoardNsfwFilter.All
           || _searchQuery.Trim().Length > 0;

    private void ResetFilters()
    {
        _worldFilters.Clear();
        _effectiveWorldFilters.Clear();
        _searchQuery = string.Empty;
        _nsfwFilter = CommunityBoardNsfwFilter.All;
        PersistFilters();
    }

    private IDalamudTextureWrap? GetTexture(PostingDto posting)
        => _imageAssets.GetTexture(_manager.GetImage(posting));
}
