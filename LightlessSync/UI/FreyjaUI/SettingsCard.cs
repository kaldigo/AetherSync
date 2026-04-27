using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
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

    public Vector4 BackgroundColor { get; init; } = new(0.09f, 0.09f, 0.12f, 0.97f);
    public Vector4 HeaderBackgroundColor { get; init; } = new(0.16f, 0.12f, 0.22f, 0.98f);
    public Vector4? BorderColor { get; init; }
    public Vector4? HeaderDividerColor { get; init; }
    public float TopPadding { get; init; } = 12f;
    public float BottomPadding { get; init; } = 14f;
    public float HeaderGap { get; init; } = 12f;
    public float TitleInsetX { get; init; } = 14f;
    public float TitleInsetY { get; init; } = 9f;
    public float ContentInsetX { get; init; } = 14f;
    public float NestedContentInsetX { get; init; } = 22f;
    public float Rounding { get; init; } = 8f;
    public float BorderSize { get; init; } = 1f;
    public float BorderAlpha { get; init; } = 0.34f;
    public float HeaderDividerAlpha { get; init; } = 0.20f;
    public float HeaderMinHeight { get; init; } = 34f;
    public float BodyThemeBlend { get; init; } = 0.35f;
    public float HeaderThemeBlend { get; init; } = 0.35f;
}

internal static class SettingsCard
{
    public static float CalcHeaderReserve(string title, SettingsCardStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var textHeight = ImGui.CalcTextSize(title).Y;
        return ((style.TitleInsetY + style.HeaderGap) * scale) + textHeight;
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
        var themedHeaderColor = Vector4.Lerp(style.HeaderBackgroundColor, UIColors.Get("LightlessPurpleDefault"), style.HeaderThemeBlend);
        themedHeaderColor.W = style.HeaderBackgroundColor.W;
        var borderColor = (style.BorderColor ?? UIColors.Get("LightlessPurpleDefault")) with { W = style.BorderAlpha };
        var dividerColor = (style.HeaderDividerColor ?? UIColors.Get("LightlessPurple")) with { W = style.HeaderDividerAlpha };
        var titleColor = ImGuiColors.DalamudWhite with { W = 0.98f };
        var titleFont = ImGui.GetFont();
        var titleFontSize = ImGui.GetFontSize();
        var titleTextSize = ImGui.CalcTextSize(title);
        var headerHeight = MathF.Max(
            style.HeaderMinHeight * scale,
            titleTextSize.Y + ((style.TitleInsetY * 2f) * scale));
        var titlePos = new Vector2(
            min.X + (style.TitleInsetX * scale),
            min.Y + ((headerHeight - titleTextSize.Y) * 0.5f));
        var headerDividerY = min.Y + headerHeight;

        drawList.AddRectFilled(min, max, ImGui.GetColorU32(themedBodyColor), rounding);
        drawList.AddRectFilled(
            min,
            new Vector2(max.X, min.Y + headerHeight),
            ImGui.GetColorU32(themedHeaderColor),
            rounding,
            ImDrawFlags.RoundCornersTop);
        drawList.AddRect(min, max, ImGui.GetColorU32(borderColor), rounding, ImDrawFlags.None, style.BorderSize * scale);
        drawList.AddLine(
            new Vector2(min.X, headerDividerY),
            new Vector2(max.X, headerDividerY),
            ImGui.GetColorU32(dividerColor),
            1f * scale);

        drawList.AddText(
            titleFont,
            titleFontSize,
            titlePos,
            ImGui.GetColorU32(titleColor),
            title);
        drawList.AddText(
            titleFont,
            titleFontSize,
            titlePos,
            ImGui.GetColorU32(titleColor with { W = 0.68f }),
            title);
    }

    private static SettingsCardStyle ResolveStyle(SettingsCardStyle? styleOverride)
        => styleOverride ?? new SettingsCardStyle();
}
