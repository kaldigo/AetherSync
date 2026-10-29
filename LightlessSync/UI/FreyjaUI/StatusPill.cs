using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal readonly record struct StatusPillStyle
{
    public StatusPillStyle()
    {
    }

    public float Height { get; init; } = 24f;
    public float PaddingX { get; init; } = 10f;
    public float DotRadius { get; init; } = 3f;
    public float DotGap { get; init; } = 8f;
    public float IconGap { get; init; } = 8f;
    public float Rounding { get; init; } = 999f;
    public float BorderAlpha { get; init; } = 0.34f;
    public float FillAlpha { get; init; } = 0.11f;
    public float HoverFillAlpha { get; init; } = 0.17f;
}

internal static class StatusPill
{
    public static Vector2 CalcSize(string label, FontAwesomeIcon icon = FontAwesomeIcon.None, StatusPillStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var height = style.Height * scale;
        var width = (style.PaddingX * 2f) * scale + ImGui.CalcTextSize(label).X;

        if (icon != FontAwesomeIcon.None)
        {
            using var iconFont = ImRaii.PushFont(UiBuilder.IconFont);
            width += ImGui.CalcTextSize(icon.ToIconString()).X + (style.IconGap * scale);
        }
        else
        {
            width += ((style.DotRadius * 2f) + style.DotGap) * scale;
        }

        return new Vector2(width, height);
    }

    public static bool Draw(
        string id,
        string label,
        Vector4 accentColor,
        string? tooltip = null,
        FontAwesomeIcon icon = FontAwesomeIcon.None,
        bool active = true,
        bool interactive = false,
        StatusPillStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var size = CalcSize(label, icon, style);
        var clicked = false;

        if (interactive)
        {
            clicked = ImGui.InvisibleButton(id, size);
        }
        else
        {
            ImGui.Dummy(size);
        }

        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        var borderColor = active
            ? accentColor with { W = hovered ? 0.56f : style.BorderAlpha }
            : new Vector4(0.50f, 0.50f, 0.54f, hovered ? 0.40f : 0.24f);
        var fillColor = active
            ? accentColor with { W = hovered ? style.HoverFillAlpha : style.FillAlpha }
            : new Vector4(0.24f, 0.24f, 0.26f, hovered ? 0.16f : 0.10f);
        var textColor = active
            ? ImGuiColors.DalamudWhite with { W = hovered ? 0.98f : 0.92f }
            : new Vector4(0.66f, 0.66f, 0.70f, 0.92f);
        var rounding = style.Rounding * scale;

        drawList.AddRectFilled(min, max, ImGui.GetColorU32(fillColor), rounding);
        drawList.AddRect(min, max, ImGui.GetColorU32(borderColor), rounding, ImDrawFlags.None, 1f * scale);

        var cursor = new Vector2(min.X + (style.PaddingX * scale), min.Y + ((size.Y - ImGui.GetTextLineHeight()) * 0.5f));
        if (icon != FontAwesomeIcon.None)
        {
            using var iconFont = ImRaii.PushFont(UiBuilder.IconFont);
            var iconText = icon.ToIconString();
            var iconSize = ImGui.CalcTextSize(iconText);
            var iconPos = new Vector2(cursor.X, min.Y + ((size.Y - iconSize.Y) * 0.5f));
            drawList.AddText(UiBuilder.IconFont, ImGui.GetFontSize(), iconPos, ImGui.GetColorU32(accentColor with { W = active ? 0.92f : 0.52f }), iconText);
            cursor.X = iconPos.X + iconSize.X + (style.IconGap * scale);
        }
        else
        {
            var dotRadius = style.DotRadius * scale;
            var dotCenter = new Vector2(
                min.X + (style.PaddingX * scale) + dotRadius,
                min.Y + (size.Y * 0.5f));
            drawList.AddCircleFilled(dotCenter, dotRadius, ImGui.GetColorU32(accentColor with { W = active ? 0.98f : 0.42f }), 8);
            cursor.X = dotCenter.X + dotRadius + (style.DotGap * scale);
        }

        drawList.AddText(cursor, ImGui.GetColorU32(textColor), label);

        if (hovered && !string.IsNullOrEmpty(tooltip))
        {
            UiSharedService.DrawLightlessTooltipText(tooltip);
        }

        return clicked;
    }

    private static StatusPillStyle ResolveStyle(StatusPillStyle? styleOverride)
        => styleOverride ?? new StatusPillStyle();
}
