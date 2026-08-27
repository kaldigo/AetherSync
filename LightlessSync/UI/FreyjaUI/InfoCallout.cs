using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal readonly record struct InfoCalloutStyle
{
    public static InfoCalloutStyle InsideCard { get; } = new()
    {
        TopSpacing = 0f,
        BottomSpacing = 0f,
        PaddingX = 14f,
        PaddingY = 12f,
    };

    public InfoCalloutStyle()
    {
    }

    public Vector4 BackgroundColor { get; init; } = new(0.13f, 0.13f, 0.15f, 0.48f);
    public Vector4 TextColor { get; init; } = new(0.78f, 0.78f, 0.83f, 0.96f);
    public float TopSpacing { get; init; } = 3f;
    public float BottomSpacing { get; init; } = 6f;
    public float PaddingX { get; init; } = 12f;
    public float PaddingY { get; init; } = 9f;
    public float Rounding { get; init; } = 5f;
    public float BorderSize { get; init; } = 1f;
    public float AccentWidth { get; init; } = 2f;
    public float AccentInsetY { get; init; } = 0f;
    public float AccentOffsetX { get; init; } = 1f;
    public float SectionGap { get; init; } = 7f;
    public float BorderAlpha { get; init; } = 0f;
    public float AccentAlpha { get; init; } = 0.54f;
}

internal static class InfoCallout
{
    public static (Vector2 Min, Vector2 Max) Draw(
        IReadOnlyList<string> sections,
        Vector4 accentColor,
        float? widthOverride = null,
        InfoCalloutStyle? styleOverride = null)
    {
        var style = styleOverride ?? new InfoCalloutStyle();
        var scale = ImGuiHelpers.GlobalScale;
        var availableWidth = MathF.Max(1f, widthOverride ?? ImGui.GetContentRegionAvail().X);
        var padding = new Vector2(style.PaddingX, style.PaddingY) * scale;
        var wrapWidth = MathF.Max(1f, availableWidth - (padding.X * 2f));
        var contentHeight = CalculateContentHeight(sections, wrapWidth, style.SectionGap * scale);
        if (contentHeight <= 0f)
        {
            return default;
        }

        if (style.TopSpacing > 0f)
        {
            ImGui.Dummy(new Vector2(0f, style.TopSpacing * scale));
        }

        ImGui.Dummy(new Vector2(availableWidth, contentHeight + (padding.Y * 2f)));
        var itemMin = ImGui.GetItemRectMin();
        var itemMax = ImGui.GetItemRectMax();
        var afterItemCursor = ImGui.GetCursorPos();
        var drawList = ImGui.GetWindowDrawList();
        var rounding = style.Rounding * scale;

        drawList.AddRectFilled(itemMin, itemMax, ImGui.GetColorU32(style.BackgroundColor), rounding);
        if (style.BorderAlpha > 0f && style.BorderSize > 0f)
        {
            drawList.AddRect(
                itemMin,
                itemMax,
                ImGui.GetColorU32(accentColor with { W = style.BorderAlpha }),
                rounding,
                ImDrawFlags.None,
                style.BorderSize * scale);
        }

        var railInset = MathF.Min(style.AccentInsetY * scale, MathF.Max(0f, (itemMax.Y - itemMin.Y) * 0.25f));
        var railWidth = style.AccentWidth * scale;
        var railX = itemMin.X + (style.AccentOffsetX * scale);
        var railColor = ImGui.GetColorU32(accentColor with { W = style.AccentAlpha });

        if (railInset <= 0f)
        {
            drawList.PushClipRect(new Vector2(railX, itemMin.Y), new Vector2(railX + railWidth, itemMax.Y), true);
            drawList.AddRectFilled(itemMin, itemMax, railColor, rounding);
            drawList.PopClipRect();
        }
        else
        {
            drawList.AddRectFilled(
                new Vector2(railX, itemMin.Y + railInset),
                new Vector2(railX + railWidth, itemMax.Y - railInset),
                railColor,
                railWidth);
        }

        var textPosition = itemMin + padding;
        ImGui.SetCursorScreenPos(textPosition);
        using (ImRaii.PushColor(ImGuiCol.Text, style.TextColor))
        {
            DrawSections(sections, textPosition.X, wrapWidth, style.SectionGap * scale);
        }

        ImGui.SetCursorPos(afterItemCursor);
        if (style.BottomSpacing > 0f)
        {
            ImGui.Dummy(new Vector2(0f, style.BottomSpacing * scale));
        }

        return (itemMin, itemMax);
    }

    private static float CalculateContentHeight(IReadOnlyList<string> sections, float wrapWidth, float sectionGap)
    {
        var height = 0f;
        var hasText = false;
        foreach (var section in sections)
        {
            if (string.IsNullOrWhiteSpace(section))
            {
                continue;
            }

            if (hasText)
            {
                height += sectionGap;
            }

            height += ImGui.CalcTextSize(section, false, wrapWidth).Y;
            hasText = true;
        }

        return height;
    }

    private static void DrawSections(IReadOnlyList<string> sections, float startX, float wrapWidth, float sectionGap)
    {
        var hasText = false;
        foreach (var section in sections)
        {
            if (string.IsNullOrWhiteSpace(section))
            {
                continue;
            }

            if (hasText)
            {
                ImGui.SetCursorScreenPos(new Vector2(startX, ImGui.GetCursorScreenPos().Y + sectionGap));
            }

            ImGui.SetCursorScreenPos(new Vector2(startX, ImGui.GetCursorScreenPos().Y));
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + wrapWidth);
            ImGui.TextUnformatted(section);
            ImGui.PopTextWrapPos();
            hasText = true;
        }
    }
}
