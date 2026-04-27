using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal readonly record struct ActionButtonStyle
{
    public ActionButtonStyle()
    {
    }

    public float Height { get; init; } = 30f;
    public float PaddingX { get; init; } = 11f;
    public float ContentGap { get; init; } = 9f;
    public float IconBoxSize { get; init; } = 16f;
    public float Rounding { get; init; } = 6f;
    public float BorderAlpha { get; init; } = 0.32f;
    public float FillAlpha { get; init; } = 0.06f;
    public float HoverFillAlpha { get; init; } = 0.11f;
    public float ActiveFillAlpha { get; init; } = 0.16f;
    public float TextAlpha { get; init; } = 0.95f;
    public float TextHoverAlpha { get; init; } = 0.99f;
}

internal static class ActionButton
{
    public static float CalcWidth(
        FontAwesomeIcon icon,
        string label,
        ActionButtonStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var height = MathF.Max(style.Height * scale, ImGui.GetFrameHeight());
        var paddingX = style.PaddingX * scale;
        var contentGap = string.IsNullOrEmpty(label) ? 0f : style.ContentGap * scale;
        var iconBoxSize = MathF.Max(style.IconBoxSize * scale, height - (8f * scale));
        var textSize = ImGui.CalcTextSize(label);
        var contentWidth = iconBoxSize + (string.IsNullOrEmpty(label) ? 0f : contentGap + textSize.X);
        return contentWidth + (paddingX * 2f);
    }

    public static bool Draw(
        string id,
        FontAwesomeIcon icon,
        string label,
        Vector4 accentColor,
        float? width = null,
        bool center = false,
        ActionButtonStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var height = MathF.Max(style.Height * scale, ImGui.GetFrameHeight());
        var paddingX = style.PaddingX * scale;
        var contentGap = string.IsNullOrEmpty(label) ? 0f : style.ContentGap * scale;
        var iconBoxSize = MathF.Max(style.IconBoxSize * scale, height - (8f * scale));
        var iconText = icon.ToIconString();

        Vector2 iconSize;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            iconSize = ImGui.CalcTextSize(iconText);
        }

        var textSize = ImGui.CalcTextSize(label);
        var contentWidth = iconBoxSize + (string.IsNullOrEmpty(label) ? 0f : contentGap + textSize.X);
        var buttonWidth = width ?? CalcWidth(icon, label, style);
        var size = new Vector2(buttonWidth, height);
        var pressed = ImGui.InvisibleButton(id, size);
        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        var active = ImGui.IsItemActive();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        var rounding = style.Rounding * scale;
        var baseFill = Vector4.Lerp(new Vector4(0.08f, 0.08f, 0.11f, 0.98f), UIColors.Get("HeaderGradientTop"), 0.55f);
        var borderColor = accentColor with { W = hovered ? 0.52f : style.BorderAlpha };
        var accentFill = accentColor with
        {
            W = active
                ? style.ActiveFillAlpha
                : hovered
                    ? style.HoverFillAlpha
                    : style.FillAlpha
        };

        drawList.AddRectFilled(min, max, ImGui.GetColorU32(baseFill), rounding);
        drawList.AddRectFilled(min, max, ImGui.GetColorU32(accentFill), rounding);
        drawList.AddRect(min, max, ImGui.GetColorU32(borderColor), rounding, ImDrawFlags.None, 1f * scale);

        var contentStartX = center
            ? min.X + ((buttonWidth - contentWidth) * 0.5f)
            : min.X + paddingX;
        var iconMin = new Vector2(contentStartX, min.Y + ((height - iconBoxSize) * 0.5f));
        var iconColor = accentColor with { W = hovered ? 0.98f : 0.88f };

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            var iconPos = new Vector2(
                iconMin.X + ((iconBoxSize - iconSize.X) * 0.5f),
                iconMin.Y + ((iconBoxSize - iconSize.Y) * 0.5f));
            drawList.AddText(UiBuilder.IconFont, ImGui.GetFontSize(), iconPos, ImGui.GetColorU32(iconColor), iconText);
        }

        if (!string.IsNullOrEmpty(label))
        {
            var textPos = new Vector2(
                iconMin.X + iconBoxSize + contentGap,
                min.Y + ((height - textSize.Y) * 0.5f));
            var textColor = ImGuiColors.DalamudWhite with { W = hovered ? style.TextHoverAlpha : style.TextAlpha };
            drawList.AddText(textPos, ImGui.GetColorU32(textColor), label);
        }

        return pressed;
    }

    private static ActionButtonStyle ResolveStyle(ActionButtonStyle? styleOverride)
        => styleOverride ?? new ActionButtonStyle();
}
