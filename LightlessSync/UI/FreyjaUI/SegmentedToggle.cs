using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using System;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal readonly record struct SegmentedToggleStyle
{
    public SegmentedToggleStyle()
    {
    }

    public float Width { get; init; } = 72f;
    public float Height { get; init; } = 0f;
    public float OuterPadding { get; init; } = 2f;
    public float LabelGap { get; init; } = 10f;
    public float Rounding { get; init; } = 999f;
}

internal static class SegmentedToggle
{
    public static bool Draw(string label, ref bool value, Vector4 accentColor, SegmentedToggleStyle? styleOverride = null)
    {
        var style = ResolveStyle(styleOverride);
        var settingsCardStyle = new SettingsCardStyle();
        var scale = ImGuiHelpers.GlobalScale;
        var height = style.Height > 0f
            ? style.Height * scale
            : ImGui.GetFrameHeight();
        var size = new Vector2(style.Width * scale, height);
        var (displayText, idText) = SplitLabel(label);
        var useSettingsCard = SettingsCardScope.IsEnabled && !string.IsNullOrEmpty(displayText);

        if (useSettingsCard)
        {
            SettingsCardScope.FlushPendingCardForNextSibling();

            if (ImGui.GetCursorPosX() > ImGui.GetCursorStartPos().X + (2f * scale))
            {
                ImGui.NewLine();
                ImGui.SetCursorPosX(ImGui.GetCursorStartPos().X);
            }

            var contentInsetX = settingsCardStyle.ContentInsetX * scale;
            var localCardContentX = ImGui.GetCursorPosX() + contentInsetX;
            var headerReserve = SettingsCard.CalcHeaderReserve(displayText, settingsCardStyle);
            var cardWidth = ImGui.GetContentRegionAvail().X;
            var cardMin = ImGui.GetCursorScreenPos();
            ImGui.Dummy(new Vector2(0f, headerReserve));
            ImGui.SetCursorPosX(localCardContentX);
            var changedInCard = DrawToggleControl(idText, ref value, size, accentColor, style, scale);

            SettingsCardScope.RegisterPendingCard(
                displayText,
                accentColor,
                cardMin,
                cardWidth,
                ImGui.GetCursorScreenPos().Y);
            return changedInCard;
        }
        var changed = DrawToggleControl(idText, ref value, size, accentColor, style, scale);

        if (!string.IsNullOrEmpty(displayText))
        {
            ImGui.SameLine(0f, style.LabelGap * scale);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(displayText);
        }

        return changed;
    }

    private static SegmentedToggleStyle ResolveStyle(SegmentedToggleStyle? styleOverride)
        => styleOverride ?? new SegmentedToggleStyle();

    private static bool DrawToggleControl(
        string idText,
        ref bool value,
        Vector2 size,
        Vector4 accentColor,
        SegmentedToggleStyle style,
        float scale)
    {
        var alpha = ImGui.GetStyle().Alpha;
        ImGui.PushID(idText);

        var changed = false;
        if (ImGui.InvisibleButton("##segmented-toggle", size))
        {
            value = !value;
            changed = true;
        }

        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        var outerFill = ApplyAlpha(new Vector4(0.08f, 0.08f, 0.10f, hovered ? 0.98f : 0.92f), alpha);
        var borderColor = ApplyAlpha(accentColor, hovered ? 0.54f : 0.34f, alpha);
        var activeFill = ApplyAlpha(new Vector4(0.96f, 0.96f, 0.98f, hovered ? 1.00f : 0.97f), alpha);
        var inactiveTextColor = ApplyAlpha(accentColor, hovered ? 0.82f : 0.66f, alpha);
        var activeTextColor = ApplyAlpha(new Vector4(0.09f, 0.09f, 0.10f, 0.96f), alpha);
        var innerPadding = MathF.Min(style.OuterPadding * scale, MathF.Max(1f, (size.Y * 0.18f)));
        var segmentWidth = (size.X - (innerPadding * 2f)) * 0.5f;
        var segmentMin = new Vector2(
            min.X + innerPadding + (value ? segmentWidth : 0f),
            min.Y + innerPadding);
        var segmentMax = new Vector2(
            segmentMin.X + segmentWidth,
            max.Y - innerPadding);
        var rounding = style.Rounding * scale;

        drawList.AddRectFilled(min, max, ImGui.GetColorU32(outerFill), rounding);
        drawList.AddRect(min, max, ImGui.GetColorU32(borderColor), rounding, ImDrawFlags.None, 1f * scale);
        drawList.AddRectFilled(segmentMin, segmentMax, ImGui.GetColorU32(activeFill), rounding);

        DrawSegmentText(drawList, min, segmentWidth, size.Y, "OFF", !value, activeTextColor, inactiveTextColor);
        DrawSegmentText(drawList, new Vector2(min.X + innerPadding + segmentWidth, min.Y), segmentWidth, size.Y, "ON", value, activeTextColor, inactiveTextColor);

        ImGui.PopID();
        return changed;
    }

    private static void DrawSegmentText(
        ImDrawListPtr drawList,
        Vector2 segmentOrigin,
        float segmentWidth,
        float controlHeight,
        string text,
        bool active,
        Vector4 activeColor,
        Vector4 inactiveColor)
    {
        var textSize = ImGui.CalcTextSize(text);
        var position = new Vector2(
            segmentOrigin.X + ((segmentWidth - textSize.X) * 0.5f),
            segmentOrigin.Y + ((controlHeight - textSize.Y) * 0.5f));
        drawList.AddText(position, ImGui.GetColorU32(active ? activeColor : inactiveColor), text);
    }

    private static (string DisplayText, string IdText) SplitLabel(string label)
    {
        var idSeparatorIndex = label.IndexOf("##", StringComparison.Ordinal);
        if (idSeparatorIndex < 0)
        {
            return (label, label);
        }

        var displayText = label[..idSeparatorIndex];
        var idText = label[(idSeparatorIndex + 2)..];
        if (string.IsNullOrEmpty(idText))
        {
            idText = displayText;
        }

        return (displayText, idText);
    }

    private static Vector4 ApplyAlpha(Vector4 color, float alpha)
        => new(color.X, color.Y, color.Z, color.W * alpha);

    private static Vector4 ApplyAlpha(Vector4 color, float targetAlpha, float alpha)
        => new(color.X, color.Y, color.Z, targetAlpha * alpha);
}
