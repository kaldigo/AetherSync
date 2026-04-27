using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal readonly record struct InfoCalloutStyle
{
    public InfoCalloutStyle()
    {
    }

    public Vector4 BackgroundColor { get; init; } = new(0.11f, 0.10f, 0.13f, 0.96f);
    public Vector4 TextColor { get; init; } = new(0.88f, 0.88f, 0.92f, 0.96f);
    public float TopSpacing { get; init; } = 3f;
    public float BottomSpacing { get; init; } = 6f;
    public float PaddingX { get; init; } = 12f;
    public float PaddingY { get; init; } = 10f;
    public float Rounding { get; init; } = 7f;
    public float BorderSize { get; init; } = 1f;
    public float LabelPaddingX { get; init; } = 8f;
    public float LabelPaddingY { get; init; } = 3f;
    public float LabelRounding { get; init; } = 4f;
    public float LabelGap { get; init; } = 10f;
    public float SectionGap { get; init; } = 8f;
    public float BorderAlpha { get; init; } = 0.48f;
    public float BadgeFillAlpha { get; init; } = 0.18f;
    public float BadgeBorderAlpha { get; init; } = 0.52f;
    public float BadgeTextAlpha { get; init; } = 0.96f;
    public float SeparatorAlpha { get; init; } = 0.18f;
}

internal static class InfoCallout
{
    public static (Vector2 Min, Vector2 Max) Draw(
        string label,
        IReadOnlyList<string> sections,
        Vector4 accentColor,
        float? widthOverride = null,
        InfoCalloutStyle? styleOverride = null)
    {
        if (sections.Count == 0)
        {
            return default;
        }

        var style = ResolveStyle(styleOverride);
        var scale = ImGuiHelpers.GlobalScale;
        var anchorPos = ImGui.GetCursorScreenPos();

        var badgeTextSize = ImGui.CalcTextSize(label);
        var badgeSize = new Vector2(
            badgeTextSize.X + ((style.LabelPaddingX * 2f) * scale),
            badgeTextSize.Y + ((style.LabelPaddingY * 2f) * scale));
        var topOverlap = badgeSize.Y * 0.5f;
        var topLead = (style.TopSpacing * scale) + topOverlap;

        if (topLead > 0f)
        {
            ImGui.Dummy(new Vector2(0f, topLead));
            ImGui.SetCursorScreenPos(new Vector2(anchorPos.X, anchorPos.Y + topLead));
        }

        var availableWidth = MathF.Max(1f, widthOverride ?? ImGui.GetContentRegionAvail().X);
        var padding = new Vector2(style.PaddingX, style.PaddingY) * scale;
        var wrapWidth = MathF.Max(1f, availableWidth - (padding.X * 2f));
        var sectionGap = style.SectionGap * scale;
        var textHeight = 0f;

        for (var i = 0; i < sections.Count; i++)
        {
            var sectionText = sections[i];
            if (string.IsNullOrWhiteSpace(sectionText))
            {
                continue;
            }

            textHeight += ImGui.CalcTextSize(sectionText, false, wrapWidth).Y;
            if (i < sections.Count - 1)
            {
                textHeight += sectionGap;
            }
        }

        var textStartY = 0f;
        var height = topOverlap + (style.LabelGap * scale) + textHeight + padding.Y;
        ImGui.Dummy(new Vector2(availableWidth, height));
        var itemMin = ImGui.GetItemRectMin();
        var itemMax = ImGui.GetItemRectMax();
        var afterItemCursor = ImGui.GetCursorPos();
        var drawList = ImGui.GetWindowDrawList();
        var borderColor = accentColor with { W = style.BorderAlpha };
        var badgeFillColor = style.BackgroundColor with { W = 1f };
        var badgeBorderColor = accentColor with { W = style.BadgeBorderAlpha };
        var badgeTextColor = accentColor with { W = style.BadgeTextAlpha };
        var rounding = style.Rounding * scale;

        drawList.AddRectFilled(itemMin, itemMax, ImGui.GetColorU32(style.BackgroundColor), rounding);
        drawList.AddRect(itemMin, itemMax, ImGui.GetColorU32(borderColor), rounding, ImDrawFlags.None, style.BorderSize * scale);

        var badgeMin = itemMin + new Vector2(padding.X, -topOverlap);
        var badgeMax = badgeMin + badgeSize;
        drawList.AddRectFilled(
            badgeMin,
            badgeMax,
            ImGui.GetColorU32(badgeFillColor),
            style.LabelRounding * scale);
        drawList.AddRect(
            badgeMin,
            badgeMax,
            ImGui.GetColorU32(badgeBorderColor),
            style.LabelRounding * scale,
            ImDrawFlags.None,
            1f * scale);

        var badgeTextPos = badgeMin + new Vector2(
            style.LabelPaddingX * scale,
            ((badgeSize.Y - badgeTextSize.Y) * 0.5f));
        drawList.AddText(badgeTextPos, ImGui.GetColorU32(badgeTextColor), label);

        textStartY = itemMin.Y + topOverlap + (style.LabelGap * scale);
        var textStart = new Vector2(
            itemMin.X + padding.X,
            textStartY);
        ImGui.SetCursorScreenPos(textStart);

        using var itemSpacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, Vector2.Zero);
        using (ImRaii.PushColor(ImGuiCol.Text, style.TextColor))
        {
            for (var i = 0; i < sections.Count; i++)
            {
                var sectionText = sections[i];
                if (string.IsNullOrWhiteSpace(sectionText))
                {
                    continue;
                }

                ImGui.SetCursorScreenPos(new Vector2(textStart.X, ImGui.GetCursorScreenPos().Y));
                ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + wrapWidth);
                ImGui.TextUnformatted(sectionText);
                ImGui.PopTextWrapPos();

                if (i < sections.Count - 1)
                {
                    var separatorY = ImGui.GetCursorScreenPos().Y + (sectionGap * 0.5f);
                    drawList.AddLine(
                        new Vector2(itemMin.X + padding.X, separatorY),
                        new Vector2(itemMax.X - padding.X, separatorY),
                        ImGui.GetColorU32(accentColor with { W = style.SeparatorAlpha }),
                        1f * scale);

                    ImGui.SetCursorScreenPos(new Vector2(textStart.X, ImGui.GetCursorScreenPos().Y + sectionGap));
                }
            }
        }

        ImGui.SetCursorPos(afterItemCursor);

        if (style.BottomSpacing > 0f)
        {
            ImGui.Dummy(new Vector2(0f, style.BottomSpacing * scale));
        }

        return (itemMin, itemMax);
    }

    private static InfoCalloutStyle ResolveStyle(InfoCalloutStyle? styleOverride)
        => styleOverride ?? new InfoCalloutStyle();
}
