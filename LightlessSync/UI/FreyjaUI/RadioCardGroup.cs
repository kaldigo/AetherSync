using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal readonly record struct RadioCardOption(
    string Label,
    string Description,
    Vector4 AccentColor);

internal readonly record struct RadioCardGroupStyle
{
    public RadioCardGroupStyle()
    {
    }

    public float CardPaddingX { get; init; } = 14f;
    public float CardPaddingY { get; init; } = 10f;
    public float CardGap { get; init; } = 6f;
    public float CardRounding { get; init; } = 8f;
    public float RadioDotRadius { get; init; } = 6f;
    public float RadioDotGap { get; init; } = 10f;
    public float LabelDescGap { get; init; } = 2f;
    public float BorderAlpha { get; init; } = 0.30f;
    public float HoverBorderAlpha { get; init; } = 0.52f;
    public float SelectedTintAlpha { get; init; } = 0.08f;
    public float UnselectedDimAlpha { get; init; } = 0.7f;
}

internal static class RadioCardGroup
{
    /// <summary>
    /// Draws a vertical stack of radio-style selectable cards.
    /// Returns the newly selected index if changed, otherwise -1.
    /// </summary>
    public static int Draw(
        string id,
        ReadOnlySpan<RadioCardOption> options,
        int selectedIndex,
        float width,
        RadioCardGroupStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var alpha = ImGui.GetStyle().Alpha;
        var drawList = ImGui.GetWindowDrawList();
        var result = -1;
        var startX = ImGui.GetCursorPosX();

        ImGui.PushID(id);

        for (var i = 0; i < options.Length; i++)
        {
            if (i > 0)
                ImGui.Dummy(new Vector2(0f, style.CardGap * scale));

            ImGui.SetCursorPosX(startX);
            var option = options[i];
            var isSelected = i == selectedIndex;

            var paddingX = style.CardPaddingX * scale;
            var paddingY = style.CardPaddingY * scale;
            var dotRadius = style.RadioDotRadius * scale;
            var dotDiameter = dotRadius * 2f;
            var dotGap = style.RadioDotGap * scale;
            var labelDescGap = style.LabelDescGap * scale;
            var rounding = style.CardRounding * scale;
            var textStartX = dotDiameter + dotGap;
            var textAvailWidth = MathF.Max(1f, width - (paddingX * 2f) - textStartX);

            var labelSize = ImGui.CalcTextSize(option.Label);
            var descSize = ImGui.CalcTextSize(option.Description, false, textAvailWidth);
            var cardHeight = (paddingY * 2f) + labelSize.Y + labelDescGap + descSize.Y;

            // Full card area is clickable
            if (ImGui.InvisibleButton($"##card{i}", new Vector2(width, cardHeight)))
            {
                if (!isSelected)
                    result = i;
            }

            var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            var afterCardCursor = ImGui.GetCursorPos();
            var textAlpha = isSelected ? 1f : style.UnselectedDimAlpha;

            // Neutral background, then accent tint layer for selected
            var baseBg = new Vector4(0.09f, 0.09f, 0.12f, 0.97f);
            drawList.AddRectFilled(min, max, ImGui.GetColorU32(ApplyAlpha(baseBg, alpha)), rounding);

            if (isSelected)
            {
                var tint = option.AccentColor with { W = style.SelectedTintAlpha };
                drawList.AddRectFilled(min, max, ImGui.GetColorU32(ApplyAlpha(tint, alpha)), rounding);
            }
            else if (hovered)
            {
                var hoverTint = new Vector4(1f, 1f, 1f, 0.03f);
                drawList.AddRectFilled(min, max, ImGui.GetColorU32(ApplyAlpha(hoverTint, alpha)), rounding);
            }

            // Accent border for selected, neutral for unselected, brighter on hover
            var borderColor = isSelected
                ? option.AccentColor with { W = hovered ? style.HoverBorderAlpha : style.BorderAlpha }
                : new Vector4(0.5f, 0.5f, 0.5f, hovered ? style.BorderAlpha : style.BorderAlpha * 0.5f);
            drawList.AddRect(min, max, ImGui.GetColorU32(ApplyAlpha(borderColor, alpha)),
                rounding, ImDrawFlags.None, 1f * scale);

            // Filled radio dot for selected, hollow for unselected
            var dotCenter = new Vector2(
                min.X + paddingX + dotRadius,
                min.Y + paddingY + (labelSize.Y * 0.5f));
            if (isSelected)
            {
                drawList.AddCircleFilled(dotCenter, dotRadius,
                    ImGui.GetColorU32(ApplyAlpha(option.AccentColor with { W = 0.9f }, alpha)));
            }
            else
            {
                drawList.AddCircle(dotCenter, dotRadius,
                    ImGui.GetColorU32(ApplyAlpha(new Vector4(0.5f, 0.5f, 0.5f, 0.6f * textAlpha), alpha)),
                    0, 1.5f * scale);
            }

            // Label
            var labelPos = new Vector2(min.X + paddingX + textStartX, min.Y + paddingY);
            var labelColor = ImGuiColors.DalamudWhite with { W = 0.95f * textAlpha };
            drawList.AddText(labelPos, ImGui.GetColorU32(ApplyAlpha(labelColor, alpha)), option.Label);

            // Description is wrapped text using SetCursorScreenPos + PushTextWrapPos
            var descPos = new Vector2(min.X + paddingX + textStartX, labelPos.Y + labelSize.Y + labelDescGap);
            var descColor = new Vector4(0.7f, 0.7f, 0.7f, 0.9f * textAlpha);
            ImGui.SetCursorScreenPos(descPos);
            using (ImRaii.PushColor(ImGuiCol.Text, ApplyAlpha(descColor, alpha)))
            {
                ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + textAvailWidth);
                ImGui.TextUnformatted(option.Description);
                ImGui.PopTextWrapPos();
            }

            // Restore cursor to after the InvisibleButton
            ImGui.SetCursorPos(afterCardCursor);
        }

        ImGui.PopID();
        return result;
    }

    private static RadioCardGroupStyle ResolveStyle(RadioCardGroupStyle? styleOverride)
        => styleOverride ?? new RadioCardGroupStyle();

    private static Vector4 ApplyAlpha(Vector4 color, float alpha)
        => new(color.X, color.Y, color.Z, color.W * alpha);
}
