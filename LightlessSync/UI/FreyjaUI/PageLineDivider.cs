using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal enum PageLineDividerAlignment
{
    Start,
    Center,
}

internal readonly record struct PageLineDividerStyle
{
    public PageLineDividerStyle()
    {
    }

    public float TopPadding { get; init; } = 2f;
    public float BottomPadding { get; init; } = 6f;
    public float TextGap { get; init; } = 10f;
    public float LeadingLineWidth { get; init; } = 52f;
    public float LineThickness { get; init; } = 1.5f;
}

internal static class PageLineDivider
{
    public static float CalcHeight(string text, PageLineDividerStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var normalizedText = NormalizeText(text);
        var textSize = ImGui.CalcTextSize(normalizedText);
        return (style.TopPadding * scale) + textSize.Y + (style.BottomPadding * scale);
    }

    public static void Draw(
        string text,
        Vector4 textColor,
        Vector4 lineColor,
        PageLineDividerAlignment alignment,
        PageLineDividerStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var availableWidth = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        var normalizedText = NormalizeText(text);
        var topPadding = style.TopPadding * scale;
        var bottomPadding = style.BottomPadding * scale;
        var textGap = style.TextGap * scale;
        var leadingLineWidth = style.LeadingLineWidth * scale;
        var lineThickness = style.LineThickness * scale;
        var textSize = ImGui.CalcTextSize(normalizedText);
        var height = topPadding + textSize.Y + bottomPadding;

        ImGui.Dummy(new Vector2(availableWidth, height));

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var textPosY = min.Y + topPadding;
        var lineY = textPosY + (textSize.Y * 0.5f);
        float textPosX;
        float leftLineStartX;
        float leftLineEndX;
        float rightLineStartX;
        float rightLineEndX;

        if (alignment == PageLineDividerAlignment.Start)
        {
            leftLineStartX = min.X;
            leftLineEndX = min.X + leadingLineWidth;
            textPosX = leftLineEndX + textGap;
            rightLineStartX = textPosX + textSize.X + textGap;
            rightLineEndX = max.X;
        }
        else
        {
            textPosX = min.X + ((availableWidth - textSize.X) * 0.5f);
            leftLineStartX = min.X;
            leftLineEndX = textPosX - textGap;
            rightLineStartX = textPosX + textSize.X + textGap;
            rightLineEndX = max.X;
        }

        var drawList = ImGui.GetWindowDrawList();
        if (leftLineEndX > leftLineStartX)
        {
            drawList.AddLine(
                new Vector2(leftLineStartX, lineY),
                new Vector2(leftLineEndX, lineY),
                ImGui.GetColorU32(lineColor),
                lineThickness);
        }

        if (rightLineEndX > rightLineStartX)
        {
            drawList.AddLine(
                new Vector2(rightLineStartX, lineY),
                new Vector2(rightLineEndX, lineY),
                ImGui.GetColorU32(lineColor),
                lineThickness);
        }

        drawList.AddText(new Vector2(textPosX, textPosY), ImGui.GetColorU32(textColor), normalizedText);
    }

    private static string NormalizeText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return text.ToUpperInvariant();
    }

    private static PageLineDividerStyle ResolveStyle(PageLineDividerStyle? styleOverride)
        => styleOverride ?? new PageLineDividerStyle();
}
