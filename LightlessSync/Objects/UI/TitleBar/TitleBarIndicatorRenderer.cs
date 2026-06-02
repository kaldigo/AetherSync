using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using LightlessSync.UI;
using System.Numerics;

namespace LightlessSync.Objects.UI.TitleBar;

internal static class TitleBarIndicatorRenderer
{
    private const float HorizontalPadding = 7f;
    private const float VerticalPadding = 2f;
    private const float IndicatorSpacing = 8f;
    private const float IconSlotSize = 16f;
    private const float IconGap = 6f;
    private const float ButtonGap = 10f;
    private const float TitleGap = 6f;
    private const float Rounding = 5f;
    private const float BorderOpacity = 0.52f;
    private const float TextOpacity = 0.94f;

    public static void Draw(
        ImDrawListPtr drawList,
        Vector2 windowPos,
        Vector2 windowSize,
        string windowTitle,
        ImGuiWindowFlags windowFlags,
        bool showCloseButton,
        bool allowPinning,
        bool allowClickthrough,
        IReadOnlyList<TitleBarButton>? titleBarButtons,
        IReadOnlyList<TitleBarIndicator> indicators)
    {
        if (indicators.Count == 0 || !HasTitleBar(windowFlags))
        {
            return;
        }

        ImGuiStylePtr style = ImGui.GetStyle();
        float scale = ImGuiHelpers.GlobalScale;
        float titleBarHeight = ImGui.GetFrameHeight();
        float leftEdge = ResolveLeftEdge(windowPos, windowTitle, style, scale);
        float rightEdge = ResolveRightEdge(windowPos, windowSize, windowFlags, showCloseButton, allowPinning, allowClickthrough, titleBarButtons, style, scale);
        bool preferCompactLabel = IsCollapsed(windowSize, titleBarHeight, style, scale);
        if (rightEdge <= leftEdge)
        {
            return;
        }

        float cursorRight = rightEdge;
        for (int index = indicators.Count - 1; index >= 0; --index)
        {
            TitleBarIndicator indicator = indicators[index];
            if (!TryResolveLabel(
                    indicator,
                    cursorRight - leftEdge,
                    scale,
                    preferCompactLabel,
                    out string label,
                    out Vector2 textSize,
                    out Vector2 indicatorSize))
            {
                continue;
            }

            Vector2 indicatorMin = new(cursorRight - indicatorSize.X, windowPos.Y + ((titleBarHeight - indicatorSize.Y) * 0.5f));
            Vector2 indicatorMax = indicatorMin + indicatorSize;
            if (indicatorMin.X < leftEdge)
            {
                continue;
            }

            DrawIndicator(drawList, indicator, label, textSize, indicatorMin, indicatorMax, scale);
            DrawTooltip(indicator, indicatorMin, indicatorMax);
            cursorRight = indicatorMin.X - (IndicatorSpacing * scale);
        }
    }

    private static float ResolveLeftEdge(Vector2 windowPos, string windowTitle, ImGuiStylePtr style, float scale)
    {
        string title = StripId(windowTitle);
        Vector2 titleSize = ImGui.CalcTextSize(title);
        return windowPos.X + style.FramePadding.X + titleSize.X + style.ItemInnerSpacing.X + (TitleGap * scale);
    }

    private static float ResolveRightEdge(
        Vector2 windowPos,
        Vector2 windowSize,
        ImGuiWindowFlags windowFlags,
        bool showCloseButton,
        bool allowPinning,
        bool allowClickthrough,
        IReadOnlyList<TitleBarButton>? titleBarButtons,
        ImGuiStylePtr style,
        float scale)
    {
        int buttonCount = CountTitleBarButtons(windowFlags, showCloseButton, allowPinning, allowClickthrough, titleBarButtons, style);
        float buttonWidth = ImGui.GetFrameHeight();
        float buttonSpacing = style.ItemInnerSpacing.X;
        float buttonArea = buttonCount > 0
            ? (buttonWidth * buttonCount) + (buttonSpacing * (buttonCount - 1))
            : 0f;
        float buttonGap = buttonCount > 0
            ? ButtonGap * scale
            : 0f;
        return windowPos.X + windowSize.X - style.FramePadding.X - buttonArea - buttonGap;
    }

    private static int CountTitleBarButtons(
        ImGuiWindowFlags windowFlags,
        bool showCloseButton,
        bool allowPinning,
        bool allowClickthrough,
        IReadOnlyList<TitleBarButton>? titleBarButtons,
        ImGuiStylePtr style)
    {
        int count = 0;
        if (!windowFlags.HasFlag(ImGuiWindowFlags.NoCollapse) && style.WindowMenuButtonPosition == ImGuiDir.Right)
        {
            count++;
        }

        if (showCloseButton)
        {
            count++;
        }

        if (allowPinning || allowClickthrough)
        {
            count++;
        }

        count += titleBarButtons?.Count ?? 0;
        return count;
    }

