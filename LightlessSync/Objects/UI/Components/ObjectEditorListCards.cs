using Dalamud.Bindings.ImGui;
using System.Numerics;

namespace LightlessSync.Objects.UI;

internal sealed partial class ObjectEditorWindow
{
    private static bool DrawObjectListEntryCard(
        string id,
        string title,
        string detail,
        string badgeText,
        string? badgeTooltip,
        bool selected,
        Vector4 accent,
        float height)
    {
        var startPos = ImGui.GetCursorPos();
        var insetX = Scaled(4f);
        var width = Positive(ImGui.GetContentRegionAvail().X - (insetX * 2f));

        ImGui.SetCursorPosX(startPos.X + insetX);
        var clicked = ImGui.Selectable(
            $"##{id}",
            selected,
            ImGuiSelectableFlags.None,
            new Vector2(width, height));

        var endPos = ImGui.GetCursorPos();
        ImGui.SetCursorPos(new Vector2(startPos.X, endPos.Y));

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        var fill = selected
            ? accent with { W = 0.17f }
            : ObjectEditorColors.ButtonDefault with { W = 0.22f };
        var border = selected
            ? accent with { W = 0.85f }
            : ObjectEditorColors.Border with { W = 0.38f };
        var text = ObjectEditorColors.Text;
        var rounding = Scaled(8f);
        var padX = Scaled(10f);
        var padY = Scaled(8f);

        drawList.AddRectFilled(min, max, ImGui.GetColorU32(fill), rounding, ImDrawFlags.RoundCornersRight);
        drawList.AddRect(min, max, ImGui.GetColorU32(border), rounding, ImDrawFlags.RoundCornersRight);
        drawList.AddRectFilled(
            min,
            new Vector2(min.X + Scaled(3f), max.Y),
            ImGui.GetColorU32(accent with { W = selected ? 0.95f : 0.55f }),
            0f);

        var badgePaddingX = Scaled(7f);
        var badgePaddingY = Scaled(3f);
        var badgeTextSize = ImGui.CalcTextSize(badgeText);
        var badgeMin = new Vector2(max.X - badgeTextSize.X - (badgePaddingX * 2f) - padX, min.Y + padY);
        var badgeMax = new Vector2(max.X - padX, badgeMin.Y + badgeTextSize.Y + (badgePaddingY * 2f));
        drawList.AddRectFilled(badgeMin, badgeMax, ImGui.GetColorU32(accent with { W = selected ? 0.36f : 0.22f }), 999f);
        drawList.AddText(new Vector2(badgeMin.X + badgePaddingX, badgeMin.Y + badgePaddingY), ImGui.GetColorU32(text), badgeText);

        if (!string.IsNullOrWhiteSpace(badgeTooltip) && ImGui.IsMouseHoveringRect(badgeMin, badgeMax))
        {
            ImGui.SetTooltip(badgeTooltip);
        }

        var textWidth = MathF.Max(ResolveMinimumCardTextWidth(), badgeMin.X - min.X - (padX * 2f));
        drawList.AddText(new Vector2(min.X + padX, min.Y + padY), ImGui.GetColorU32(text), ClipTextToWidth(title, textWidth));

        var metaY = min.Y + padY + ImGui.GetTextLineHeight() + Scaled(4f);
        drawList.AddText(
            new Vector2(min.X + padX, metaY),
            ImGui.GetColorU32(ObjectEditorColors.TextDisabled with { W = 0.88f }),
            ClipTextToWidth(detail, textWidth));

        return clicked;
    }
}
