using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.CommunityBoard;
using LightlessSync.UI.Components;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.UI.Style;
using LightlessSync.UI.Tooltips;
using LightlessSync.WebAPI;
using System.Numerics;

namespace LightlessSync.UI;

public sealed class TopTabMenu : IDisposable
{
    private readonly ApiController                  _apiController;
    private readonly LightlessMediator              _lightlessMediator;
    private readonly PairRequestService             _pairRequestService;
    private readonly BlacklistService               _blacklistService;
    private readonly LightFinderService             _lightFinderService;
    private readonly LightFinderScannerService      _lightFinderScannerService;
    private readonly ITextureProvider               _textureProvider;
    private readonly CommunityBoardPromotionUi      _communityBoardPromotion;
    private readonly UiSharedService                _uiSharedService;
    private readonly ChatConfigService              _chatConfigService;
    private readonly LightlessConfigService         _configService;
    private readonly GlobalModFilterUi              _globalModFilterUi;
    private readonly Action                         _toggleCompactChat;
    private readonly Func<bool>                     _isCompactChatOpen;
    private readonly Action                         _toggleCompactLightfinder;
    private readonly Func<bool>                     _isCompactLightfinderOpen;
    private readonly Func<bool>                     _isLightfinderPoppedOut;
    private readonly Func<bool>                     _isIntonerInstalled;
    private readonly Func<CompactUiSidebarPosition> _getCompactSidebarPosition;

    private readonly HashSet<string> _pendingPairRequestActions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _nearbySyncshellBuffer = new(StringComparer.Ordinal);
    private readonly DotBackdropRenderer _filterInputDotRenderer = new();
    private readonly DotBackdropRenderer _filterButtonDotRenderer = new();
    private string _filter = string.Empty;
    private int _globalControlCountdown = 0;
    private float _pairRequestsHeight = 150f;
    private string _pairToAdd = string.Empty;
    private Vector2 _sidebarPopupAnchor;
    private Vector2 _lightfinderSidebarButtonMin;
    private Vector2 _lightfinderSidebarButtonMax;

    private SelectedTab _selectedTab = SelectedTab.None;
    private PairCollectionView? _currentSnapshot;
    private const string CompactSidebarPopupId = "##compact_sidebar_popup";
    private const string SidebarButtonTooltipId = "##sidebar_button_tooltip";

    public TopTabMenu(
        LightlessMediator lightlessMediator,
        ApiController apiController,
        UiSharedService uiSharedService,
        PairRequestService pairRequestService,
        LightFinderService lightFinderService,
        LightFinderScannerService lightFinderScannerService,
        BlacklistService blacklistService,
        ChatConfigService chatConfigService,
        LightlessConfigService configService,
        ITextureProvider textureProvider,
        CommunityBoardPromotionUi communityBoardPromotion,
        Action toggleCompactChat,
        Func<bool> isCompactChatOpen,
        Action toggleCompactLightfinder,
        Func<bool> isCompactLightfinderOpen,
        Func<bool> isLightfinderPoppedOut,
        Func<bool> isIntonerInstalled,
        Func<CompactUiSidebarPosition> getCompactSidebarPosition)
    {
        _lightlessMediator          = lightlessMediator;
        _apiController              = apiController;
        _pairRequestService         = pairRequestService;
        _uiSharedService            = uiSharedService;
        _lightFinderService         = lightFinderService;
        _lightFinderScannerService  = lightFinderScannerService;
        _blacklistService           = blacklistService;
        _chatConfigService          = chatConfigService;
        _configService              = configService;
        _globalModFilterUi          = new GlobalModFilterUi(uiSharedService, configService, lightlessMediator);
        _textureProvider            = textureProvider;
        _communityBoardPromotion    = communityBoardPromotion;
        _toggleCompactChat          = toggleCompactChat;
        _isCompactChatOpen          = isCompactChatOpen;
        _toggleCompactLightfinder   = toggleCompactLightfinder;
        _isCompactLightfinderOpen   = isCompactLightfinderOpen;
        _isLightfinderPoppedOut     = isLightfinderPoppedOut;
        _isIntonerInstalled         = isIntonerInstalled;
        _getCompactSidebarPosition  = getCompactSidebarPosition;
    }

    public void Dispose()
    {
        _filterInputDotRenderer.Dispose();
        _filterButtonDotRenderer.Dispose();
    }

    public (Vector2 Min, Vector2 Max) LightfinderSidebarButtonRect
        => (_lightfinderSidebarButtonMin, _lightfinderSidebarButtonMax);

    private enum SelectedTab
    {
        None,
        Individual,
        Syncshell,
        GlobalModFilter,
        UserConfig,
        Settings
    }

    private readonly record struct SyncshellMenuCounts(int Owned, int Total);

    public string Filter
    {
        get => _filter;
        private set
        {
            if (!string.Equals(_filter, value, StringComparison.OrdinalIgnoreCase))
            {
                _lightlessMediator.Publish(new RefreshUiMessage());
            }

            _filter = value;
        }
    }
    private SelectedTab TabSelection
    {
        get => _selectedTab; set
        {
            _selectedTab = value;
        }
    }

    private bool IsCompactSidebarOnRight()
        => _getCompactSidebarPosition() == CompactUiSidebarPosition.Right;

    private PairCollectionView Snapshot => _currentSnapshot ?? throw new InvalidOperationException("Pair UI snapshot is not available outside of Draw.");

    public float GetSidebarWidth()
        => GetSidebarButtonSize().X + (12f * ImGuiHelpers.GlobalScale);

    public void DrawMainControls(float availableWidth)
    {
        var spacingX = ImGui.GetStyle().ItemSpacing.X;
        DrawFilter(availableWidth, spacingX);
    }

    public void DrawIncomingPairRequestsSection(float availableWidth)
        => DrawIncomingPairRequests(availableWidth);

    public void DrawSidebar(PairCollectionView snapshot)
    {
        _communityBoardPromotion.Update();
        _currentSnapshot = snapshot;
        try
        {
            DrawSidebarInternal();
            DrawSidebarPopup();
        }
        finally
        {
            _currentSnapshot = null;
        }
    }