    private static bool HasTitleBar(ImGuiWindowFlags windowFlags)
        => !windowFlags.HasFlag(ImGuiWindowFlags.NoDecoration)
           && !windowFlags.HasFlag(ImGuiWindowFlags.NoTitleBar);

    private static bool IsCollapsed(Vector2 windowSize, float titleBarHeight, ImGuiStylePtr style, float scale)
        => windowSize.Y <= titleBarHeight + (style.WindowBorderSize * 2f) + (2f * scale);

    private static bool TryResolveLabel(
        TitleBarIndicator indicator,
        float availableWidth,
        float scale,
        bool preferCompactLabel,
        out string label,
        out Vector2 textSize,
        out Vector2 indicatorSize)
    {
        string? primary = preferCompactLabel ? indicator.CompactLabel : indicator.Label;
        string? secondary = preferCompactLabel ? indicator.Label : indicator.CompactLabel;
        return TryResolveLabel(primary, availableWidth, scale, out label, out textSize, out indicatorSize)
               || (!string.Equals(primary, secondary, StringComparison.Ordinal)
                   && TryResolveLabel(secondary, availableWidth, scale, out label, out textSize, out indicatorSize));
    }

    private static bool TryResolveLabel(
        string? candidate,
        float availableWidth,
        float scale,
        out string label,
        out Vector2 textSize,
        out Vector2 indicatorSize)
    {
        label = candidate ?? string.Empty;
        if (string.IsNullOrEmpty(label))
        {
            textSize = default;
            indicatorSize = default;
            return false;
        }

        float iconSlotSize = IconSlotSize * scale;
        textSize = ImGui.CalcTextSize(label);
        indicatorSize = new Vector2(
            iconSlotSize + (IconGap * scale) + textSize.X + (HorizontalPadding * 2f * scale),
            MathF.Max(iconSlotSize, textSize.Y) + (VerticalPadding * 2f * scale));
        return indicatorSize.X <= availableWidth;
    }

    private static void DrawIndicator(
        ImDrawListPtr drawList,
        TitleBarIndicator indicator,
        string label,
        Vector2 textSize,
        Vector2 indicatorMin,
        Vector2 indicatorMax,
        float scale)
    {
        Vector4 border = EditorColors.WithAlpha(indicator.Accent, BorderOpacity);
        Vector4 textColor = EditorColors.Color(1f, 1f, 1f, TextOpacity);
        string icon = indicator.Icon.ToIconString();
        (Vector2 iconSize, float iconFontSize) = MeasureIcon(icon);
        float iconSlotSize = IconSlotSize * scale;
        Vector2 iconMin = new(
            indicatorMin.X + (HorizontalPadding * scale),
            indicatorMin.Y + ((indicatorMax.Y - indicatorMin.Y - iconSlotSize) * 0.5f));
        Vector2 iconMax = iconMin + new Vector2(iconSlotSize);
        Vector2 iconPosition = iconMin + ((new Vector2(iconSlotSize) - iconSize) * 0.5f);
        Vector2 textPosition = new(
            iconMax.X + (IconGap * scale),
            indicatorMin.Y + ((indicatorMax.Y - indicatorMin.Y - textSize.Y) * 0.5f));

        drawList.AddRect(indicatorMin, indicatorMax, ImGui.GetColorU32(border), Rounding * scale);
        drawList.AddText(UiBuilder.IconFont, iconFontSize, iconPosition, ImGui.GetColorU32(indicator.Accent), icon);
        drawList.AddText(textPosition, ImGui.GetColorU32(textColor), label);
    }

    private static (Vector2 Size, float FontSize) MeasureIcon(string icon)
    {
        using var iconFont = ImRaii.PushFont(UiBuilder.IconFont);
        return (ImGui.CalcTextSize(icon), ImGui.GetFontSize());
    }

    private static void DrawTooltip(TitleBarIndicator indicator, Vector2 indicatorMin, Vector2 indicatorMax)
    {
        if (!ImGui.IsMouseHoveringRect(indicatorMin, indicatorMax) || string.IsNullOrWhiteSpace(indicator.Tooltip))
        {
            return;
        }

        UiSharedService.DrawLightlessTooltipText(indicator.Tooltip);
    }

    private static string StripId(string title)
    {
        int splitIndex = title.IndexOf("###", StringComparison.Ordinal);
        return splitIndex >= 0
            ? title[..splitIndex]
            : title;
    }
}
