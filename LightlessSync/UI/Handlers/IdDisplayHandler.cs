using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Dto.Group;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.Models;
using LightlessSync.UI.Optimization;
using LightlessSync.UI.PairList;
using LightlessSync.UI.Style;
using LightlessSync.UI.Tooltips;
using System.Numerics;

namespace LightlessSync.UI.Handlers;

public class IdDisplayHandler
{
    private const string GroupTextTooltipId = "group_text_tooltip";
    private const string GroupEditTooltipId = "group_edit_tooltip";
    private const string PairNameTooltipId = "pair_name_tooltip";
    private const string PairPerformanceTooltipId = "pair_performance_tooltip";
    private const string PairEditTooltipId = "pair_edit_tooltip";

    private readonly LightlessConfigService _lightlessConfigService;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly LightlessMediator _mediator;
    private readonly ServerConfigurationManager _serverManager;
    private readonly UiSharedService _uiSharedService;
    private readonly PairUiEntryFactory _pairUiEntryFactory;
    private readonly Dictionary<string, bool> _showIdForEntry = new(StringComparer.Ordinal);
    private readonly UiFormattedTextCache _formattedTextCache = new();
    private readonly UiPerformanceTextCache _compactPerformanceTextCache = new();
    private readonly UiTextClipCache _compactPerformanceClipCache = new();
    private readonly QuickProfileHoverTracker _quickProfileHover = new();
    private string _editComment = string.Empty;
    private string _editEntry = string.Empty;
    private bool _editIsUid = false;

    private Vector4 _currentBg = new(0.15f, 0.15f, 0.15f, 1f);
    private float _highlightBoost;

    public IdDisplayHandler(
        LightlessMediator mediator,
        ServerConfigurationManager serverManager,
        LightlessConfigService lightlessConfigService,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        UiSharedService uiSharedService,
        PairUiEntryFactory pairUiEntryFactory)
    {
        _mediator = mediator;
        _serverManager = serverManager;
        _lightlessConfigService = lightlessConfigService;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _uiSharedService = uiSharedService;
        _pairUiEntryFactory = pairUiEntryFactory;
    }

    public void BeginQuickProfileHoverFrame()
        => _quickProfileHover.BeginFrame();

    public void EndQuickProfileHoverFrame()
        => HideQuickProfile(_quickProfileHover.EndFrame());

    public void CancelQuickProfileHover()
        => HideQuickProfile(_quickProfileHover.Cancel());

    public bool DrawGroupText(GroupFullInfoDto group, float textPosX, float editBoxWidth)
    {
        (bool textIsUid, string playerText) = GetGroupText(group);
        return DrawGroupText(group, textIsUid, playerText, textPosX, editBoxWidth, out _);
    }

