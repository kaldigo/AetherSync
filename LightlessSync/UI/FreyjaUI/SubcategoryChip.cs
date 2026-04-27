using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal readonly record struct SubcategoryChipStyle
{
    public SubcategoryChipStyle()
    {
    }

    public float PaddingX { get; init; } = 12f;
    public float PaddingY { get; init; } = 6f;
    public float Rounding { get; init; } = 4f;
    public float BorderAlpha { get; init; } = 0.18f;
    public float FillAlpha { get; init; } = 0.96f;
    public float TextAlpha { get; init; } = 0.96f;
}

internal static class SubcategoryChip
{
    public static void Draw(string text, Vector4 accentColor, SubcategoryChipStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var textSize = ImGui.CalcTextSize(text);
        var padding = new Vector2(style.PaddingX, style.PaddingY) * scale;
        var size = textSize + (padding * 2f);
        var min = ImGui.GetCursorScreenPos();

        ImGui.Dummy(size);

        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        var fill = Vector4.Lerp(new Vector4(0.10f, 0.09f, 0.12f, style.FillAlpha), UIColors.Get("HeaderGradientTop"), 0.38f);
        fill.W = style.FillAlpha;
        var border = accentColor with { W = style.BorderAlpha };
        var textColor = accentColor with { W = style.TextAlpha };
        var rounding = style.Rounding * scale;

        drawList.AddRectFilled(min, max, ImGui.GetColorU32(fill), rounding);
        drawList.AddRect(min, max, ImGui.GetColorU32(border), rounding, ImDrawFlags.None, 1f * scale);
        drawList.AddText(min + padding, ImGui.GetColorU32(textColor), text);
    }

    private static SubcategoryChipStyle ResolveStyle(SubcategoryChipStyle? styleOverride)
        => styleOverride ?? new SubcategoryChipStyle();
}
