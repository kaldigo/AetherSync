using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Utility;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.Objects.UI;
using LightlessSync.UI.Models;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using System.Numerics;

namespace LightlessSync.UI;

public class TopTabMenu
{
    private readonly ApiController _apiController;

    private readonly LightlessMediator _lightlessMediator;

    private readonly PairRequestService _pairRequestService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly BlacklistService _blacklistService;
    private readonly LightFinderService _lightFinderService;
    private readonly LightFinderScannerService _lightFinderScannerService;
    private readonly HashSet<string> _pendingPairRequestActions = new(StringComparer.Ordinal);
    private readonly UiSharedService _uiSharedService;
    private readonly ChatConfigService _chatConfigService;
    private readonly Action _toggleCompactChat;
    private readonly Func<bool> _isCompactChatOpen;
    private readonly Func<CompactUiSidebarPosition> _getCompactSidebarPosition;
    private readonly HashSet<string> _nearbySyncshellBuffer = new(StringComparer.Ordinal);
    private string _filter = string.Empty;
    private int _globalControlCountdown = 0;
    private float _pairRequestsHeight = 150f;
    private string _pairToAdd = string.Empty;
    private ulong _cachedCid;
    private string _cachedCidHash = string.Empty;
    private Vector2 _sidebarPopupAnchor;

    private SelectedTab _selectedTab = SelectedTab.None;
    private PairCollectionView? _currentSnapshot;
    private const string CompactSidebarPopupId = "##compact_sidebar_popup";

    public TopTabMenu(LightlessMediator lightlessMediator, ApiController apiController, UiSharedService uiSharedService, PairRequestService pairRequestService, DalamudUtilService dalamudUtilService, LightFinderService lightFinderService, LightFinderScannerService lightFinderScannerService, BlacklistService blacklistService, ChatConfigService chatConfigService, Action toggleCompactChat, Func<bool> isCompactChatOpen, Func<CompactUiSidebarPosition> getCompactSidebarPosition)
    {
        _lightlessMediator = lightlessMediator;
        _apiController = apiController;
        _pairRequestService = pairRequestService;
        _dalamudUtilService = dalamudUtilService;
        _uiSharedService = uiSharedService;
        _lightFinderService = lightFinderService;
        _lightFinderScannerService = lightFinderScannerService;
        _blacklistService = blacklistService;
        _chatConfigService = chatConfigService;
        _toggleCompactChat = toggleCompactChat;
        _isCompactChatOpen = isCompactChatOpen;
        _getCompactSidebarPosition = getCompactSidebarPosition;
    }

    private enum SelectedTab
    {
        None,
        Individual,
        Syncshell,
        Lightfinder,
        UserConfig,
        Settings
    }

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
                    _lightlessMediator.Publish(new UiToggleMessage(typeof(LightFinderUI)));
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
            var tooltipText = nearbyCount > 0 ? $"Lightfinder ({nearbyCount} nearby)" : "Open Lightfinder";
            _uiSharedService.AttachLightlessToolTip(tooltipText, "lightfinder_menu_item");