    internal bool DrawGroupText(
        GroupFullInfoDto group,
        bool textIsUid,
        string playerText,
        float textPosX,
        float editBoxWidth,
        out bool ownsInput,
        Vector4? textColor = null,
        bool allowInput = true)
    {
        ImGui.SameLine(textPosX);
        bool rightClickHandled = false;
        ownsInput = false;
        if (!string.Equals(_editEntry, group.GID, StringComparison.Ordinal))
        {
            using (ImRaii.PushFont(UiBuilder.MonoFont, textIsUid))
            using (ImRaii.PushColor(ImGuiCol.Text, textColor ?? default, textColor.HasValue))
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(playerText);
            }

            var groupHovered = allowInput && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            ownsInput = groupHovered;
            if (_uiSharedService.LightlessTooltipReady(GroupTextTooltipId, groupHovered, 0.05f))
                TooltipRenderer.Draw(BuildGroupNameTooltip(), maximumWidth: 520f);

            if (allowInput && ImGui.IsItemClicked(ImGuiMouseButton.Left))
            {
                var prevState = textIsUid;
                if (_showIdForEntry.TryGetValue(group.GID, out bool value))
                {
                    prevState = value;
                }

                _showIdForEntry[group.GID] = !prevState;
                _mediator.Publish(new RefreshUiMessage());
            }

            if (allowInput && ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                if (_editIsUid)
                {
                    _serverManager.SetNoteForUid(_editEntry, _editComment, save: true);
                }
                else
                {
                    _serverManager.SetNoteForGid(_editEntry, _editComment, save: true);
                }

                _editComment = _serverManager.GetNoteForGid(group.GID) ?? string.Empty;
                _editEntry = group.GID;
                _editIsUid = false;
                rightClickHandled = true;
            }

            if (allowInput && ImGui.IsItemClicked(ImGuiMouseButton.Middle))
            {
                _mediator.Publish(new GroupProfileOpenStandaloneMessage(group.Group));
            }
        }
        else
        {
            ImGui.AlignTextToFramePadding();

            ImGui.SetNextItemWidth(editBoxWidth);
            bool save;
            using (ImRaii.Disabled(!allowInput))
            {
                save = ImGui.InputTextWithHint("", "Name/Notes", ref _editComment, 255, ImGuiInputTextFlags.EnterReturnsTrue);
            }

            if (allowInput && save)
            {
                _serverManager.SetNoteForGid(group.GID, _editComment, save: true);
                _editEntry = string.Empty;
                _mediator.Publish(new RefreshUiMessage());
            }

            if (allowInput && ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _editEntry = string.Empty;
                rightClickHandled = true;
            }

            var saveHover = allowInput && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            ownsInput = saveHover;
            _uiSharedService.AttachLightlessTextTooltip(GroupEditTooltipId, saveHover, "Hit ENTER to save\nRight click to cancel", delaySeconds: 0.05f);
        }

