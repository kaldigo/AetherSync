using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal readonly record struct ToggleSwitchStyle
{
    public ToggleSwitchStyle()
    {
    }

    public float Width { get; init; } = 68f;
    public float Height { get; init; } = 0f;
    public float TrackWidth { get; init; } = 34f;
    public float TrackHeight { get; init; } = 18f;
    public float KnobPadding { get; init; } = 3f;
    public float StateGap { get; init; } = 7f;
    public float LabelGap { get; init; } = 10f;
    public float ControlRounding { get; init; } = 999f;
}

internal static class ToggleSwitchControl
{
    public static Vector2 CalcSize(ToggleSwitchStyle? styleOverride = null)
    {
        var style = styleOverride ?? new ToggleSwitchStyle();
        var scale = ImGuiHelpers.GlobalScale;
        var height = style.Height > 0f ? style.Height * scale : ImGui.GetFrameHeight();
        return new Vector2(style.Width * scale, height);
    }

    public static bool Draw(string label, ref bool value, Vector4 accentColor, ToggleSwitchStyle? styleOverride = null)
    {
        var style = styleOverride ?? new ToggleSwitchStyle();
        var cardStyle = new SettingsCardStyle();
        var scale = ImGuiHelpers.GlobalScale;
        var size = CalcSize(style);
        var (displayText, idText) = SplitLabel(label);

        if (SettingsCardScope.IsEnabled && !string.IsNullOrEmpty(displayText))
        {
            SettingsCardScope.FlushPendingCardForNextSibling();
            AlignToRowStart(scale);

            var cardMin = ImGui.GetCursorScreenPos();
            var cardWidth = ImGui.GetContentRegionAvail().X;
            var headerReserve = SettingsCard.CalcHeaderReserve(displayText, cardStyle);
            var controlPosition = new Vector2(
                cardMin.X + cardWidth - (cardStyle.ContentInsetX * scale) - size.X,
                cardMin.Y + (cardStyle.TopPadding * scale));

            ImGui.SetCursorScreenPos(controlPosition);
            var changed = DrawControl(idText, ref value, size, accentColor, style, scale);

            var descriptionPosition = new Vector2(
                cardMin.X + (cardStyle.ContentInsetX * scale),
                cardMin.Y + headerReserve);
            ImGui.SetCursorScreenPos(descriptionPosition);
            SettingsCardScope.RegisterPendingCard(displayText, accentColor, cardMin, cardWidth, descriptionPosition.Y);
            return changed;
        }

        var changedInline = DrawControl(idText, ref value, size, accentColor, style, scale);
        if (!string.IsNullOrEmpty(displayText))
        {
            ImGui.SameLine(0f, style.LabelGap * scale);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(displayText);
        }

        return changedInline;
    }

    private static void AlignToRowStart(float scale)
    {
        if (ImGui.GetCursorPosX() <= ImGui.GetCursorStartPos().X + (2f * scale))
        {
            return;
        }

        ImGui.NewLine();
        ImGui.SetCursorPosX(ImGui.GetCursorStartPos().X);
    }

    private static bool DrawControl(
        string idText,
        ref bool value,
        Vector2 size,
        Vector4 accentColor,
        ToggleSwitchStyle style,
        float scale)
    {
        ImGui.PushID(idText);

        var changed = false;
        if (ImGui.InvisibleButton("##toggle", size))
        {
            value = !value;
            changed = true;
        }

        var alpha = ImGui.GetStyle().Alpha;
        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        var itemMin = ImGui.GetItemRectMin();
        var itemMax = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        var trackSize = new Vector2(style.TrackWidth, style.TrackHeight) * scale;
        trackSize.Y = MathF.Min(trackSize.Y, size.Y - (2f * scale));
        var trackMin = new Vector2(
            itemMax.X - trackSize.X,
            itemMin.Y + ((size.Y - trackSize.Y) * 0.5f));
        var trackMax = trackMin + trackSize;
        var trackRounding = trackSize.Y * 0.5f;
        var knobPadding = style.KnobPadding * scale;
        var knobRadius = MathF.Max(2f * scale, (trackSize.Y * 0.5f) - knobPadding);
        var knobX = value
            ? trackMax.X - knobPadding - knobRadius
            : trackMin.X + knobPadding + knobRadius;
        var knobCenter = new Vector2(knobX, trackMin.Y + (trackSize.Y * 0.5f));
        var stateText = value ? "On" : "Off";
        var stateTextSize = ImGui.CalcTextSize(stateText);
        var stateTextPosition = new Vector2(
            trackMin.X - (style.StateGap * scale) - stateTextSize.X,
            itemMin.Y + ((size.Y - stateTextSize.Y) * 0.5f));
        var trackColor = value
            ? ApplyAlpha(accentColor, hovered ? 0.96f : 0.82f, alpha)
            : ApplyAlpha(new Vector4(0.28f, 0.28f, 0.32f, 1f), hovered ? 0.96f : 0.82f, alpha);
        var borderColor = value
            ? ApplyAlpha(accentColor, hovered ? 0.92f : 0.66f, alpha)
            : ApplyAlpha(new Vector4(0.62f, 0.62f, 0.68f, 1f), hovered ? 0.58f : 0.34f, alpha);
        var knobColor = ApplyAlpha(new Vector4(0.96f, 0.96f, 0.98f, 1f), 1f, alpha);
        var stateTextColor = value
            ? ApplyAlpha(accentColor, hovered ? 1f : 0.90f, alpha)
            : ApplyAlpha(new Vector4(0.69f, 0.69f, 0.74f, 1f), hovered ? 0.96f : 0.78f, alpha);
        var controlFill = ApplyAlpha(
            value ? accentColor : new Vector4(0.42f, 0.42f, 0.48f, 1f),
            hovered ? 0.12f : 0.055f,
            alpha);

        drawList.AddRectFilled(itemMin, itemMax, ImGui.GetColorU32(controlFill), style.ControlRounding * scale);
        drawList.AddRectFilled(trackMin, trackMax, ImGui.GetColorU32(trackColor), trackRounding);
        drawList.AddRect(trackMin, trackMax, ImGui.GetColorU32(borderColor), trackRounding, ImDrawFlags.None, 1f * scale);
        drawList.AddCircleFilled(knobCenter, knobRadius, ImGui.GetColorU32(knobColor));
        drawList.AddText(stateTextPosition, ImGui.GetColorU32(stateTextColor), stateText);

        ImGui.PopID();
        return changed;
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
        return (displayText, string.IsNullOrEmpty(idText) ? displayText : idText);
    }

    private static Vector4 ApplyAlpha(Vector4 color, float targetAlpha, float alpha)
        => new(color.X, color.Y, color.Z, targetAlpha * alpha);
}
