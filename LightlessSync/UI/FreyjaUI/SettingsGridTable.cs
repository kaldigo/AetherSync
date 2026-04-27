using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal readonly record struct SettingsGridTableStyle
{
    public SettingsGridTableStyle()
    {
    }

    public float BackdropPaddingSquares { get; init; } = 1f;
    public Vector4 BackdropFill { get; init; } = new(0.16f, 0.12f, 0.10f, 0.92f);
    public float BackdropAccentMix { get; init; } = 0.05f;
    public float BackdropBorderAlpha { get; init; } = 0.28f;
    public float BackdropGridAlpha { get; init; } = 0.16f;
    public Vector4 BaseFill { get; init; } = new(0.11f, 0.10f, 0.13f, 0.96f);
    public float BodyAccentMix { get; init; } = 0.10f;
    public float HeaderAccentMix { get; init; } = 0.20f;
    public float BorderAlpha { get; init; } = 0.50f;
    public float PaddingX { get; init; } = 6f;
    public float PaddingY { get; init; } = 2f;
    public float CellInsetX { get; init; } = 1f;
    public float CellInsetY { get; init; } = 1f;
    public float Rounding { get; init; } = 0f;
    public float BorderThickness { get; init; } = 1f;
    public float GridStep { get; init; } = 8f;
    public float MinBodyHeight { get; init; } = 24f;
    public float MinHeaderHeight { get; init; } = 24f;
}

internal static class SettingsGridTable
{
    public static float GetBackdropPadding(SettingsGridTableStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        return style.GridStep * style.BackdropPaddingSquares * ImGuiHelpers.GlobalScale;
    }

    public static void DrawBackdrop(Vector2 min, float width, float height, Vector4 accentColor, SettingsGridTableStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var padding = GetBackdropPadding(style);
        min -= new Vector2(padding, padding);
        var max = new Vector2(min.X + width + (padding * 2f), min.Y + height + (padding * 2f));
        var fill = Vector4.Lerp(style.BackdropFill, accentColor, style.BackdropAccentMix);
        var border = accentColor with { W = style.BackdropBorderAlpha };
        var grid = accentColor with { W = style.BackdropGridAlpha };
        var drawList = ImGui.GetWindowDrawList();
        var rounding = style.Rounding * scale;
        var lineThickness = MathF.Max(1f * scale, 1f);

        drawList.AddRectFilled(min, max, ImGui.GetColorU32(fill), rounding);

        var step = style.GridStep * scale;
        if (step > 1f)
        {
            drawList.PushClipRect(min, max, true);

            var startX = min.X - (min.X % step);
            var startY = min.Y - (min.Y % step);
            for (var x = startX; x < max.X; x += step)
            {
                drawList.AddLine(new Vector2(x, min.Y), new Vector2(x, max.Y), ImGui.GetColorU32(grid), lineThickness);
            }

            for (var y = startY; y < max.Y; y += step)
            {
                drawList.AddLine(new Vector2(min.X, y), new Vector2(max.X, y), ImGui.GetColorU32(grid), lineThickness);
            }

            drawList.PopClipRect();
        }

        drawList.AddRect(
            min,
            max,
            ImGui.GetColorU32(border),
            rounding,
            ImDrawFlags.None,
            style.BorderThickness * scale);
    }

    public static Vector2 GetPadding(SettingsGridTableStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        return new Vector2(style.PaddingX * scale, style.PaddingY * scale);
    }

    public static Vector2 GetContentStart(Vector2 cellMin, float cellWidth, float cellHeight, float contentHeight, SettingsGridTableStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var (panelMin, panelMax) = GetPanelRect(cellMin, cellWidth, cellHeight, style);
        var padding = GetPadding(style);
        var panelHeight = panelMax.Y - panelMin.Y;
        var contentX = MathF.Round(panelMin.X + padding.X);
        var contentY = MathF.Round(panelMin.Y + MathF.Max(0f, (panelHeight - contentHeight) * 0.5f));
        return new Vector2(contentX, contentY);
    }

    public static float GetInnerWidth(float cellWidth, SettingsGridTableStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var panelWidth = MathF.Max(1f, cellWidth - ((style.CellInsetX * 2f) * scale));
        return MathF.Max(1f, panelWidth - ((style.PaddingX * 2f) * scale));
    }

    public static (Vector2 Min, Vector2 Max) GetCellPanelRect(Vector2 min, float width, float height, SettingsGridTableStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        return GetPanelRect(min, width, height, style);
    }

    public static float CalcCellHeight(float contentHeight, bool header = false, SettingsGridTableStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var minHeight = (header ? style.MinHeaderHeight : style.MinBodyHeight) * scale;
        var paddingY = style.PaddingY * scale * 2f;
        return MathF.Max(minHeight, contentHeight + paddingY);
    }

    public static void DrawCell(Vector2 min, float width, float height, Vector4 accentColor, bool header = false, SettingsGridTableStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var (panelMin, panelMax) = GetPanelRect(min, width, height, style);
        var fill = Vector4.Lerp(style.BaseFill, accentColor, header ? style.HeaderAccentMix : style.BodyAccentMix);
        var border = accentColor with { W = style.BorderAlpha };
        var drawList = ImGui.GetWindowDrawList();
        var rounding = style.Rounding * scale;

        drawList.AddRectFilled(panelMin, panelMax, ImGui.GetColorU32(fill), rounding);

        drawList.AddRect(
            panelMin,
            panelMax,
            ImGui.GetColorU32(border),
            rounding,
            ImDrawFlags.None,
            style.BorderThickness * scale);
    }

    private static SettingsGridTableStyle ResolveStyle(SettingsGridTableStyle? styleOverride)
        => styleOverride ?? new SettingsGridTableStyle();

    private static (Vector2 Min, Vector2 Max) GetPanelRect(Vector2 min, float width, float height, SettingsGridTableStyle style)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var inset = new Vector2(style.CellInsetX * scale, style.CellInsetY * scale);
        var panelMin = min + inset;
        var minimumExtent = MathF.Max(1f * scale, 1f);
        var panelMax = new Vector2(
            MathF.Max(panelMin.X + minimumExtent, min.X + width - inset.X),
            MathF.Max(panelMin.Y + minimumExtent, min.Y + height - inset.Y));
        return (panelMin, panelMax);
    }
}