        return rightClickHandled;
    }

    public bool DrawPairText(string id, PairUiEntry entry, float textPosX, float editBoxWidth, bool allowInput = true)
    {
        ImGui.SameLine(textPosX);
        var config = _lightlessConfigService.Current;
        var pair = entry.DisplayEntry.Pair;
        (bool textIsUid, string playerText) = GetPlayerText(
            entry,
            ShowUidInsteadOfName(pair),
            config.ShowCharacterNameInsteadOfNotesForVisible,
            config.PreferNotesOverNamesForVisible);

        void ToolTip(string stableId, bool hovered, string text, float delay = 0.05f)
            => _uiSharedService.AttachLightlessTextTooltip(stableId, hovered, text, delaySeconds: delay);

        if (!string.Equals(_editEntry, pair.UserData.UID, StringComparison.Ordinal))
        {
            bool rightClickHandled = false;
            var targetFontSize = ImGui.GetFontSize();
            var font = textIsUid ? UiBuilder.MonoFont : ImGui.GetFont();
            var rowWidth = MathF.Max(editBoxWidth, 0f);
            float rowRightLimit = 0f;
            Vector2 nameRectMin;
            Vector2 nameRectMax;
            float frameHeightForStats = 0f;

            using (ImRaii.PushFont(font, textIsUid))
            {
                ImGui.AlignTextToFramePadding();
                var rowStart = ImGui.GetCursorScreenPos();
                rowRightLimit = rowStart.X + rowWidth;
                var formattedText = _formattedTextCache.Resolve(
                    pair.UserData.UID,
                    playerText,
                    config.useColoredUIDs && pair.UserData.HasVanity,
                    pair.UserData.TextColorHex,
                    pair.UserData.TextGlowColorHex);

                var drawList = ImGui.GetWindowDrawList();
                bool useHighlight = false;
                float highlightPadX = 0f;
                float highlightPadY = 0f;

                if (formattedText.HasColor && formattedText.HighlightBoost > 0f)
                {
                    var style = ImGui.GetStyle();
                    useHighlight = true;
                    highlightPadX = MathF.Max(style.FramePadding.X * 0.6f, 2f * ImGuiHelpers.GlobalScale);
                    highlightPadY = MathF.Max(style.FramePadding.Y * 0.55f, 1.25f * ImGuiHelpers.GlobalScale);
                    drawList.ChannelsSplit(2);
                    drawList.ChannelsSetCurrent(1);
                    _highlightBoost = formattedText.HighlightBoost;
                }
                else
                {
                    _highlightBoost = 0f;
                }

                UiText.DrawWithHitbox(formattedText, rowStart, targetFontSize, font, pair.UserData.UID);
                nameRectMin = ImGui.GetItemRectMin();
                nameRectMax = ImGui.GetItemRectMax();

                if (useHighlight)
                {
                    var style = ImGui.GetStyle();
                    var frameHeight = ImGui.GetFrameHeight();
                    var rowTop = rowStart.Y - style.FramePadding.Y;
                    var rowBottom = rowTop + frameHeight;

                    var highlightMin = new Vector2(nameRectMin.X - highlightPadX, rowTop - highlightPadY);
                    var highlightMax = new Vector2(nameRectMax.X + highlightPadX, rowBottom + highlightPadY);

                    var windowPos = ImGui.GetWindowPos();
                    var contentMin = windowPos + ImGui.GetWindowContentRegionMin();
                    var contentMax = windowPos + ImGui.GetWindowContentRegionMax();
                    highlightMin.X = MathF.Max(highlightMin.X, contentMin.X);
                    highlightMax.X = MathF.Min(highlightMax.X, contentMax.X);
                    highlightMin.Y = MathF.Max(highlightMin.Y, contentMin.Y);
                    highlightMax.Y = MathF.Min(highlightMax.Y, contentMax.Y);

                    var highlightColor = new Vector4(
                        0.25f + _highlightBoost,
                        0.25f + _highlightBoost,
                        0.25f + _highlightBoost,
                        1f);

                    highlightColor = Luminance.BackgroundContrast(formattedText.TextColor, formattedText.GlowColor, highlightColor, ref _currentBg);

                    float rounding = style.FrameRounding > 0f ? style.FrameRounding : 5f * ImGuiHelpers.GlobalScale;
                    drawList.ChannelsSetCurrent(0);
                    drawList.AddRectFilled(highlightMin, highlightMax, ImGui.GetColorU32(highlightColor), rounding);

                    var borderColor = style.Colors[(int)ImGuiCol.Border];
                    borderColor.W *= 0.25f;
                    drawList.AddRect(highlightMin, highlightMax, ImGui.GetColorU32(borderColor), rounding);
                    drawList.ChannelsMerge();
                }
            }

            frameHeightForStats = ImGui.GetFrameHeight();

            var hoveredName = allowInput && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem | ImGuiHoveredFlags.AllowWhenOverlapped);

            if (hoveredName)
            {
                long delayMilliseconds = (long)Math.Max(0d, config.QuickProfileHoverDelay * 1000d);
                QuickProfileHoverChange hoverChange = _quickProfileHover.Observe(
                    id,
                    pair.UserData.UID,
                    Environment.TickCount64,
                    delayMilliseconds,
                    config.ShowQuickProfilesOnHover);
                HideQuickProfile(hoverChange.HideUid);
                if (hoverChange.Show)
                    _mediator.Publish(new ShowQuickProfileOnHoverMessage(pair));

                if (_uiSharedService.LightlessTooltipReady(PairNameTooltipId, hoveredName, 0.03f))
                {
                    TooltipRenderer.Draw(BuildPairNameTooltip(pair.UserData.AliasOrUID), maximumWidth: 520f);
                }
            }

            if (allowInput && ImGui.IsItemClicked(ImGuiMouseButton.Left))
            {
                var prevState = textIsUid;
                if (_showIdForEntry.TryGetValue(pair.UserData.UID, out var value))
                    prevState = value;

                _showIdForEntry[pair.UserData.UID] = !prevState;
            }

            if (allowInput && ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                if (_editIsUid)
                    _serverManager.SetNoteForUid(_editEntry, _editComment, save: true);
                else
                    _serverManager.SetNoteForGid(_editEntry, _editComment, save: true);

                _editComment = pair.GetNote() ?? string.Empty;
                _editEntry = pair.UserData.UID;
                _editIsUid = true;
                rightClickHandled = true;
            }

            if (allowInput && ImGui.IsItemClicked(ImGuiMouseButton.Middle))
                _mediator.Publish(new ProfileOpenRequestedMessage(pair));

            if (TryGetCompactPerformanceMetrics(entry, out var metrics)
                && _compactPerformanceTextCache.TryResolve(pair.UserData.UID, metrics, out var compactPerformanceText))
            {
                ImGui.SameLine();

                const float compactFontScale = 0.85f;
                var targetX = ImGui.GetCursorScreenPos().X;
                var availableWidth = MathF.Max(rowRightLimit - targetX, 0f);
                var layoutWidth = availableWidth / compactFontScale;
                var metricsSlotHeight = MathF.Max(frameHeightForStats, ImGui.GetFrameHeight());

                var performanceText = string.Empty;
                var wasTruncated = false;
                if (layoutWidth > 0f)
                {
                    performanceText = _compactPerformanceClipCache.ClipToWidth(compactPerformanceText, layoutWidth);
                    wasTruncated = !string.Equals(performanceText, compactPerformanceText, StringComparison.Ordinal);
                }

                if (!string.IsNullOrEmpty(performanceText))
                {
                    var metricsFont = ImGui.GetFont();
                    var fontSize = ImGui.GetFontSize() * compactFontScale;
                    var textSize = ImGui.CalcTextSize(performanceText) * compactFontScale;
                    var nameHeight = MathF.Max(nameRectMax.Y - nameRectMin.Y, fontSize);
                    var textPos = new Vector2(targetX, nameRectMin.Y + MathF.Max((nameHeight - textSize.Y) * 0.5f, 0f));
                    ImGui.GetWindowDrawList().AddText(metricsFont, fontSize, textPos, ImGui.GetColorU32(ImGuiCol.TextDisabled), performanceText);

                    if (wasTruncated)
                    {
                        var hoveredPerf = allowInput && ImGui.IsMouseHoveringRect(textPos, textPos + textSize);
                        ToolTip(PairPerformanceTooltipId, hoveredPerf, compactPerformanceText, delay: 0.05f);
                    }
                }

                ImGui.Dummy(new Vector2(MathF.Max(availableWidth, 1f), metricsSlotHeight));
            }

            return rightClickHandled;
        }
        else
        {
            bool rightClickHandled = false;
            ImGui.AlignTextToFramePadding();

            ImGui.SetNextItemWidth(MathF.Max(editBoxWidth, 0f));
            bool save;
            using (ImRaii.Disabled(!allowInput))
            {
                save = ImGui.InputTextWithHint("##" + pair.UserData.UID, "Nick/Notes", ref _editComment, 255, ImGuiInputTextFlags.EnterReturnsTrue);
            }

            if (allowInput && save)
            {
                _serverManager.SetNoteForUid(pair.UserData.UID, _editComment);
                _serverManager.SaveNotes();
                _mediator.Publish(new RefreshUiMessage());
                _editEntry = string.Empty;
            }

            if (allowInput && ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _editEntry = string.Empty;
                rightClickHandled = true;
            }

            var hoveredEdit = allowInput
                && (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive());
            var editTip = "Hit ENTER to save" + UiSharedService.TooltipSeparator + "Right click to cancel";
            ToolTip(PairEditTooltipId, hoveredEdit, editTip, delay: 0.02f);
            return rightClickHandled;
        }
    }

    private void HideQuickProfile(string? uid)
    {
        if (!string.IsNullOrEmpty(uid))
            _mediator.Publish(new HideQuickProfileOnHoverMessage(uid));
    }

    public (bool isGid, string text) GetGroupText(GroupFullInfoDto group)
    {
        var textIsGid = true;
        bool showUidInsteadOfName = ShowGidInsteadOfName(group);
        string? groupText = _serverManager.GetNoteForGid(group.GID);
        if (!showUidInsteadOfName && groupText != null)
        {
            if (string.IsNullOrEmpty(groupText))
            {
                groupText = group.GroupAliasOrGID;
            }
            else
            {
                textIsGid = false;
            }
        }
        else
        {
            groupText = group.GroupAliasOrGID;
        }

        return (textIsGid, groupText!);
    }

    public (bool isUid, string text) GetPlayerText(Pair pair)
    {
        var textIsUid = true;
        bool showUidInsteadOfName = ShowUidInsteadOfName(pair);
        string? playerText = _serverManager.GetNoteForUid(pair.UserData.UID);
        if (!showUidInsteadOfName && playerText != null)
        {
            if (string.IsNullOrEmpty(playerText))
            {
                playerText = pair.UserData.AliasOrUID;
            }
            else
            {
                textIsUid = false;
            }
        }
        else
        {
            playerText = pair.UserData.AliasOrUID;
        }

        if (_lightlessConfigService.Current.ShowCharacterNameInsteadOfNotesForVisible && pair.IsVisible && !showUidInsteadOfName)
        {
            playerText = pair.PlayerName;
            textIsUid = false;
            if (_lightlessConfigService.Current.PreferNotesOverNamesForVisible)
            {
                var note = pair.GetNote();
                if (note != null)
                {
                    playerText = note;
                }
            }
        }

        return (textIsUid, playerText!);
    }

    private static (bool isUid, string text) GetPlayerText(
        PairUiEntry entry,
        bool showUidInsteadOfName,
        bool showCharacterNameInsteadOfNotes,
        bool preferNotesOverNames)
    {
        var textIsUid = true;
        var playerText = entry.AliasOrUid;

        if (!showUidInsteadOfName && !string.IsNullOrEmpty(entry.Note))
        {
            playerText = entry.Note;
            textIsUid = false;
        }

        if (showCharacterNameInsteadOfNotes && entry.IsVisible && !showUidInsteadOfName)
        {
            playerText = entry.DisplayName;
            textIsUid = false;

            if (preferNotesOverNames && !string.IsNullOrEmpty(entry.Note))
            {
                playerText = entry.Note;
            }
        }

        return (textIsUid, playerText);
    }

    private bool TryGetCompactPerformanceMetrics(PairUiEntry entry, out UiPerformanceTextMetrics metrics)
    {
        metrics = default;
        var config = _playerPerformanceConfigService.Current;
        if (!config.ShowPerformanceIndicator || !config.ShowPerformanceUsageNextToName)
        {
            return false;
        }

        var lightlessConfig = _lightlessConfigService.Current;
        var useVisibleSortMetrics = entry.IsVisible && lightlessConfig.ShowVisibleUsersSeparately;
        var preferEffectiveVram = !useVisibleSortMetrics || lightlessConfig.VisiblePairSortMode != VisiblePairSortMode.VramUsage;

        PairDisplayRuntimeState state = _pairUiEntryFactory.GetPerformance(entry).State;
        metrics = new UiPerformanceTextMetrics(state.GetVramBytes(preferEffectiveVram), state.Triangles?.Active ?? -1);
        return metrics.HasData;
    }

    internal void Clear()
    {
        _editEntry = string.Empty;
        _editComment = string.Empty;
    }

    internal void OpenProfile(Pair entry)
    {
        _mediator.Publish(new ProfileOpenRequestedMessage(entry));
    }

    internal static TooltipContent BuildPairNameTooltip(string aliasOrUid)
        => new TooltipContent()
            .Shortcut("Left click", "Switch between UID and nickname")
            .Shortcut("Right click", "Change nickname for " + aliasOrUid)
            .Shortcut("Middle click", "Open profile in a separate window");

    internal static TooltipContent BuildGroupNameTooltip()
        => new TooltipContent()
            .Shortcut("Left click", "Switch between ID and alias")
            .Shortcut("Right click", "Edit notes for this syncshell")
            .Shortcut("Middle click", "Open syncshell profile in a separate window");

    private bool ShowGidInsteadOfName(GroupFullInfoDto group)
    {
        _showIdForEntry.TryGetValue(group.GID, out var showidInsteadOfName);

        return showidInsteadOfName;
    }

    private bool ShowUidInsteadOfName(Pair pair)
    {
        _showIdForEntry.TryGetValue(pair.UserData.UID, out var showidInsteadOfName);

        return showidInsteadOfName;
    }

}
