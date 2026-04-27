using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal readonly record struct SelectionListChild(
    string Id,
    string Label,
    bool Selected);

internal readonly record struct SelectionListNode(
    string Id,
    string Label,
    FontAwesomeIcon Icon,
    bool Selected,
    bool Expanded,
    Vector4 AccentColor,
    IReadOnlyList<SelectionListChild> Children);

internal readonly record struct SelectionListStyle(
    Vector4 TopTextColor,
    Vector4 TopSelectedTextColor,
    Vector4 TopHoverTextColor,
    Vector4 ChildTextColor,
    Vector4 ChildSelectedTextColor,
    Vector4 TreeLineColor,
    Vector4 ChildHoverBackground)
{
    public float TopRowHeight { get; init; } = 24f;
    public float ChildRowHeight { get; init; } = 22f;
    public float SectionGap { get; init; } = 8f;
    public float ChildIndent { get; init; } = 20f;
    public float TextInset { get; init; } = 4f;
    public float TopIconGap { get; init; } = 8f;
    public float TopIconWidth { get; init; } = 14f;
}

internal readonly record struct SelectionListResult(
    string? NodeId,
    string? ChildId);

internal static class SelectionList
{
    public static SelectionListResult Draw(string id, IReadOnlyList<SelectionListNode> nodes, in SelectionListStyle style)
    {
        var clickedNodeId = default(string);
        var clickedChildId = default(string);
        var scale = ImGuiHelpers.GlobalScale;

        ImGui.PushID(id);
        try
        {
            foreach (var node in nodes)
            {
                var topRowHeight = style.TopRowHeight * scale;
                var topRowWidth = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
                var topRowMin = ImGui.GetCursorScreenPos();
                //var topRowMax = topRowMin + new Vector2(topRowWidth, topRowHeight);

                if (ImGui.InvisibleButton($"##node-{node.Id}", new Vector2(topRowWidth, topRowHeight)))
                {
                    clickedNodeId = node.Id;
                }

                var topHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
                var drawList = ImGui.GetWindowDrawList();
                var topColor = node.Selected
                    ? style.TopSelectedTextColor
                    : topHovered
                        ? style.TopHoverTextColor
                        : style.TopTextColor;
                var iconColor = node.Selected
                    ? node.AccentColor with { W = 0.96f }
                    : topHovered
                        ? node.AccentColor with { W = 0.80f }
                        : node.AccentColor with { W = 0.54f };
                var textStartX = topRowMin.X + ((style.TextInset + style.TopIconWidth + style.TopIconGap) * scale);

                using (ImRaii.PushFont(UiBuilder.IconFont))
                {
                    var iconText = node.Icon.ToIconString();
                    var iconSize = ImGui.CalcTextSize(iconText);
                    var iconPosition = topRowMin + new Vector2(
                        style.TextInset * scale,
                        ((topRowHeight - iconSize.Y) * 0.5f));
                    drawList.AddText(UiBuilder.IconFont, ImGui.GetFontSize(), iconPosition, ImGui.GetColorU32(iconColor), iconText);
                }

                drawList.AddText(
                    new Vector2(textStartX, topRowMin.Y + ((topRowHeight - ImGui.GetTextLineHeight()) * 0.5f)),
                    ImGui.GetColorU32(topColor),
                    node.Label);

                if (!node.Expanded || node.Children.Count == 0)
                {
                    ImGui.Dummy(new Vector2(0f, style.SectionGap * scale));
                    continue;
                }

                var lineX = topRowMin.X + (style.ChildIndent * scale);
                float? firstChildCenterY = null;
                var lastChildCenterY = 0f;

                for (var childIndex = 0; childIndex < node.Children.Count; childIndex++)
                {
                    var child = node.Children[childIndex];
                    var childRowWidth = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
                    var childRowHeight = style.ChildRowHeight * scale;
                    var childRowMin = ImGui.GetCursorScreenPos();
                    var childRowMax = childRowMin + new Vector2(childRowWidth, childRowHeight);

                    if (ImGui.InvisibleButton($"##child-{child.Id}", new Vector2(childRowWidth, childRowHeight)))
                    {
                        clickedChildId = child.Id;
                    }

                    var childHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
                    var childCenterY = childRowMin.Y + (childRowHeight * 0.5f);
                    firstChildCenterY ??= childCenterY;
                    lastChildCenterY = childCenterY;

                    if (childHovered || child.Selected)
                    {
                        var childBackground = child.Selected
                            ? node.AccentColor with { W = 0.10f }
                            : style.ChildHoverBackground;
                        drawList.AddRectFilled(
                            new Vector2(childRowMin.X + ((style.ChildIndent - 2f) * scale), childRowMin.Y + (2f * scale)),
                            new Vector2(childRowMax.X, childRowMax.Y - (2f * scale)),
                            ImGui.GetColorU32(childBackground),
                            6f * scale);
                    }

                    drawList.AddLine(
                        new Vector2(lineX, childCenterY),
                        new Vector2(lineX + (9f * scale), childCenterY),
                        ImGui.GetColorU32(style.TreeLineColor),
                        1f * scale);

                    if (child.Selected)
                    {
                        drawList.AddRectFilled(
                            new Vector2(lineX - (4f * scale), childRowMin.Y + (3f * scale)),
                            new Vector2(lineX - (2f * scale), childRowMax.Y - (3f * scale)),
                            ImGui.GetColorU32(node.AccentColor),
                            999f);
                    }

                    var childTextColor = child.Selected
                        ? node.AccentColor with { W = 0.98f }
                        : style.ChildTextColor;
                    drawList.AddText(
                        new Vector2(lineX + (16f * scale), childRowMin.Y + ((childRowHeight - ImGui.GetTextLineHeight()) * 0.5f)),
                        ImGui.GetColorU32(childTextColor),
                        child.Label);
                }

                if (firstChildCenterY.HasValue)
                {
                    drawList.AddLine(
                        new Vector2(lineX, firstChildCenterY.Value),
                        new Vector2(lineX, lastChildCenterY),
                        ImGui.GetColorU32(style.TreeLineColor),
                        1f * scale);
                }

                ImGui.Dummy(new Vector2(0f, style.SectionGap * scale));
            }
        }
        finally
        {
            ImGui.PopID();
        }

        return new SelectionListResult(clickedNodeId, clickedChildId);
    }
}