            ImGui.SameLine();
            using (ImRaii.PushFont(UiBuilder.IconFont))
            {
                if (ImGui.Button(FontAwesomeIcon.CalendarCheck.ToIconString(), buttonSize))
                {
                    _lightlessMediator.Publish(new OpenCommunityBoardMessage());
                }
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive())
                {
                    Selune.RegisterHighlight(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), SeluneHighlightMode.Both, true, buttonBorderThickness, exactSize: true, clipToElement: true, roundingOverride: buttonRounding);
                }
            }
            _uiSharedService.AttachLightlessToolTip("Open Community Board", "community_board_menu_item");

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

    private void DrawSidebarInternal()
    {
        var requestCount = _pairRequestService.GetActiveRequests().Count;
        var nearbyCount = GetNearbySyncshellCount();

        ImGuiHelpers.ScaledDummy(0.25f);

        DrawSidebarPopupButton(
            SelectedTab.Individual,
            FontAwesomeIcon.User,
            requestCount > 0 ? $"Individual Pair Menu ({requestCount} requests)" : "Individual Pair Menu",
            requestCount);
        DrawSidebarSeparator();

        DrawSidebarPopupButton(
            SelectedTab.Syncshell,
            FontAwesomeIcon.Users,
            "Syncshell Menu");
        DrawSidebarSeparator();

        DrawSidebarActionButton(
            "chat",
            FontAwesomeIcon.Comments,
            _chatConfigService.Current.UseCompactUiChat ? "Lightless Chat (Compact)" : "Lightless Chat",
            _chatConfigService.Current.UseCompactUiChat && _isCompactChatOpen() && TabSelection == SelectedTab.None,
            () =>
            {
                if (_chatConfigService.Current.UseCompactUiChat)
                {
                    _toggleCompactChat();
                }
                else
                {
                    _lightlessMediator.Publish(new UiToggleMessage(typeof(ZoneChatUi)));
                }
            });
        DrawSidebarSeparator();

        DrawSidebarActionButton(
            "lightfinder",
            FontAwesomeIcon.Compass,
            nearbyCount > 0 ? $"Lightfinder ({nearbyCount} nearby)" : "Open Lightfinder",
            false,
            () => _lightlessMediator.Publish(new UiToggleMessage(typeof(LightFinderUI))),
            nearbyCount);
        DrawSidebarSeparator();

        DrawSidebarActionButton(
            "community_board",
            FontAwesomeIcon.CalendarCheck,
            "Open Community Board",
            false,
            () => _lightlessMediator.Publish(new OpenCommunityBoardMessage()));
        DrawSidebarSeparator();

        DrawSidebarPopupButton(
            SelectedTab.UserConfig,
            FontAwesomeIcon.UserCog,
            "Your User Menu");
        DrawSidebarSeparator();

#if DEBUG
        DrawSidebarActionButton(
            "lightless_objects",
            FontAwesomeIcon.Cube,
            "Lightless Objects",
            false,
            () => _lightlessMediator.Publish(new UiToggleMessage(typeof(ObjectEditorWindow))));
        DrawSidebarSeparator();
#endif

        DrawSidebarActionButton(
            "settings",
            FontAwesomeIcon.Cog,
            "Your Lightless Settings",
            false,
            () => _lightlessMediator.Publish(new UiToggleMessage(typeof(SettingsUi))));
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
                case SelectedTab.Individual:
                    DrawSidebarPopupHeader(FontAwesomeIcon.User, "Individual Pair Menu");
                    DrawAddPair(availableWidth, spacingX);
                    ImGuiHelpers.ScaledDummy(0.2f);
                    DrawGlobalIndividualButtons(availableWidth, spacingX);
                    break;

                case SelectedTab.Syncshell:
                    DrawSidebarPopupHeader(FontAwesomeIcon.Users, "Syncshell Menu");
                    DrawSyncshellMenu(availableWidth, spacingX);
                    ImGuiHelpers.ScaledDummy(0.2f);
                    DrawGlobalSyncshellButtons(availableWidth, spacingX);
                    break;

                case SelectedTab.UserConfig:
                    DrawSidebarPopupHeader(FontAwesomeIcon.UserCog, "Your User Menu");
                    DrawUserConfig(availableWidth, spacingX);
                    break;
            }

            ImGui.EndPopup();
        }
    }

    private float GetSidebarPopupWindowWidth(SelectedTab tab)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var popupPaddingX = 10f * scale;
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

    private void DrawSidebarPopupButton(SelectedTab tab, FontAwesomeIcon icon, string tooltip, int badgeCount = 0)
    {
        var isActive = TabSelection == tab && ImGui.IsPopupOpen(CompactSidebarPopupId);
        if (!DrawSidebarButton(tab.ToString(), icon, tooltip, isActive, badgeCount))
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

    private void DrawSidebarActionButton(string id, FontAwesomeIcon icon, string tooltip, bool isActive, Action onClick, int badgeCount = 0)
    {
        if (DrawSidebarButton(id, icon, tooltip, isActive, badgeCount))
        {
            onClick();
        }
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

    private bool DrawSidebarButton(string id, FontAwesomeIcon icon, string tooltip, bool isActive, int badgeCount)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var buttonSize = GetSidebarButtonSize();
        var contentMinX = ImGui.GetWindowContentRegionMin().X;
        var contentWidth = UiSharedService.GetWindowContentRegionWidth();
        var buttonOffsetX = MathF.Max(0f, (contentWidth - buttonSize.X) * 0.5f);
        var rounding = 10f * scale;
        var iconText = icon.ToIconString();
        Vector2 iconSize;
        using (_uiSharedService.IconFont.Push())
        {
            iconSize = ImGui.CalcTextSize(iconText);
        }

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
                ? UIColors.Get("LightlessPurpleActive").WithAlpha(0.36f)
                : UIColors.Get("LightlessPurple").WithAlpha(0.24f);
        }
        else if (hovered)
        {
            fillColor = UIColors.Get("ButtonDefault").WithAlpha(0.30f);
        }

        if (fillColor.W > 0f)
        {
            drawList.AddRectFilled(rectMin, rectMax, ImGui.GetColorU32(fillColor), rounding);
        }

        var iconPosition = new Vector2(
            rectMin.X + ((buttonSize.X - iconSize.X) * 0.5f),
            rectMin.Y + ((buttonSize.Y - iconSize.Y) * 0.5f));

        using (_uiSharedService.IconFont.Push())
        {
            drawList.AddText(iconPosition, ImGui.GetColorU32(ImGuiCol.Text), iconText);
        }

        if (hovered || isActive)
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
                highlightColorOverride: isActive ? UIColors.Get("LightlessPurpleActive") : UIColors.Get("LightlessPurple"),
                highlightAlphaOverride: isActive ? 2.6f : 1.7f);
        }

        if (badgeCount > 0)
        {
            DrawSidebarBadge(badgeCount);
        }

        _uiSharedService.AttachLightlessToolTip(tooltip, $"{id}_sidebar_tooltip");
        return clicked;
    }

    private static void DrawSidebarBadge(int count)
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
        drawList.AddCircleFilled(badgeCenter, badgeRadius, ImGui.GetColorU32(UIColors.Get("LightlessPurple")));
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

    private void DrawAddPair(float availableXWidth, float spacingX)
    {
        var buttonSize = _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.UserPlus, "Add");
        ImGui.SetNextItemWidth(availableXWidth - buttonSize - spacingX);
        ImGui.InputTextWithHint("##otheruid", "Other players UID/Alias", ref _pairToAdd, 20);
        ImGui.SameLine();
        var alreadyExisting = Snapshot.DirectPairs.Any(p => string.Equals(p.UserData.UID, _pairToAdd, StringComparison.Ordinal) || string.Equals(p.UserData.Alias, _pairToAdd, StringComparison.Ordinal));
        using (ImRaii.Disabled(alreadyExisting || string.IsNullOrEmpty(_pairToAdd)))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.UserPlus, "Add"))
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
        var requests = _pairRequestService.GetActiveRequests();
        var count = requests.Count;
        if (count == 0)
        {
            return;
        }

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
                ImGui.BeginTooltip();
                ImGui.TextUnformatted(label);
                ImGui.EndTooltip();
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
        DrawFilterControlPattern(inputRectMin, new Vector2(inputWidth, frameHeight));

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
        DrawFilterControlPattern(buttonRectMin, new Vector2(buttonSize, frameHeight));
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

    private void DrawFilterControlPattern(Vector2 rectMin, Vector2 size)
    {
        if (size.X <= 0f || size.Y <= 0f)
        {
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var inset = new Vector2(6f * scale, 5f * scale);
        var spacing = 8f * scale;
        var radius = MathF.Max(0.55f, 0.72f * scale);
        var patternMin = rectMin + inset;
        var patternMax = rectMin + size - inset;

        if (patternMax.X <= patternMin.X || patternMax.Y <= patternMin.Y)
        {
            return;
        }

        var drawList = ImGui.GetWindowDrawList();
        var dotColor = UIColors.Get("LightlessGrey").WithAlpha(0.16f);

        drawList.PushClipRect(patternMin, patternMax, true);

        var startX = MathF.Ceiling(patternMin.X / spacing) * spacing;
        var startY = MathF.Ceiling(patternMin.Y / spacing) * spacing;

        for (float y = startY; y < patternMax.Y; y += spacing)
        {
            for (float x = startX; x < patternMax.X; x += spacing)
            {
                drawList.AddCircleFilled(new Vector2(x, y), radius, ImGui.GetColorU32(dotColor), 8);
            }
        }

        drawList.PopClipRect();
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

    private void DrawGlobalIndividualButtons(float availableXWidth, float spacingX)
    {
        var buttonX = (availableXWidth - (spacingX * 3)) / 4f;
        var buttonY = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Pause).Y;
        var buttonSize = new Vector2(buttonX, buttonY);

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (ImGui.Button(FontAwesomeIcon.Pause.ToIconString(), buttonSize))
                ImGui.OpenPopup("Individual Pause");
        }

        var pauseHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        var pauseTip =
            "Globally resume or pause all individual pairs." + UiSharedService.TooltipSeparator +
            (_globalControlCountdown > 0
                ? UiSharedService.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds."
                : string.Empty);

        _uiSharedService.AttachLightlessTextTooltip("tt_ind_pause", pauseHovered, pauseTip, delaySeconds: 0.10f, wrapEms: 40f);

        ImGui.SameLine();

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (ImGui.Button(FontAwesomeIcon.VolumeUp.ToIconString(), buttonSize))
                ImGui.OpenPopup("Individual Sounds");
        }

        var soundsHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        var soundsTip =
            "Globally enable or disable sound sync with all individual pairs." +
            (_globalControlCountdown > 0
                ? UiSharedService.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds."
                : string.Empty);

        _uiSharedService.AttachLightlessTextTooltip("tt_ind_sounds", soundsHovered, soundsTip, delaySeconds: 0.10f, wrapEms: 40f);

        ImGui.SameLine();

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (ImGui.Button(FontAwesomeIcon.Running.ToIconString(), buttonSize))
                ImGui.OpenPopup("Individual Animations");
        }

        var animHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        var animTip =
            "Globally enable or disable animation sync with all individual pairs." + UiSharedService.TooltipSeparator +
            (_globalControlCountdown > 0
                ? UiSharedService.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds."
                : string.Empty);

        _uiSharedService.AttachLightlessTextTooltip("tt_ind_anims", animHovered, animTip, delaySeconds: 0.10f, wrapEms: 40f);

        ImGui.SameLine();

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (ImGui.Button(FontAwesomeIcon.Sun.ToIconString(), buttonSize))
                ImGui.OpenPopup("Individual VFX");
        }

        var vfxHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        var vfxTip =
            "Globally enable or disable VFX sync with all individual pairs." + UiSharedService.TooltipSeparator +
            (_globalControlCountdown > 0
                ? UiSharedService.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds."
                : string.Empty);

        _uiSharedService.AttachLightlessTextTooltip("tt_ind_vfx", vfxHovered, vfxTip, delaySeconds: 0.10f, wrapEms: 40f);

        PopupIndividualSetting("Individual Pause", "Unpause all individuals", "Pause all individuals",
            FontAwesomeIcon.Play, FontAwesomeIcon.Pause,
            (perm) => { perm.SetPaused(false); return perm; },
            (perm) => { perm.SetPaused(true); return perm; });

        PopupIndividualSetting("Individual Sounds", "Enable sounds for all individuals", "Disable sounds for all individuals",
            FontAwesomeIcon.VolumeUp, FontAwesomeIcon.VolumeMute,
            (perm) => { perm.SetDisableSounds(false); return perm; },
            (perm) => { perm.SetDisableSounds(true); return perm; });

        PopupIndividualSetting("Individual Animations", "Enable animations for all individuals", "Disable animations for all individuals",
            FontAwesomeIcon.Running, FontAwesomeIcon.Stop,
            (perm) => { perm.SetDisableAnimations(false); return perm; },
            (perm) => { perm.SetDisableAnimations(true); return perm; });

        PopupIndividualSetting("Individual VFX", "Enable VFX for all individuals", "Disable VFX for all individuals",
            FontAwesomeIcon.Sun, FontAwesomeIcon.Circle,
            (perm) => { perm.SetDisableVFX(false); return perm; },
            (perm) => { perm.SetDisableVFX(true); return perm; });
    }

    private void DrawGlobalSyncshellButtons(float availableXWidth, float spacingX)
    {
        var buttonX = (availableXWidth - (spacingX * 4)) / 5f;
        var buttonY = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Pause).Y;
        var buttonSize = new Vector2(buttonX, buttonY);

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (ImGui.Button(FontAwesomeIcon.Pause.ToIconString(), buttonSize))
                ImGui.OpenPopup("Syncshell Pause");
        }

        var pauseHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        var pauseTip =
            "Globally resume or pause all syncshells." + UiSharedService.TooltipSeparator +
            "Note: This will not affect users with preferred permissions in syncshells." +
            (_globalControlCountdown > 0
                ? UiSharedService.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds."
                : string.Empty);

        _uiSharedService.AttachLightlessTextTooltip("tt_shell_pause", pauseHovered, pauseTip, delaySeconds: 0.10f, wrapEms: 42f);

        ImGui.SameLine();

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (ImGui.Button(FontAwesomeIcon.VolumeUp.ToIconString(), buttonSize))
                ImGui.OpenPopup("Syncshell Sounds");
        }

        var soundsHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        var soundsTip =
            "Globally enable or disable sound sync with all syncshells." + UiSharedService.TooltipSeparator +
            "Note: This will not affect users with preferred permissions in syncshells." +
            (_globalControlCountdown > 0
                ? UiSharedService.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds."
                : string.Empty);

        _uiSharedService.AttachLightlessTextTooltip("tt_shell_sounds", soundsHovered, soundsTip, delaySeconds: 0.10f, wrapEms: 42f);

        ImGui.SameLine();

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (ImGui.Button(FontAwesomeIcon.Running.ToIconString(), buttonSize))
                ImGui.OpenPopup("Syncshell Animations");
        }

        var animHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        var animTip =
            "Globally enable or disable animation sync with all syncshells." + UiSharedService.TooltipSeparator +
            "Note: This will not affect users with preferred permissions in syncshells." +
            (_globalControlCountdown > 0
                ? UiSharedService.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds."
                : string.Empty);

        _uiSharedService.AttachLightlessTextTooltip("tt_shell_anims", animHovered, animTip, delaySeconds: 0.10f, wrapEms: 42f);

        ImGui.SameLine();

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (ImGui.Button(FontAwesomeIcon.Sun.ToIconString(), buttonSize))
                ImGui.OpenPopup("Syncshell VFX");
        }

        var vfxHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        var vfxTip =
            "Globally enable or disable VFX sync with all syncshells." + UiSharedService.TooltipSeparator +
            "Note: This will not affect users with preferred permissions in syncshells." +
            (_globalControlCountdown > 0
                ? UiSharedService.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds."
                : string.Empty);

        _uiSharedService.AttachLightlessTextTooltip("tt_shell_vfx", vfxHovered, vfxTip, delaySeconds: 0.10f, wrapEms: 42f);

        ImGui.SameLine();

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0 || !UiSharedService.CtrlPressed());

            if (ImGui.Button(FontAwesomeIcon.Check.ToIconString(), buttonSize))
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

        var alignHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        var alignTip =
            "Globally align syncshell permissions to suggested syncshell permissions." + UiSharedService.TooltipSeparator +
            "Note: This will not affect users with preferred permissions in syncshells." + Environment.NewLine +
            "Note: If multiple users share one syncshell the permissions to that user will be set to " + Environment.NewLine +
            "the ones of the last applied syncshell in alphabetical order." + UiSharedService.TooltipSeparator +
            "Hold CTRL to enable this button" +
            (_globalControlCountdown > 0
                ? UiSharedService.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds."
                : string.Empty);

        _uiSharedService.AttachLightlessTextTooltip("tt_shell_align", alignHovered, alignTip, delaySeconds: 0.10f, wrapEms: 46f);

        PopupSyncshellSetting("Syncshell Pause", "Unpause all syncshells", "Pause all syncshells",
            FontAwesomeIcon.Play, FontAwesomeIcon.Pause,
            (perm) => { perm.SetPaused(false); return perm; },
            (perm) => { perm.SetPaused(true); return perm; });

        PopupSyncshellSetting("Syncshell Sounds", "Enable sounds for all syncshells", "Disable sounds for all syncshells",
            FontAwesomeIcon.VolumeUp, FontAwesomeIcon.VolumeMute,
            (perm) => { perm.SetDisableSounds(false); return perm; },
            (perm) => { perm.SetDisableSounds(true); return perm; });

        PopupSyncshellSetting("Syncshell Animations", "Enable animations for all syncshells", "Disable animations for all syncshells",
            FontAwesomeIcon.Running, FontAwesomeIcon.Stop,
            (perm) => { perm.SetDisableAnimations(false); return perm; },
            (perm) => { perm.SetDisableAnimations(true); return perm; });

        PopupSyncshellSetting("Syncshell VFX", "Enable VFX for all syncshells", "Disable VFX for all syncshells",
            FontAwesomeIcon.Sun, FontAwesomeIcon.Circle,
            (perm) => { perm.SetDisableVFX(false); return perm; },
            (perm) => { perm.SetDisableVFX(true); return perm; });
    }

    private void DrawSyncshellMenu(float availableWidth, float spacingX)
    {
        var buttonX = (availableWidth - (spacingX)) / 2f;

        using (ImRaii.Disabled(Snapshot.GroupPairs.Keys
            .Distinct()
            .Count(g => string.Equals(g.OwnerUID, _apiController.UID, StringComparison.Ordinal)) >= _apiController.ServerInfo.MaxGroupsCreatedByUser))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Plus, "Create new Syncshell", buttonX))
            {
                _lightlessMediator.Publish(new UiToggleMessage(typeof(CreateSyncshellUI)));
            }
            ImGui.SameLine();
        }

        using (ImRaii.Disabled(Snapshot.GroupPairs.Keys.Distinct().Count() >= _apiController.ServerInfo.MaxGroupsJoinedByUser))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Users, "Join existing Syncshell", buttonX))
            {
                _lightlessMediator.Publish(new UiToggleMessage(typeof(JoinSyncshellUI)));
            }
        }
    }
    
    private int GetNearbySyncshellCount()
    {
        if (!_lightFinderService.IsBroadcasting)
            return 0;

        var myHashedCid = GetCachedCidHash();
        _nearbySyncshellBuffer.Clear();
        foreach (var broadcast in _lightFinderScannerService.GetActiveSyncshellBroadcasts())
        {
            var gid = broadcast.GID;
            if (string.IsNullOrEmpty(gid))
            {
                continue;
            }

            if (string.Equals(broadcast.HashedCID, myHashedCid, StringComparison.Ordinal))
            {
                continue;
            }

            _nearbySyncshellBuffer.Add(gid);
        }

        return _nearbySyncshellBuffer.Count;
    }

    private string GetCachedCidHash()
    {
        var cid = _dalamudUtilService.GetCID();
        if (cid != _cachedCid || string.IsNullOrEmpty(_cachedCidHash))
        {
            _cachedCid = cid;
            _cachedCidHash = cid.ToString().GetHash256();
        }

        return _cachedCidHash;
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
        _uiSharedService.AttachLightlessTextTooltip("tt_usercfg_analysis", analysisHovered, "View and analyze your generated character data", delaySeconds: 0.10f, wrapEms: 40f);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Running, "Character Data Hub", availableWidth))
            _lightlessMediator.Publish(new UiToggleMessage(typeof(CharaDataHubUi)));

        var hubHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        _uiSharedService.AttachLightlessTextTooltip("tt_usercfg_hub", hubHovered, "Open the Character Data Hub", delaySeconds: 0.10f);
    }

    private async Task GlobalControlCountdown(int countdown)
    {
#if DEBUG
        return;
#endif

        _globalControlCountdown = countdown;
        while (_globalControlCountdown > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            _globalControlCountdown--;
        }
    }

    private void PopupIndividualSetting(string popupTitle, string enableText, string disableText,
                    FontAwesomeIcon enableIcon, FontAwesomeIcon disableIcon,
        Func<UserPermissions, UserPermissions> actEnable, Func<UserPermissions, UserPermissions> actDisable)
    {
        if (ImGui.BeginPopup(popupTitle))
        {
            if (_uiSharedService.IconTextButton(enableIcon, enableText, null, true))
            {
                _ = GlobalControlCountdown(10);
                var bulkIndividualPairs = Snapshot.PairsWithGroups.Keys
                    .Where(g => g.IndividualPairStatus == IndividualPairStatus.Bidirectional)
                    .ToDictionary(g => g.UserPair.User.UID, g =>
                    {
                        return actEnable(g.UserPair.OwnPermissions);
                    }, StringComparer.Ordinal);

                _ = _apiController.SetBulkPermissions(new(bulkIndividualPairs, new(StringComparer.Ordinal))).ConfigureAwait(false);
                ImGui.CloseCurrentPopup();
            }

            if (_uiSharedService.IconTextButton(disableIcon, disableText, null, true))
            {
                _ = GlobalControlCountdown(10);
                var bulkIndividualPairs = Snapshot.PairsWithGroups.Keys
                    .Where(g => g.IndividualPairStatus == IndividualPairStatus.Bidirectional)
                    .ToDictionary(g => g.UserPair.User.UID, g =>
                    {
                        return actDisable(g.UserPair.OwnPermissions);
                    }, StringComparer.Ordinal);

                _ = _apiController.SetBulkPermissions(new(bulkIndividualPairs, new(StringComparer.Ordinal))).ConfigureAwait(false);
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
    }
    private void PopupSyncshellSetting(string popupTitle, string enableText, string disableText,
        FontAwesomeIcon enableIcon, FontAwesomeIcon disableIcon,
        Func<GroupUserPreferredPermissions, GroupUserPreferredPermissions> actEnable,
        Func<GroupUserPreferredPermissions, GroupUserPreferredPermissions> actDisable)
    {
        if (ImGui.BeginPopup(popupTitle))
        {

            if (_uiSharedService.IconTextButton(enableIcon, enableText, null, true))
            {
                _ = GlobalControlCountdown(10);
                var bulkSyncshells = Snapshot.GroupPairs.Keys
                    .OrderBy(u => u.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Group.GID, g =>
                    {
                        return actEnable(g.GroupUserPermissions);
                    }, StringComparer.Ordinal);

                _ = _apiController.SetBulkPermissions(new(new(StringComparer.Ordinal), bulkSyncshells)).ConfigureAwait(false);
                ImGui.CloseCurrentPopup();
            }

            if (_uiSharedService.IconTextButton(disableIcon, disableText, null, true))
            {
                _ = GlobalControlCountdown(10);
                var bulkSyncshells = Snapshot.GroupPairs.Keys
                    .OrderBy(u => u.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Group.GID, g =>
                    {
                        return actDisable(g.GroupUserPermissions);
                    }, StringComparer.Ordinal);

                _ = _apiController.SetBulkPermissions(new(new(StringComparer.Ordinal), bulkSyncshells)).ConfigureAwait(false);
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
    }
}
