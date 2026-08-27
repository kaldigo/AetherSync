using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using System;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal readonly record struct SettingsCardStyle
{
    public SettingsCardStyle()
    {
    }

    public Vector4 BackgroundColor { get; init; } = new(0.09f, 0.09f, 0.105f, 0.97f);
    public Vector4 DescriptionColor { get; init; } = new(0.78f, 0.78f, 0.83f, 0.96f);
    public Vector4? BorderColor { get; init; }
    public float TopPadding { get; init; } = 11f;
    public float BottomPadding { get; init; } = 11f;
    public float HeaderGap { get; init; } = 7f;
    public float ContentInsetX { get; init; } = 16f;
    public float NestedContentInsetX { get; init; } = 22f;
    public float CardGap { get; init; } = 7f;
    public float SectionGap { get; init; } = 7f;
    public float AccentInsetY { get; init; } = 0f;
    public float AccentOffsetX { get; init; } = 2f;
    public float AccentWidth { get; init; } = 3f;
    public float Rounding { get; init; } = 7f;
    public float BorderSize { get; init; } = 1f;
    public float BorderAlpha { get; init; } = 0.42f;
    public float AccentAlpha { get; init; } = 0.88f;
    public float BodyThemeBlend { get; init; } = 0.10f;
    public float HoverBlend { get; init; } = 0.045f;
}

internal static class SettingsCard
{
    public static float CalcHeaderReserve(string title, SettingsCardStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var titleHeight = MathF.Max(ImGui.CalcTextSize(title).Y, ImGui.GetFrameHeight());
        return ((style.TopPadding + style.HeaderGap) * scale) + titleHeight;
    }

    public static void Draw(
        ImDrawListPtr drawList,
        string title,
        Vector4 accentColor,
        Vector2 min,
        Vector2 max,
        SettingsCardStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var rounding = style.Rounding * scale;
        var themedBodyColor = Vector4.Lerp(style.BackgroundColor, UIColors.Get("HeaderGradientTop"), style.BodyThemeBlend);
        themedBodyColor.W = style.BackgroundColor.W;
        if (ImGui.IsMouseHoveringRect(min, max))
        {
            themedBodyColor = Vector4.Lerp(themedBodyColor, accentColor, style.HoverBlend);
            themedBodyColor.W = style.BackgroundColor.W;
        }

        var borderColor = (style.BorderColor ?? new Vector4(0.34f, 0.34f, 0.40f, 1f)) with { W = style.BorderAlpha };
        var railColor = accentColor with { W = style.AccentAlpha };
        var titleColor = ImGuiColors.DalamudWhite with { W = 0.98f };
        var titleTextSize = ImGui.CalcTextSize(title);
        var titleRowHeight = MathF.Max(titleTextSize.Y, ImGui.GetFrameHeight());
        var titlePos = new Vector2(
            min.X + (style.ContentInsetX * scale),
            min.Y + (style.TopPadding * scale) + ((titleRowHeight - titleTextSize.Y) * 0.5f));
        var railInset = MathF.Min(style.AccentInsetY * scale, MathF.Max(0f, (max.Y - min.Y) * 0.25f));
        var railWidth = style.AccentWidth * scale;
        var railX = min.X + (style.AccentOffsetX * scale);

        drawList.AddRectFilled(min, max, ImGui.GetColorU32(themedBodyColor), rounding);
        drawList.AddRect(min, max, ImGui.GetColorU32(borderColor), rounding, ImDrawFlags.None, style.BorderSize * scale);

        if (railInset <= 0f)
        {
            drawList.PushClipRect(new Vector2(railX, min.Y), new Vector2(railX + railWidth, max.Y), true);
            drawList.AddRectFilled(min, max, ImGui.GetColorU32(railColor), rounding);
            drawList.PopClipRect();
        }
        else
        {
            drawList.AddRectFilled(
                new Vector2(railX, min.Y + railInset),
                new Vector2(railX + railWidth, max.Y - railInset),
                ImGui.GetColorU32(railColor),
                railWidth);
        }

        drawList.AddText(titlePos, ImGui.GetColorU32(titleColor), title);
    }

    private static SettingsCardStyle ResolveStyle(SettingsCardStyle? styleOverride)
        => styleOverride ?? new SettingsCardStyle();
}
