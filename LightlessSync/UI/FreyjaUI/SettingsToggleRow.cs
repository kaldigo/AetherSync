using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal readonly record struct SettingsToggleRowStyle
{
    public SettingsToggleRowStyle()
    {
    }

    public float PaddingX { get; init; } = 10f;
    public float PaddingY { get; init; } = 7f;
    public float ControlGap { get; init; } = 14f;
    public float RightInset { get; init; } = 16f;
    public float Rounding { get; init; } = 5f;
    public float FillAlpha { get; init; } = 0.24f;
    public float HoverFillAlpha { get; init; } = 0.40f;
}

internal static class SettingsToggleRow
{
    public static void Draw(
        float contentStartX,
        string id,
        string label,
        ref bool value,
        Action<bool> onChanged,
        Vector4? accentColor = null,
        SettingsToggleRowStyle? styleOverride = null)
    {
        var style = styleOverride ?? new SettingsToggleRowStyle();
        var accent = accentColor ?? UIColors.Get("LightlessPurple");
        var scale = ImGuiHelpers.GlobalScale;
        var controlSize = ToggleSwitchControl.CalcSize();

        ImGui.SetCursorPosX(contentStartX);
        var min = ImGui.GetCursorScreenPos();
        var width = MathF.Max(1f, ImGui.GetContentRegionAvail().X - (style.RightInset * scale));
        var textWidth = MathF.Max(1f, width - controlSize.X - ((style.PaddingX * 2f + style.ControlGap) * scale));
        var textSize = ImGui.CalcTextSize(label, false, textWidth);
        var height = MathF.Max(textSize.Y, controlSize.Y) + ((style.PaddingY * 2f) * scale);

        ImGui.Dummy(new Vector2(width, height));
        var max = ImGui.GetItemRectMax();
        var afterRow = ImGui.GetCursorPos();
        var hovered = ImGui.IsMouseHoveringRect(min, max);
        var fill = new Vector4(0.18f, 0.18f, 0.21f, hovered ? style.HoverFillAlpha : style.FillAlpha);
        ImGui.GetWindowDrawList().AddRectFilled(min, max, ImGui.GetColorU32(fill), style.Rounding * scale);

        var textPosition = new Vector2(
            min.X + (style.PaddingX * scale),
            min.Y + ((height - textSize.Y) * 0.5f));
        ImGui.SetCursorScreenPos(textPosition);
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + textWidth);
        ImGui.TextUnformatted(label);
        ImGui.PopTextWrapPos();

        var controlPosition = new Vector2(
            max.X - (style.PaddingX * scale) - controlSize.X,
            min.Y + ((height - controlSize.Y) * 0.5f));
        ImGui.SetCursorScreenPos(controlPosition);
        if (ToggleSwitchControl.Draw(id, ref value, accent))
        {
            onChanged(value);
        }

        ImGui.SetCursorPos(afterRow);
    }
}