    public void Draw(PairCollectionView snapshot)
    {
        _communityBoardPromotion.Update();
        _currentSnapshot = snapshot;
        try
        {
            var availableWidth = ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X;
            var spacing = ImGui.GetStyle().ItemSpacing;
            var buttonX = (availableWidth - (spacing.X * 6)) / 7f;
            var buttonY = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Pause).Y;
            var buttonSize = new Vector2(buttonX, buttonY);
            const float buttonBorderThickness = 12f;
            var buttonRounding = ImGui.GetStyle().FrameRounding;
            var drawList = ImGui.GetWindowDrawList();
            var underlineColor = ImGui.GetColorU32(UIColors.Get("LightlessPurpleActive"));
            var btncolor = ImRaii.PushColor(ImGuiCol.Button, ImGui.ColorConvertFloat4ToU32(new(0, 0, 0, 0)));

            ImGuiHelpers.ScaledDummy(spacing.Y / 2f);

            using (ImRaii.PushFont(UiBuilder.IconFont))
            {
                var x = ImGui.GetCursorScreenPos();
                if (ImGui.Button(FontAwesomeIcon.User.ToIconString(), buttonSize))
                {
                    TabSelection = TabSelection == SelectedTab.Individual ? SelectedTab.None : SelectedTab.Individual;
                }
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive())
                {
                    Selune.RegisterHighlight(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), SeluneHighlightMode.Both, true, buttonBorderThickness, exactSize: true, clipToElement: true, roundingOverride: buttonRounding);
                }
                ImGui.SameLine();
                var xAfter = ImGui.GetCursorScreenPos();
                if (TabSelection == SelectedTab.Individual)
                    drawList.AddLine(x with { Y = x.Y + buttonSize.Y + spacing.Y },
                        xAfter with { Y = xAfter.Y + buttonSize.Y + spacing.Y, X = xAfter.X - spacing.X },
                        underlineColor, 2);
            }
            _uiSharedService.AttachLightlessToolTip("Individual Pair Menu", "individual_pair_menu_item");

            using (ImRaii.PushFont(UiBuilder.IconFont))
            {
                var x = ImGui.GetCursorScreenPos();
                if (ImGui.Button(FontAwesomeIcon.Users.ToIconString(), buttonSize))
                {
                    TabSelection = TabSelection == SelectedTab.Syncshell ? SelectedTab.None : SelectedTab.Syncshell;
                }
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive())
                {
                    Selune.RegisterHighlight(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), SeluneHighlightMode.Both, true, buttonBorderThickness, exactSize: true, clipToElement: true, roundingOverride: buttonRounding);
                }
                ImGui.SameLine();
                var xAfter = ImGui.GetCursorScreenPos();
                if (TabSelection == SelectedTab.Syncshell)
                    drawList.AddLine(x with { Y = x.Y + buttonSize.Y + spacing.Y },
                        xAfter with { Y = xAfter.Y + buttonSize.Y + spacing.Y, X = xAfter.X - spacing.X },
                        underlineColor, 2);
            }
            _uiSharedService.AttachLightlessToolTip("Syncshell Menu", "syncshell_menu_item");

            using (ImRaii.PushFont(UiBuilder.IconFont))
            {
                var x = ImGui.GetCursorScreenPos();
                if (ImGui.Button(FontAwesomeIcon.Comments.ToIconString(), buttonSize))
                {
                    if (_chatConfigService.Current.UseCompactUiChat)
                    {
                        _toggleCompactChat();
                    }
                    else
                    {
                        _lightlessMediator.Publish(new UiToggleMessage(typeof(ZoneChatUi)));
                    }
                }
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive())
                {
                    Selune.RegisterHighlight(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), SeluneHighlightMode.Both, true, buttonBorderThickness, exactSize: true, clipToElement: true, roundingOverride: buttonRounding);
                }
                ImGui.SameLine();
                var xAfter = ImGui.GetCursorScreenPos();
                bool highlightCompactChat = _chatConfigService.Current.UseCompactUiChat && _isCompactChatOpen();
                if (highlightCompactChat)
                {
                    drawList.AddLine(
                        x with { Y = x.Y + buttonSize.Y + spacing.Y },
                        xAfter with { Y = xAfter.Y + buttonSize.Y + spacing.Y, X = xAfter.X - spacing.X },
                        underlineColor,
                        2);
                }
            }
            _uiSharedService.AttachLightlessToolTip(
                _chatConfigService.Current.UseCompactUiChat ? "Lightless Chat (Compact)" : "Lightless Chat",
                "zone_chat_menu_item");
            using (ImRaii.PushFont(UiBuilder.IconFont))
            {
                if (ImGui.Button(FontAwesomeIcon.Compass.ToIconString(), buttonSize))
                {
                    _toggleCompactLightfinder();
                }
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive())
                {
                    Selune.RegisterHighlight(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), SeluneHighlightMode.Both, true, buttonBorderThickness, exactSize: true, clipToElement: true, roundingOverride: buttonRounding);
                }
            }

            var nearbyCount = GetNearbySyncshellCount();
            if (nearbyCount > 0)
            {
                var buttonMax = ImGui.GetItemRectMax();
                var badgeRadius = 8f * ImGuiHelpers.GlobalScale;
                var badgeCenter = new Vector2(buttonMax.X - badgeRadius * 1.3f, buttonMax.Y - buttonSize.Y + badgeRadius * 0.5f);
                var badgeText = nearbyCount > 99 ? "99+" : nearbyCount.ToString();
                var textSize = ImGui.CalcTextSize(badgeText);

                drawList.AddCircleFilled(badgeCenter, badgeRadius + 1f, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.6f)));
                drawList.AddCircleFilled(badgeCenter, badgeRadius, ImGui.GetColorU32(UIColors.Get("LightlessPurple")));

                var textPos = new Vector2(badgeCenter.X - textSize.X * 0.45f, badgeCenter.Y - textSize.Y * 0.55f);
                drawList.AddText(textPos, ImGui.GetColorU32(new Vector4(1, 1, 1, 1)), badgeText);
            }
            DrawLightfinderButtonTooltip("lightfinder_menu_item", nearbyCount, _isCompactLightfinderOpen());

            ImGui.SameLine();
            float boardAttention = _communityBoardPromotion.GetAttentionIntensity();
            bool boardHovered;
            using (ImRaii.PushFont(UiBuilder.IconFont))
            {
                if (ImGui.Button(FontAwesomeIcon.Bullhorn.ToIconString(), buttonSize))
                {
                    _communityBoardPromotion.Open();
                }
                boardHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
                if (boardHovered || boardAttention > 0f)
                {
                    Selune.RegisterHighlight(
                        ImGui.GetItemRectMin(),
                        ImGui.GetItemRectMax(),
                        SeluneHighlightMode.Both,
                        true,
                        buttonBorderThickness,
                        exactSize: true,
                        clipToElement: true,
                        roundingOverride: buttonRounding,
                        highlightAlphaOverride: 1.5f + boardAttention);
                }
            }
            if (_communityBoardPromotion.UnseenCount > 0)
                DrawSidebarBadge(_communityBoardPromotion.UnseenCount);
            _communityBoardPromotion.DrawTooltip("community_board_menu_item", boardHovered);

            ImGui.SameLine();
            using (ImRaii.PushFont(UiBuilder.IconFont))
            {
                var x = ImGui.GetCursorScreenPos();
                if (ImGui.Button(FontAwesomeIcon.UserCog.ToIconString(), buttonSize))
                {
                    TabSelection = TabSelection == SelectedTab.UserConfig ? SelectedTab.None : SelectedTab.UserConfig;
                }
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive())
                {
                    Selune.RegisterHighlight(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), SeluneHighlightMode.Both, true, buttonBorderThickness, exactSize: true, clipToElement: true, roundingOverride: buttonRounding);
                }

                ImGui.SameLine();
                var xAfter = ImGui.GetCursorScreenPos();
                if (TabSelection == SelectedTab.UserConfig)
                    drawList.AddLine(x with { Y = x.Y + buttonSize.Y + spacing.Y },
                        xAfter with { Y = xAfter.Y + buttonSize.Y + spacing.Y, X = xAfter.X - spacing.X },
                        underlineColor, 2);
            }
            _uiSharedService.AttachLightlessToolTip("Your User Menu", "user_menu_item");

            ImGui.SameLine();
            using (ImRaii.PushFont(UiBuilder.IconFont))
            {
                if (ImGui.Button(FontAwesomeIcon.Cog.ToIconString(), buttonSize))
                {
                    _lightlessMediator.Publish(new UiToggleMessage(typeof(SettingsUi)));
                }
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive())
                {
                    Selune.RegisterHighlight(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), SeluneHighlightMode.Both, true, buttonBorderThickness, exactSize: true, clipToElement: true, roundingOverride: buttonRounding);
                }
                ImGui.SameLine();
            }
            _uiSharedService.AttachLightlessToolTip("Your Lightless Settings", "settings_menu_item");

            ImGui.NewLine();
            btncolor.Dispose();

            ImGuiHelpers.ScaledDummy(spacing);

            if (TabSelection == SelectedTab.Individual)
            {
                DrawAddPair(availableWidth, spacing.X);
                DrawGlobalIndividualButtons(availableWidth, spacing.X);
            }
            else if (TabSelection == SelectedTab.Syncshell)
            {
                DrawSyncshellMenu(availableWidth, spacing.X);
                DrawGlobalSyncshellButtons(availableWidth, spacing.X);
            }
            
            else if (TabSelection == SelectedTab.UserConfig)
            {
                DrawUserConfig(availableWidth, spacing.X);
            }

            if (TabSelection != SelectedTab.None) ImGuiHelpers.ScaledDummy(3f);


            DrawIncomingPairRequests(availableWidth);

            ImGui.Separator();

            DrawFilter(availableWidth, spacing.X);
        }
        finally
        {
            _currentSnapshot = null;
        }
    }

    private void DrawLightfinderButtonTooltip(string id, int nearbyCount, bool open)
    {
        if (!_uiSharedService.LightlessTooltipReady(id, ImGui.IsItemHovered(), 0f))
            return;

        TooltipRenderer.Draw(new TooltipContent("Lightfinder", FontAwesomeIcon.Compass)
            .Row("Nearby syncshells", nearbyCount.ToString())
            .Shortcut("Left click", open ? "Close Lightfinder" : "Open Lightfinder")
            .Shortcut("Shift + click", _isLightfinderPoppedOut() ? "Dock in main window" : "Open in separate window"));
    }

    private void DrawSidebarInternal()
    {
        var requestCount = _pairRequestService.GetActiveRequestCount();
        var nearbyCount = GetNearbySyncshellCount();

        ImGuiHelpers.ScaledDummy(0.25f);

        DrawSidebarPopupButton(
            "Individual",
            SelectedTab.Individual,
            FontAwesomeIcon.User,
            requestCount > 0 ? $"Individual Pair Menu ({requestCount} requests)" : "Individual Pair Menu",
            requestCount);
        DrawSidebarSeparator();

        DrawSidebarPopupButton(
            "Syncshell",
            SelectedTab.Syncshell,
            FontAwesomeIcon.Users,
            "Syncshell Menu");
        DrawSidebarSeparator();

        DrawSidebarPopupButton(
            "global_mod_filter",
            SelectedTab.GlobalModFilter,
            FontAwesomeIcon.Filter,
            "Global Mod Filter",
            persistentlyActive: _globalModFilterUi.IsActive);
        DrawSidebarSeparator();

        bool lightfinderOpen = _isCompactLightfinderOpen();
        if (DrawSidebarButton(
            "lightfinder",
            FontAwesomeIcon.Compass,
            string.Empty,
            lightfinderOpen && TabSelection == SelectedTab.None,
            nearbyCount,
            attachTooltip: false))
        {
            _toggleCompactLightfinder();
        }
        _lightfinderSidebarButtonMin = ImGui.GetItemRectMin();
        _lightfinderSidebarButtonMax = ImGui.GetItemRectMax();
        DrawLightfinderButtonTooltip("lightfinder_sidebar", nearbyCount, lightfinderOpen);
        DrawSidebarSeparator();

        var showCommunityBoardBadge = _configService.Current.ShowCommunityBoardBadge;
        if (DrawSidebarButton(
            "community_board",
            FontAwesomeIcon.Bullhorn,
            string.Empty,
            false,
            showCommunityBoardBadge ? _communityBoardPromotion.UnseenCount : 0,
            showCommunityBoardBadge ? _communityBoardPromotion.GetAttentionIntensity() : 0f,
            attachTooltip: false,
            accentColor: UIColors.Get("LightlessGreen"),
            badgeColor: UIColors.Get("LightlessGreenDefault")))
        {
            _communityBoardPromotion.Open();
        }
        bool communityBoardHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        _communityBoardPromotion.DrawTooltip("community_board_sidebar", communityBoardHovered);
        DrawSidebarSeparator();

        if (DrawSidebarButton(
            "chat",
            FontAwesomeIcon.Comments,
            _chatConfigService.Current.UseCompactUiChat ? "Lightless Chat (Compact)" : "Lightless Chat",
            _chatConfigService.Current.UseCompactUiChat && _isCompactChatOpen() && TabSelection == SelectedTab.None))
        {
            if (_chatConfigService.Current.UseCompactUiChat)
            {
                _toggleCompactChat();
            }
            else
            {
                _lightlessMediator.Publish(new UiToggleMessage(typeof(ZoneChatUi)));
            }
        }
        DrawSidebarSeparator();

        DrawSidebarPopupButton(
            "UserConfig",
            SelectedTab.UserConfig,
            FontAwesomeIcon.UserCog,
            "Your User Menu");
        DrawSidebarSeparator();

        if (_isIntonerInstalled())
        {
            if (DrawSidebarButton(
                "intoner",
                FontAwesomeIcon.Cubes,
                "Shared Intoner Layouts",
                false))
            {
                _lightlessMediator.Publish(new UiToggleMessage(typeof(IntonerLayoutSharingUi)));
            }
            DrawSidebarSeparator();
        }

        if (DrawSidebarButton(
            "settings",
            FontAwesomeIcon.Cog,
            "Your Lightless Settings",
            false))
        {
            _lightlessMediator.Publish(new UiToggleMessage(typeof(SettingsUi)));
        }
    }

    private void DrawSidebarPopup()
    {
        if (TabSelection == SelectedTab.None && !ImGui.IsPopupOpen(CompactSidebarPopupId))
        {
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var popupPivot = IsCompactSidebarOnRight() ? new Vector2(1f, 0f) : Vector2.Zero;
        var popupWidth = GetSidebarPopupWindowWidth(TabSelection);
        ImGui.SetNextWindowPos(_sidebarPopupAnchor, ImGuiCond.Always, popupPivot);
        ImGui.SetNextWindowSizeConstraints(
            new Vector2(popupWidth, 0f),
            new Vector2(popupWidth, 900f * scale));

        if (TabSelection == SelectedTab.Individual)
        {
            if (!PopupRenderer.Draw(CompactSidebarPopupId, FontAwesomeIcon.User, "Individual pairs", DrawIndividualPopup))
                TabSelection = SelectedTab.None;
            return;
        }

        if (TabSelection == SelectedTab.Syncshell)
        {
            if (!PopupRenderer.Draw(CompactSidebarPopupId, FontAwesomeIcon.Users, "Syncshells", DrawSyncshellPopup))
                TabSelection = SelectedTab.None;
            return;
        }

        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10f * scale, 10f * scale)))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowRounding, 10f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.PopupRounding, 10f * scale))
        using (ImRaii.PushColor(ImGuiCol.Border, UIColors.Get("LightlessPurple").WithAlpha(0.45f)))
        {
            if (!ImGui.BeginPopup(CompactSidebarPopupId))
            {
                TabSelection = SelectedTab.None;
                return;
            }

            var availableWidth = UiSharedService.GetWindowContentRegionWidth();
            var spacingX = ImGui.GetStyle().ItemSpacing.X;

            switch (TabSelection)
            {
                case SelectedTab.UserConfig:
                    DrawSidebarPopupHeader(FontAwesomeIcon.UserCog, "Your User Menu");
                    DrawUserConfig(availableWidth, spacingX);
                    break;

                case SelectedTab.GlobalModFilter:
                    _globalModFilterUi.Draw();
                    break;
            }

            ImGui.EndPopup();
        }
    }

    private float GetSidebarPopupWindowWidth(SelectedTab tab)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var popupPaddingX = 10f * scale;
        if (tab is SelectedTab.Syncshell or SelectedTab.Individual)
            return MathF.Max(350f * scale, ImGui.CalcTextSize("Animations").X * 4f + 66f * scale);
        if (tab == SelectedTab.GlobalModFilter)
            return _globalModFilterUi.GetPopupWindowWidth(popupPaddingX);

        var minWindowWidth = 270f * scale;
        var maxWindowWidth = 520f * scale;
        var contentWidth = MathF.Max(
            minWindowWidth - (popupPaddingX * 2f),
            GetSidebarPopupContentWidth(tab));

        return Math.Clamp(contentWidth + (popupPaddingX * 2f), minWindowWidth, maxWindowWidth);
    }

    private float GetSidebarPopupContentWidth(SelectedTab tab)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var spacingX = ImGui.GetStyle().ItemSpacing.X;

        return tab switch
        {
            SelectedTab.Syncshell => GetTwoColumnPopupRowWidth(
                spacingX,
                (FontAwesomeIcon.Plus, "Create new Syncshell"),
                (FontAwesomeIcon.Users, "Join existing Syncshell")),
            SelectedTab.UserConfig => MathF.Max(
                GetTwoColumnPopupRowWidth(
                    spacingX,
                    (FontAwesomeIcon.UserCircle, "Edit Lightless Profile"),
                    (FontAwesomeIcon.PersonCircleQuestion, "Chara Data Analysis")),
                GetPopupButtonWidth(FontAwesomeIcon.Running, "Character Data Hub")),
            SelectedTab.Individual => MathF.Max(
                330f * scale,
                GetPopupButtonWidth(FontAwesomeIcon.UserPlus, "Add") + spacingX + (190f * scale)),
            _ => 270f * scale
        };
    }

    private float GetTwoColumnPopupRowWidth(
        float spacingX,
        (FontAwesomeIcon Icon, string Label) left,
        (FontAwesomeIcon Icon, string Label) right)
    {
        var columnWidth = MathF.Max(
            GetPopupButtonWidth(left.Icon, left.Label),
            GetPopupButtonWidth(right.Icon, right.Label));
        return (columnWidth * 2f) + spacingX;
    }

    private float GetPopupButtonWidth(FontAwesomeIcon icon, string label)
        => _uiSharedService.GetIconTextButtonSize(icon, label) + (6f * ImGuiHelpers.GlobalScale);

    private void DrawSidebarPopupHeader(FontAwesomeIcon icon, string title)
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessPurpleActive")))
        {
            ImGui.TextUnformatted(icon.ToIconString());
        }

        ImGui.SameLine(0f, 8f * ImGuiHelpers.GlobalScale);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(title);
        ImGui.Separator();
    }

    private void DrawSidebarPopupButton(
        string id,
        SelectedTab tab,
        FontAwesomeIcon icon,
        string tooltip,
        int badgeCount = 0,
        bool persistentlyActive = false)
    {
        var isActive = persistentlyActive || TabSelection == tab && ImGui.IsPopupOpen(CompactSidebarPopupId);
        if (!DrawSidebarButton(id, icon, tooltip, isActive, badgeCount))
        {
            return;
        }

        TabSelection = tab;
        var popupOffset = 8f * ImGuiHelpers.GlobalScale;
        _sidebarPopupAnchor = IsCompactSidebarOnRight()
            ? new Vector2(ImGui.GetItemRectMin().X - popupOffset, ImGui.GetItemRectMin().Y)
            : new Vector2(ImGui.GetItemRectMax().X + popupOffset, ImGui.GetItemRectMin().Y);
        ImGui.OpenPopup(CompactSidebarPopupId);
    }

    private void DrawSidebarSeparator()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var contentMinX = ImGui.GetWindowContentRegionMin().X;
        var contentWidth = UiSharedService.GetWindowContentRegionWidth();
        var centerX = ImGui.GetWindowPos().X + contentMinX + (contentWidth * 0.5f);
        var lineHalfWidth = 13f * scale;
        var separatorHeight = 10f * scale;
        var color = UIColors.Get("LightlessPurple").WithAlpha(0.30f);

        ImGui.Dummy(new Vector2(1f, separatorHeight));
        var separatorRectMin = ImGui.GetItemRectMin();
        var separatorRectMax = ImGui.GetItemRectMax();
        var lineY = separatorRectMin.Y + ((separatorRectMax.Y - separatorRectMin.Y) * 0.5f);

        ImGui.GetWindowDrawList().AddLine(
            new Vector2(centerX - lineHalfWidth, lineY),
            new Vector2(centerX + lineHalfWidth, lineY),
            ImGui.GetColorU32(color),
            MathF.Max(1f, scale));
    }

    private bool DrawSidebarButton(
        string id,
        FontAwesomeIcon icon,
        string tooltip,
        bool isActive,
        int badgeCount = 0,
        float attention = 0f,
        bool attachTooltip = true,
        Vector4? accentColor = null,
        Vector4? badgeColor = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var buttonSize = GetSidebarButtonSize();
        var contentMinX = ImGui.GetWindowContentRegionMin().X;
        var contentWidth = UiSharedService.GetWindowContentRegionWidth();
        var buttonOffsetX = MathF.Max(0f, (contentWidth - buttonSize.X) * 0.5f);
        var rounding = 10f * scale;
        var iconText = _uiSharedService.GetIconText(icon);
        var iconSize = _uiSharedService.GetIconSize(icon);
        var accent = accentColor ?? UIColors.Get("LightlessPurple");
        var accentActive = accentColor ?? UIColors.Get("LightlessPurpleActive");

        using var pushId = ImRaii.PushId(id);
        ImGui.SetCursorPosX(contentMinX + buttonOffsetX);
        var clicked = ImGui.InvisibleButton("##sidebar_button", buttonSize);
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        var drawList = ImGui.GetWindowDrawList();

        Vector4 fillColor = new(0f, 0f, 0f, 0f);
        if (isActive)
        {
            fillColor = hovered
                ? accentActive.WithAlpha(0.36f)
                : accent.WithAlpha(0.24f);
        }
        else if (hovered)
        {
            fillColor = accentColor.HasValue
                ? accent.WithAlpha(0.28f)
                : UIColors.Get("ButtonDefault").WithAlpha(0.30f);
        }
        else if (attention > 0f)
        {
            fillColor = accent.WithAlpha(0.10f + (attention * 0.18f));
        }

        if (fillColor.W > 0f)
        {
            drawList.AddRectFilled(rectMin, rectMax, ImGui.GetColorU32(fillColor), rounding);
        }

        var iconPosition = new Vector2(
            rectMin.X + ((buttonSize.X - iconSize.X) * 0.5f),
            rectMin.Y + ((buttonSize.Y - iconSize.Y) * 0.5f));

        var iconColor = accentColor.HasValue ? ImGui.GetColorU32(accent) : ImGui.GetColorU32(ImGuiCol.Text);
        using (_uiSharedService.IconFont.Push())
        {
            drawList.AddText(iconPosition, iconColor, iconText);
        }

        if (hovered || isActive || attention > 0f)
        {
            Selune.RegisterHighlight(
                rectMin,
                rectMax,
                spanFullWidth: true,
                roundingOverride: rounding);

            Selune.RegisterHighlight(
                rectMin,
                rectMax,
                SeluneHighlightMode.Both,
                borderOnly: true,
                borderThicknessOverride: 4f,
                exactSize: true,
                clipToElement: true,
                roundingOverride: rounding,
                highlightColorOverride: isActive ? accentActive : accent,
                highlightAlphaOverride: isActive ? 2.6f : hovered ? 1.7f : 0.8f + (attention * 1.8f));
        }

        if (badgeCount > 0)
        {
            DrawSidebarBadge(badgeCount, badgeColor);
        }

        if (attachTooltip)
            _uiSharedService.AttachLightlessToolTip(tooltip, SidebarButtonTooltipId);
        return clicked;
    }

    private static void DrawSidebarBadge(int count, Vector4? fillColor = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var badgeRadius = 8f * scale;
        var badgeText = count > 99 ? "99+" : count.ToString();
        var buttonMin = ImGui.GetItemRectMin();
        var buttonMax = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        var textSize = ImGui.CalcTextSize(badgeText);
        var badgeCenter = new Vector2(buttonMax.X - badgeRadius * 0.75f, buttonMin.Y + badgeRadius * 0.95f);

        drawList.AddCircleFilled(badgeCenter, badgeRadius + 1f, ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.55f)));
        drawList.AddCircleFilled(badgeCenter, badgeRadius, ImGui.GetColorU32(fillColor ?? UIColors.Get("LightlessPurple")));
        drawList.AddText(
            new Vector2(badgeCenter.X - textSize.X * 0.5f, badgeCenter.Y - textSize.Y * 0.5f),
            ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 1f)),
            badgeText);
    }

    private Vector2 GetSidebarButtonSize()
    {
        var buttonSize = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Cog);
        var buttonSide = MathF.Max(buttonSize.X, buttonSize.Y) + (10f * ImGuiHelpers.GlobalScale);
        return new Vector2(buttonSide, buttonSide);
    }

    private void DrawAddPair(float availableXWidth, float spacingX, bool compact = false)
    {
        var buttonSize = compact ? (availableXWidth - spacingX * 3f) / 4f : _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.UserPlus, "Add");
        ImGui.SetNextItemWidth(availableXWidth - buttonSize - spacingX);
        ImGui.InputTextWithHint("##otheruid", "Other players UID/Alias", ref _pairToAdd, 20);
        ImGui.SameLine();
        var alreadyExisting = Snapshot.DirectPairs.Any(p => string.Equals(p.UserData.UID, _pairToAdd, StringComparison.Ordinal) || string.Equals(p.UserData.Alias, _pairToAdd, StringComparison.Ordinal));
        using (ImRaii.Disabled(alreadyExisting || string.IsNullOrEmpty(_pairToAdd)))
        {
            if (compact ? PopupRenderer.ActionButton(FontAwesomeIcon.UserPlus, "Add", buttonSize, true)
                : _uiSharedService.IconTextButton(FontAwesomeIcon.UserPlus, "Add"))
            {
                _ = _apiController.UserAddPair(new(new(_pairToAdd)));
                _pairToAdd = string.Empty;
            }
        }

        var pairTooltip = "Pair with " + (_pairToAdd.IsNullOrEmpty() ? "other user" : _pairToAdd);
        _uiSharedService.AttachLightlessToolTip(pairTooltip, "add_pair_tooltip");
    }

    private void DrawIncomingPairRequests(float availableWidth)
    {
        var count = _pairRequestService.GetActiveRequestCount();
        if (count == 0)
        {
            return;
        }

        var requests = _pairRequestService.GetActiveRequests();
        var label = $"Incoming Pair Requests - {count}##IncomingPairRequestsHeader";

        using (ImRaii.PushColor(ImGuiCol.Header, UIColors.Get("LightlessPurple")))
        using (ImRaii.PushColor(ImGuiCol.HeaderHovered, UIColors.Get("LightlessPurpleActive")))
        using (ImRaii.PushColor(ImGuiCol.HeaderActive, UIColors.Get("LightlessPurple")))
        {
            bool open = ImGui.CollapsingHeader(label, ImGuiTreeNodeFlags.DefaultOpen);

            if (ImGui.IsItemHovered())
                UiSharedService.AttachToolTip("Expand to view incoming pair requests.");

            if (open)
            {
                //var desiredHeight = Math.Clamp(count * lineHeight * 2f, 130f * ImGuiHelpers.GlobalScale, 185f * ImGuiHelpers.GlobalScale); we use resize bar instead

                ImGui.SetCursorPosX(ImGui.GetCursorPosX() - 2f);

                using (ImRaii.PushColor(ImGuiCol.ChildBg, UIColors.Get("LightlessPurple")))
                using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f))
                {
                    using (var outer = ImRaii.Child("##IncomingPairRequestsOuter", new Vector2(availableWidth + 5f, _pairRequestsHeight), true))
                    {
                        if (outer)
                        {
                            var defaultChildBg = ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg];
                            using (ImRaii.PushColor(ImGuiCol.ChildBg, defaultChildBg))
                            using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 5f))
                            using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(6, 6)))
                            using (var inner = ImRaii.Child("##IncomingPairRequestsInner", new Vector2(0, 0), true))
                            {
                                if (inner)
                                {
                                    using (ImRaii.PushColor(ImGuiCol.TableBorderStrong, ImGui.GetStyle().Colors[(int)ImGuiCol.Border]))
                                    using (ImRaii.PushColor(ImGuiCol.TableBorderLight, ImGui.GetStyle().Colors[(int)ImGuiCol.Border]))
                                    {
                                        DrawPairRequestList(requests);
                                    }
                                }
                            }
                        }
                    }

                    using (ImRaii.PushColor(ImGuiCol.Button, UIColors.Get("ButtonDefault")))
                    using (ImRaii.PushColor(ImGuiCol.ButtonHovered, UIColors.Get("LightlessPurple")))
                    using (ImRaii.PushColor(ImGuiCol.ButtonActive, UIColors.Get("LightlessPurpleActive")))
                    {
                        ImGui.Button("##resizeHandle", new Vector2(availableWidth, 4f));
                    }

                    if (ImGui.IsItemActive())
                    {
                        _pairRequestsHeight += ImGui.GetIO().MouseDelta.Y;
                        _pairRequestsHeight = Math.Clamp(_pairRequestsHeight, 100f, 300f);
                    }
                }
            }
        }
    }

    private void DrawPairRequestList(IReadOnlyList<PairRequestService.PairRequestDisplay> requests)
    {
        float playerColWidth = 207f * ImGuiHelpers.GlobalScale;
        float receivedColWidth = 65f * ImGuiHelpers.GlobalScale;

        ImGui.Separator();
        ImGui.TextUnformatted("Player");
        ImGui.SameLine(playerColWidth + 2f);
        ImGui.TextUnformatted("Received");
        ImGui.SameLine(playerColWidth + receivedColWidth + 12f);
        ImGui.TextUnformatted("Actions");
        ImGui.Separator();

        foreach (var request in requests)
        {
            ImGui.BeginGroup();

            var label = string.IsNullOrEmpty(request.DisplayName) ? request.HashedCid : request.DisplayName;

            ImGui.TextUnformatted(label.Truncate(26));
            if (ImGui.IsItemHovered())
            {
                UiSharedService.DrawLightlessTooltipText(label);
            }

            ImGui.SameLine(playerColWidth);

            ImGui.TextUnformatted(GetRelativeTime(request.ReceivedAt));
            ImGui.SameLine(playerColWidth + receivedColWidth);

            DrawPairRequestActions(request);

            ImGui.EndGroup();
        }
    }

    private void DrawPairRequestActions(PairRequestService.PairRequestDisplay request)
    {
        using var id = ImRaii.PushId(request.HashedCid);

        var label = string.IsNullOrEmpty(request.DisplayName) ? request.HashedCid : request.DisplayName;
        var inFlight = _pendingPairRequestActions.Contains(request.HashedCid);

        using (ImRaii.Disabled(inFlight))
        {
            if (_uiSharedService.IconButton(FontAwesomeIcon.Check))
                _ = AcceptPairRequestAsync(request);

            var acceptHovered = ImGui.IsItemHovered();
            _uiSharedService.AttachLightlessTextTooltip("tt_accept", acceptHovered, "Accept request", delaySeconds: 0.05f);

            ImGui.SameLine();

            if (_uiSharedService.IconButton(FontAwesomeIcon.Times))
                RejectPairRequest(request.HashedCid, label);

            var declineHovered = ImGui.IsItemHovered();
            _uiSharedService.AttachLightlessTextTooltip("tt_decline", declineHovered, "Decline request", delaySeconds: 0.05f);

            ImGui.SameLine();

            if (_uiSharedService.IconButton(FontAwesomeIcon.Ban))
            {
                _ = _blacklistService.TryBlockCIDAsync(request.HashedCid);

                _pairRequestService.RemoveRequest(request.HashedCid);

                _lightlessMediator.Publish(new NotificationMessage(
                    "User blacklisted",
                    $"Blacklisted {label}. Future pair requests will be ignored.",
                    NotificationType.Info,
                    TimeSpan.FromSeconds(3)));
            }

            var blHovered = ImGui.IsItemHovered();
            _uiSharedService.AttachLightlessTextTooltip("tt_blacklist", blHovered, "Blacklist + decline", delaySeconds: 0.05f);
        }
    }

    private static string GetRelativeTime(DateTime receivedAt)
    {
        var delta = DateTime.UtcNow - receivedAt;
        if (delta <= TimeSpan.FromSeconds(10))
        {
            return "Just now";
        }

        if (delta.TotalMinutes >= 1)
        {
            return $"{Math.Floor(delta.TotalMinutes)}m {delta.Seconds:D2}s ago";
        }

        return $"{delta.Seconds}s ago";
    }

    private async Task AcceptPairRequestAsync(PairRequestService.PairRequestDisplay request)
    {
        if (!_pendingPairRequestActions.Add(request.HashedCid))
        {
            return;
        }

        try
        {
            await _apiController.TryPairWithContentId(request.HashedCid).ConfigureAwait(false);
            _pairRequestService.RemoveRequest(request.HashedCid);

            var display = string.IsNullOrEmpty(request.DisplayName) ? request.HashedCid : request.DisplayName;
            _lightlessMediator.Publish(new NotificationMessage(
                "Pair request accepted",
                $"Sent a pair request back to {display}.",
                NotificationType.Info,
                TimeSpan.FromSeconds(3)));
        }
        catch (Exception ex)
        {
            _lightlessMediator.Publish(new NotificationMessage(
                "Failed to accept pair request",
                ex.Message,
                NotificationType.Error,
                TimeSpan.FromSeconds(5)));
        }
        finally
        {
            _pendingPairRequestActions.Remove(request.HashedCid);
        }
    }

    private void RejectPairRequest(string hashedCid, string playerName)
    {
        if (!_pairRequestService.RemoveRequest(hashedCid))
        {
            return;
        }

        _lightlessMediator.Publish(new NotificationMessage("Pair request declined", "Declined " + playerName + "'s pending pair request.",
            NotificationType.Info,
            TimeSpan.FromSeconds(3)));
    }

    private void DrawFilter(float availableWidth, float spacingX)
    {
        var style = ImGui.GetStyle();
        var paddingX = MathF.Max(style.FramePadding.X, ImGui.GetFontSize() * 0.55f);
        using var framePadding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(paddingX, style.FramePadding.Y + (2f * ImGuiHelpers.GlobalScale)));
        var buttonSize = _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.Ban, "Clear");
        var frameHeight = ImGui.GetFrameHeight();
        var inputWidth = MathF.Max(1f, availableWidth - buttonSize - spacingX);
        var inputRectMin = ImGui.GetCursorScreenPos();
        DrawFilterControlPattern(_filterInputDotRenderer, inputRectMin, new Vector2(inputWidth, frameHeight));

        using var frameBg = ImRaii.PushColor(ImGuiCol.FrameBg, ImGui.ColorConvertFloat4ToU32(Vector4.Zero));
        using var frameBgHovered = ImRaii.PushColor(ImGuiCol.FrameBgHovered, ImGui.ColorConvertFloat4ToU32(Vector4.Zero));
        using var frameBgActive = ImRaii.PushColor(ImGuiCol.FrameBgActive, ImGui.ColorConvertFloat4ToU32(Vector4.Zero));
        ImGui.SetNextItemWidth(inputWidth);
        string filter = Filter;
        if (ImGui.InputTextWithHint("##filter", "Filter for UID/notes", ref filter, 255))
        {
            Filter = filter;
        }
        RegisterFilterControlBorder(
            ImGui.GetItemRectMin(),
            ImGui.GetItemRectMax(),
            ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem),
            ImGui.IsItemActive());
        ImGui.SameLine();
        var disableClear = string.IsNullOrEmpty(Filter);
        using var disabled = ImRaii.Disabled(disableClear);
        var buttonRectMin = ImGui.GetCursorScreenPos();
        DrawFilterControlPattern(_filterButtonDotRenderer, buttonRectMin, new Vector2(buttonSize, frameHeight));
        using var buttonBg = ImRaii.PushColor(ImGuiCol.Button, ImGui.ColorConvertFloat4ToU32(Vector4.Zero));
        using var buttonBgHovered = ImRaii.PushColor(ImGuiCol.ButtonHovered, ImGui.ColorConvertFloat4ToU32(Vector4.Zero));
        using var buttonBgActive = ImRaii.PushColor(ImGuiCol.ButtonActive, ImGui.ColorConvertFloat4ToU32(Vector4.Zero));
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Ban, "Clear", buttonSize))
        {
            Filter = string.Empty;
        }
        RegisterFilterControlBorder(
            ImGui.GetItemRectMin(),
            ImGui.GetItemRectMax(),
            !disableClear && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem),
            !disableClear && ImGui.IsItemActive(),
            enabled: !disableClear);
    }

    private void DrawFilterControlPattern(DotBackdropRenderer renderer, Vector2 rectMin, Vector2 size)
    {
        if (size.X <= 0f || size.Y <= 0f)
        {
            return;
        }

        renderer.DrawCached(
            ImGui.GetWindowDrawList(),
            rectMin,
            size,
            new DotBackdropStyle(UIColors.Get("LightlessGrey").WithAlpha(0.16f))
            {
                Inset = 6f,
                RowSpacing = 7f,
                Spacing = 8f,
                Radius = 0.72f
            },
            _textureProvider);
    }

    private static void RegisterFilterControlBorder(Vector2 rectMin, Vector2 rectMax, bool hovered, bool active, bool enabled = true)
    {
        const float borderThickness = 8f;
        var idleAlpha = enabled ? 0.34f : 0.18f;

        Selune.RegisterHighlight(
            rectMin,
            rectMax,
            SeluneHighlightMode.Both,
            borderOnly: true,
            borderThicknessOverride: borderThickness,
            exactSize: true,
            clipToElement: true,
            roundingOverride: ImGui.GetStyle().FrameRounding,
            highlightAlphaOverride: idleAlpha);

        if (!enabled || (!hovered && !active))
        {
            return;
        }

        Selune.RegisterHighlight(
            rectMin,
            rectMax,
            SeluneHighlightMode.Both,
            borderOnly: true,
            borderThicknessOverride: borderThickness,
            exactSize: true,
            clipToElement: true,
            roundingOverride: ImGui.GetStyle().FrameRounding,
            highlightAlphaOverride: active ? 0.78f : 0.46f);
    }

    private void DrawGlobalIndividualButtons(float availableXWidth, float spacingX, bool toolbar = false)
    {
        var buttonX = (availableXWidth - (spacingX * 3)) / 4f;
        var buttonY = toolbar ? ImGui.GetTextLineHeight() * 2f + 14f * ImGuiHelpers.GlobalScale
            : _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Pause).Y;
        var buttonSize = new Vector2(buttonX, buttonY);

        using (ImRaii.Disabled(_globalControlCountdown > 0))
        {

            if (DrawGlobalControl(FontAwesomeIcon.Pause, "Pause all", buttonSize, toolbar))
                ImGui.OpenPopup("Individual Pause");
        }

        DrawGlobalControlTooltip("tt_ind_pause", "Pair syncing", FontAwesomeIcon.Pause, "Choose pause or resume", false);

        ImGui.SameLine();

        using (ImRaii.Disabled(_globalControlCountdown > 0))
        {

            if (DrawGlobalControl(FontAwesomeIcon.VolumeUp, "Sounds", buttonSize, toolbar))
                ImGui.OpenPopup("Individual Sounds");
        }

        DrawGlobalControlTooltip("tt_ind_sounds", "Pair sounds", FontAwesomeIcon.VolumeUp, "Choose enable or disable", false);

        ImGui.SameLine();

        using (ImRaii.Disabled(_globalControlCountdown > 0))
        {

            if (DrawGlobalControl(FontAwesomeIcon.Running, "Animations", buttonSize, toolbar))
                ImGui.OpenPopup("Individual Animations");
        }

        DrawGlobalControlTooltip("tt_ind_anims", "Pair animations", FontAwesomeIcon.Running, "Choose enable or disable", false);

        ImGui.SameLine();

        using (ImRaii.Disabled(_globalControlCountdown > 0))
        {

            if (DrawGlobalControl(FontAwesomeIcon.Sun, "VFX", buttonSize, toolbar))
                ImGui.OpenPopup("Individual VFX");
        }

        DrawGlobalControlTooltip("tt_ind_vfx", "Pair VFX", FontAwesomeIcon.Sun, "Choose enable or disable", false);

        PopupIndividualSetting("Individual Pause", "Syncing", "Resume all", "Pause all",
            FontAwesomeIcon.Play, FontAwesomeIcon.Pause,
            (perm) => { perm.SetPaused(false); return perm; },
            (perm) => { perm.SetPaused(true); return perm; });

        PopupIndividualSetting("Individual Sounds", "Sounds", "Enable sounds", "Disable sounds",
            FontAwesomeIcon.VolumeUp, FontAwesomeIcon.VolumeMute,
            (perm) => { perm.SetDisableSounds(false); return perm; },
            (perm) => { perm.SetDisableSounds(true); return perm; });

        PopupIndividualSetting("Individual Animations", "Animations", "Enable animations", "Disable animations",
            FontAwesomeIcon.Running, FontAwesomeIcon.Stop,
            (perm) => { perm.SetDisableAnimations(false); return perm; },
            (perm) => { perm.SetDisableAnimations(true); return perm; });

        PopupIndividualSetting("Individual VFX", "VFX", "Enable VFX", "Disable VFX",
            FontAwesomeIcon.Sun, FontAwesomeIcon.Circle,
            (perm) => { perm.SetDisableVFX(false); return perm; },
            (perm) => { perm.SetDisableVFX(true); return perm; });
    }

    private void DrawIndividualPopup()
    {
        float width = ImGui.GetContentRegionAvail().X;
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        DrawAddPair(width, spacing, true);
        PopupRenderer.Section("All individual pairs");
        DrawGlobalIndividualButtons(width, spacing, true);
    }

    private void DrawSyncshellPopup()
    {
        float width = ImGui.GetContentRegionAvail().X;
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        DrawSyncshellMenu(width, spacing, true);
        PopupRenderer.Section("All syncshells");
        DrawGlobalSyncshellButtons(width, spacing, true);
    }

    private static bool DrawGlobalControl(FontAwesomeIcon icon, string label, Vector2 size, bool toolbar)
    {
        if (toolbar)
            return PopupRenderer.ToolbarButton(icon, label, size);
        using var font = ImRaii.PushFont(UiBuilder.IconFont);
        return ImGui.Button(icon.ToIconString(), size);
    }

    private void DrawGlobalSyncshellButtons(float availableXWidth, float spacingX, bool toolbar = false)
    {
        var columns = toolbar ? 4 : 5;
        var buttonX = (availableXWidth - spacingX * (columns - 1)) / columns;
        var buttonY = toolbar ? ImGui.GetTextLineHeight() * 2f + 14f * ImGuiHelpers.GlobalScale
            : _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Pause).Y;
        var buttonSize = new Vector2(buttonX, buttonY);

        using (ImRaii.Disabled(_globalControlCountdown > 0))
        {
            if (DrawGlobalControl(FontAwesomeIcon.Pause, "Pause all", buttonSize, toolbar))
                ImGui.OpenPopup("Syncshell Pause");
        }

        DrawGlobalControlTooltip("tt_shell_pause", "Syncshell syncing", FontAwesomeIcon.Pause, "Choose pause or resume");

        ImGui.SameLine();

        using (ImRaii.Disabled(_globalControlCountdown > 0))
        {
            if (DrawGlobalControl(FontAwesomeIcon.VolumeUp, "Sounds", buttonSize, toolbar))
                ImGui.OpenPopup("Syncshell Sounds");
        }

        DrawGlobalControlTooltip("tt_shell_sounds", "Syncshell sounds", FontAwesomeIcon.VolumeUp, "Choose enable or disable");

        ImGui.SameLine();

        using (ImRaii.Disabled(_globalControlCountdown > 0))
        {
            if (DrawGlobalControl(FontAwesomeIcon.Running, "Animations", buttonSize, toolbar))
                ImGui.OpenPopup("Syncshell Animations");
        }

        DrawGlobalControlTooltip("tt_shell_anims", "Syncshell animations", FontAwesomeIcon.Running, "Choose enable or disable");

        ImGui.SameLine();

        using (ImRaii.Disabled(_globalControlCountdown > 0))
        {
            if (DrawGlobalControl(FontAwesomeIcon.Sun, "VFX", buttonSize, toolbar))
                ImGui.OpenPopup("Syncshell VFX");
        }

        DrawGlobalControlTooltip("tt_shell_vfx", "Syncshell VFX", FontAwesomeIcon.Sun, "Choose enable or disable");

        if (toolbar)
            PopupRenderer.Footer("Suggested permissions", 128f * ImGuiHelpers.GlobalScale);
        else
            ImGui.SameLine();

        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0 || !UiSharedService.CtrlPressed());

            bool alignClicked = toolbar
                ? PopupRenderer.ActionButton(FontAwesomeIcon.Check, "Align all", 128f * ImGuiHelpers.GlobalScale,
                    modifiers: PopupActionModifiers.Ctrl)
                : DrawGlobalControl(FontAwesomeIcon.Check, "Align all", buttonSize, false);
            if (alignClicked)
            {
                _ = GlobalControlCountdown(10);

                var bulkSyncshells = Snapshot.GroupPairs.Keys
                    .OrderBy(g => g.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Group.GID, g =>
                    {
                        var perm = g.GroupUserPermissions;
                        perm.SetDisableSounds(g.GroupPermissions.IsPreferDisableSounds());
                        perm.SetDisableAnimations(g.GroupPermissions.IsPreferDisableAnimations());
                        perm.SetDisableVFX(g.GroupPermissions.IsPreferDisableVFX());
                        return perm;
                    }, StringComparer.Ordinal);

                _ = _apiController.SetBulkPermissions(new(new(StringComparer.Ordinal), bulkSyncshells)).ConfigureAwait(false);
            }
        }

        var alignHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem | ImGuiHoveredFlags.AllowWhenDisabled)
            || ImGui.IsItemActive();
        if (_uiSharedService.LightlessTooltipReady("tt_shell_align", alignHovered, 0.10f))
            TooltipRenderer.Draw(BuildAlignPermissionsTooltip(_globalControlCountdown));

        PopupSyncshellSetting("Syncshell Pause", "Syncing", "Resume all", "Pause all",
            FontAwesomeIcon.Play, FontAwesomeIcon.Pause,
            (perm) => { perm.SetPaused(false); return perm; },
            (perm) => { perm.SetPaused(true); return perm; });

        PopupSyncshellSetting("Syncshell Sounds", "Sounds", "Enable sounds", "Disable sounds",
            FontAwesomeIcon.VolumeUp, FontAwesomeIcon.VolumeMute,
            (perm) => { perm.SetDisableSounds(false); return perm; },
            (perm) => { perm.SetDisableSounds(true); return perm; });

        PopupSyncshellSetting("Syncshell Animations", "Animations", "Enable animations", "Disable animations",
            FontAwesomeIcon.Running, FontAwesomeIcon.Stop,
            (perm) => { perm.SetDisableAnimations(false); return perm; },
            (perm) => { perm.SetDisableAnimations(true); return perm; });

        PopupSyncshellSetting("Syncshell VFX", "VFX", "Enable VFX", "Disable VFX",
            FontAwesomeIcon.Sun, FontAwesomeIcon.Circle,
            (perm) => { perm.SetDisableVFX(false); return perm; },
            (perm) => { perm.SetDisableVFX(true); return perm; });
    }

    internal static TooltipContent BuildAlignPermissionsTooltip(int cooldownSeconds)
    {
        TooltipContent content = new TooltipContent("Align suggested permissions", FontAwesomeIcon.Check)
            .Text("Apply each syncshell's suggested sound, animation, and VFX settings.")
            .Row("Applies to", "All syncshells")
            .Section("Permission rules")
            .Text("Users with preferred permissions are unchanged.", TooltipTone.Muted)
            .Text("For users in multiple syncshells, the last syncshell applied in alphabetical order takes precedence.", TooltipTone.Muted)
            .Shortcut("Ctrl + left click", "Align all");
        if (cooldownSeconds > 0)
            content.Row("Available in", cooldownSeconds + " seconds", tone: TooltipTone.Warning);
        return content;
    }

    private void DrawGlobalControlTooltip(string id, string title, FontAwesomeIcon icon, string action, bool syncshell = true)
    {
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem | ImGuiHoveredFlags.AllowWhenDisabled)
            || ImGui.IsItemActive();
        if (!_uiSharedService.LightlessTooltipReady(id, hovered, 0.10f))
            return;

        TooltipContent content = new TooltipContent(title, icon)
            .Row("Applies to", syncshell ? "All syncshells" : "All individual pairs");
        if (syncshell)
            content.Text("Users with preferred permissions are unchanged.", TooltipTone.Muted);
        content.Shortcut("Left click", action);
        if (_globalControlCountdown > 0)
            content.Row("Available in", _globalControlCountdown + " seconds", tone: TooltipTone.Warning);
        TooltipRenderer.Draw(content);
    }

    private void DrawSyncshellMenu(float availableWidth, float spacingX, bool compact = false)
    {
        var buttonX = (availableWidth - (spacingX)) / 2f;
        var counts = GetSyncshellMenuCounts();

        using (ImRaii.Disabled(counts.Owned >= _apiController.ServerInfo.MaxGroupsCreatedByUser))
        {
            bool create = compact
                ? PopupRenderer.ActionButton(FontAwesomeIcon.Plus, "Create syncshell", buttonX, true)
                : _uiSharedService.IconTextButton(FontAwesomeIcon.Plus, "Create new Syncshell", buttonX);
            if (create)
            {
                _lightlessMediator.Publish(new UiToggleMessage(typeof(CreateSyncshellUI)));
            }
            ImGui.SameLine();
        }

        using (ImRaii.Disabled(counts.Total >= _apiController.ServerInfo.MaxGroupsJoinedByUser))
        {
            bool join = compact
                ? PopupRenderer.ActionButton(FontAwesomeIcon.Users, "Join syncshell", buttonX)
                : _uiSharedService.IconTextButton(FontAwesomeIcon.Users, "Join existing Syncshell", buttonX);
            if (join)
            {
                _lightlessMediator.Publish(new UiToggleMessage(typeof(JoinSyncshellUI)));
            }
        }
    }

    private SyncshellMenuCounts GetSyncshellMenuCounts()
    {
        var owned = 0;
        var total = 0;

        foreach (var group in Snapshot.GroupPairs.Keys)
        {
            total++;
            if (string.Equals(group.OwnerUID, _apiController.UID, StringComparison.Ordinal))
            {
                owned++;
            }
        }

        return new SyncshellMenuCounts(owned, total);
    }

    private int GetNearbySyncshellCount()
    {
        if (!_lightFinderService.IsBroadcasting)
            return 0;

        return _lightFinderScannerService.CountActiveSyncshellBroadcastGroups(_nearbySyncshellBuffer, excludeLocal: true);
    }

    private void DrawUserConfig(float availableWidth, float spacingX)
    {
        var buttonX = (availableWidth - spacingX) / 2f;

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.UserCircle, "Edit Lightless Profile", buttonX))
            _lightlessMediator.Publish(new UiToggleMessage(typeof(EditProfileUi)));

        var editHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        _uiSharedService.AttachLightlessTextTooltip("tt_usercfg_profile", editHovered, "Edit your Lightless Profile", delaySeconds: 0.10f);

        ImGui.SameLine();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.PersonCircleQuestion, "Chara Data Analysis", buttonX))
            _lightlessMediator.Publish(new UiToggleMessage(typeof(DataAnalysisUi)));

        var analysisHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        _uiSharedService.AttachLightlessTextTooltip("tt_usercfg_analysis", analysisHovered, "View and analyze your generated character data", delaySeconds: 0.10f);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Running, "Character Data Hub", availableWidth))
            _lightlessMediator.Publish(new UiToggleMessage(typeof(CharaDataHubUi)));

        var hubHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        _uiSharedService.AttachLightlessTextTooltip("tt_usercfg_hub", hubHovered, "Open the Character Data Hub", delaySeconds: 0.10f);
    }

    private async Task GlobalControlCountdown(int countdown)
    {
#if DEBUG
        _ = countdown;
        await Task.CompletedTask.ConfigureAwait(false);
#else
        _globalControlCountdown = countdown;
        while (_globalControlCountdown > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            _globalControlCountdown--;
        }
#endif
    }

    private void PopupIndividualSetting(string popupTitle, string title, string enableText, string disableText,
        FontAwesomeIcon enableIcon, FontAwesomeIcon disableIcon,
        Func<UserPermissions, UserPermissions> actEnable, Func<UserPermissions, UserPermissions> actDisable)
    {
        int selected = PopupRenderer.ActionMenu(popupTitle, enableIcon, title, "All individual pairs", [new(enableIcon, enableText), new(disableIcon, disableText)]);
        if (selected < 0)
            return;

        var action = selected == 0 ? actEnable : actDisable;
        _ = GlobalControlCountdown(10);
        var bulkIndividualPairs = Snapshot.PairsWithGroups.Keys
            .Where(IsIndividualPermissionTarget)
            .ToDictionary(g => g.UserPair.User.UID, g => action(g.UserPair.OwnPermissions), StringComparer.Ordinal);
        _ = _apiController.SetBulkPermissions(new(bulkIndividualPairs, new(StringComparer.Ordinal))).ConfigureAwait(false);
    }

    private static bool IsIndividualPermissionTarget(Pair pair)
        => pair.IndividualPairStatus == IndividualPairStatus.Bidirectional || pair.IsTemporaryOnly;

    private void PopupSyncshellSetting(string popupTitle, string title, string enableText, string disableText,
        FontAwesomeIcon enableIcon, FontAwesomeIcon disableIcon,
        Func<GroupUserPreferredPermissions, GroupUserPreferredPermissions> actEnable,
        Func<GroupUserPreferredPermissions, GroupUserPreferredPermissions> actDisable)
    {
        int selected = PopupRenderer.ActionMenu(popupTitle, enableIcon, title, "All syncshells", [new(enableIcon, enableText), new(disableIcon, disableText)]);
        if (selected < 0)
            return;

        var action = selected == 0 ? actEnable : actDisable;
        _ = GlobalControlCountdown(10);
        var bulkSyncshells = Snapshot.GroupPairs.Keys
            .OrderBy(u => u.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Group.GID, g => action(g.GroupUserPermissions), StringComparer.Ordinal);
        _ = _apiController.SetBulkPermissions(new(new(StringComparer.Ordinal), bulkSyncshells)).ConfigureAwait(false);
    }
}
