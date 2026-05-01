using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using ImSharp;
using LightlessSync.UI.Handlers;
using LightlessSync.UI.Models;
using System.Collections.Immutable;
using LightlessSync.UI.Style;
using System.Numerics;

namespace LightlessSync.UI.Components;

public abstract class DrawFolderBase : IDrawFolder
{
    public IImmutableList<DrawUserPair> DrawPairs { get; init; }
    protected readonly string _id;
    protected readonly IImmutableList<PairUiEntry> _allPairs;
    protected readonly TagHandler _tagHandler;
    protected readonly UiSharedService _uiSharedService;
    private float _menuWidth = -1;
    private int _onlinePairs;
    private int _totalPairs;
    private IImmutableList<DrawUserPair>? _cachedOnlineCountSource;
    private int _cachedOnlineCount;
    public int OnlinePairs => _onlinePairs;
    public int TotalPairs => _totalPairs;
    private bool _wasHovered = false;
    private bool _suppressNextRowToggle;
    private bool _rowClickArmed;

    protected DrawFolderBase(string id, IImmutableList<DrawUserPair> drawPairs,
        IImmutableList<PairUiEntry> allPairs, TagHandler tagHandler, UiSharedService uiSharedService)
    {
        _id = id;
        DrawPairs = drawPairs;
        _allPairs = allPairs;
        _tagHandler = tagHandler;
        _uiSharedService = uiSharedService;
        _totalPairs = allPairs.Count;
    }

    protected abstract bool RenderIfEmpty { get; }
    protected abstract bool RenderMenu { get; }
    protected virtual bool EnableRowClick => true;

    public void Draw()
    {
        var drawPairCount = DrawPairs.Count;
        if (!RenderIfEmpty && drawPairCount == 0) return;

        _onlinePairs = CountOnlinePairs(drawPairCount);
        _suppressNextRowToggle = false;

        using var id = ImRaii.PushId("folder_" + _id);
        var color = ImRaii.PushColor(ImGuiCol.ChildBg, ImGui.GetColorU32(ImGuiCol.FrameBgHovered), _wasHovered);
        using (ImRaii.Child("folder__" + _id, new Vector2(UiSharedService.GetWindowContentRegionWidth() - ImGui.GetCursorPosX(), ImGui.GetFrameHeight())))
        {
            // draw opener
            var icon = _tagHandler.IsTagOpen(_id) ? FontAwesomeIcon.CaretDown : FontAwesomeIcon.CaretRight;

            ImGui.AlignTextToFramePadding();

            _uiSharedService.IconText(icon);
            if (ImGui.IsItemClicked())
            {
                ToggleFolderOpen();
                SuppressNextRowToggle();
            }

            ImGui.SameLine();
            var leftSideEnd = DrawIcon();

            ImGui.SameLine();
            var rightSideStart = DrawRightSideInternal();

            // draw name
            ImGui.SameLine(leftSideEnd);
            DrawName(rightSideStart - leftSideEnd);
        }

        var rowHovered = ImGui.IsItemHovered();
        _wasHovered = rowHovered;

        if (EnableRowClick)
        {
            if (rowHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !_suppressNextRowToggle)
            {
                _rowClickArmed = true;
            }

            if (_rowClickArmed && rowHovered && ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            {
                ToggleFolderOpen();
                _rowClickArmed = false;
            }

            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                _rowClickArmed = false;
            }
        }
        else
        {
            _rowClickArmed = false;
        }

        if (_wasHovered)
        {
            Selune.RegisterHighlight(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), spanFullWidth: true);
        }

        color.Dispose();

        _suppressNextRowToggle = false;

        ImGui.Separator();

        // if opened draw content
        if (_tagHandler.IsTagOpen(_id))
        {
            using var indent = ImRaii.PushIndent(_uiSharedService.GetIconSize(FontAwesomeIcon.EllipsisV).X + ImGui.GetStyle().ItemSpacing.X, false);
            if (drawPairCount > 0)
            {
                using var clipper = new Im.ListClipper(drawPairCount, ImGui.GetFrameHeightWithSpacing());
                while (clipper.Step())
                {
                    for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; ++i)
                    {
                        DrawPairs[i].DrawPairedClient();
                    }
                }
            }
            else
            {
                ImGui.TextUnformatted("No users (online)");
            }

            ImGui.Separator();
        }
    }

    private int CountOnlinePairs(int drawPairCount)
    {
        if (drawPairCount == 0)
        {
            return 0;
        }

        // Cached; DrawPairs is immutable so ref-equality detects changes
        if (ReferenceEquals(_cachedOnlineCountSource, DrawPairs))
        {
            return _cachedOnlineCount;
        }

        var onlineCount = 0;
        foreach (var drawPair in DrawPairs)
        {
            if (drawPair.DisplayEntry.IsOnline)
            {
                onlineCount++;
            }
        }

        _cachedOnlineCountSource = DrawPairs;
        _cachedOnlineCount = onlineCount;
        return onlineCount;
    }

    protected abstract float DrawIcon();

    protected abstract void DrawMenu(float menuWidth);

    protected abstract void DrawName(float width);

    protected abstract float DrawRightSide(float currentRightSideX);

    private float DrawRightSideInternal()
    {
        var barButtonSize = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.EllipsisV);
        var spacingX = ImGui.GetStyle().ItemSpacing.X;
        var windowEndX = ImGui.GetWindowContentRegionMin().X + UiSharedService.GetWindowContentRegionWidth();

        // Flyout Menu
        var rightSideStart = windowEndX - (RenderMenu ? (barButtonSize.X + spacingX) : spacingX);

        if (RenderMenu)
        {
            ImGui.SameLine(windowEndX - barButtonSize.X);
            if (_uiSharedService.IconButton(FontAwesomeIcon.EllipsisV))
            {
                SuppressNextRowToggle();
                ImGui.OpenPopup("User Flyout Menu");
            }
            DrawListIconButtonHighlight();
            if (ImGui.BeginPopup("User Flyout Menu"))
            {
                using (ImRaii.PushId($"buttons-{_id}")) DrawMenu(_menuWidth);
                _menuWidth = ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X;
                ImGui.EndPopup();
            }
            else
            {
                _menuWidth = 0;
            }
        }
        return DrawRightSide(rightSideStart);
    }

    protected void SuppressNextRowToggle()
    {
        _suppressNextRowToggle = true;
    }

    protected void DrawListIconButtonHighlight()
    {
        var isActive = ImGui.IsItemActive();
        var isHovered = isActive || ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        if (isHovered)
        {
            Selune.RegisterHighlight(
                ImGui.GetItemRectMin(),
                ImGui.GetItemRectMax(),
                SeluneHighlightMode.Both,
                borderOnly: true,
                borderThicknessOverride: 4f,
                exactSize: true,
                clipToElement: true,
                roundingOverride: ImGui.GetStyle().FrameRounding,
                highlightColorOverride: isActive ? UIColors.Get("LightlessPurpleActive") : UIColors.Get("LightlessPurple"),
                highlightAlphaOverride: isActive ? 2.6f : 1.7f);
        }
    }

    private void ToggleFolderOpen()
    {
        _tagHandler.SetTagOpen(_id, !_tagHandler.IsTagOpen(_id));
    }
}