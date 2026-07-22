using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using LightlessSync.UI.Style;
using System.Numerics;

namespace LightlessSync.UI.Optimization.Rows;

internal static class UiRowActionButton
{
    public static bool DrawIcon(
        UiSharedService uiSharedService,
        FontAwesomeIcon icon,
        float cursorX,
        ImGuiHoveredFlags hoverFlags,
        out bool ownsInput)
    {
        ImGui.SameLine(cursorX);
        var clicked = uiSharedService.IconButton(icon);
        ownsInput = UiFlatRow.LastItemUsesInput(hoverFlags);
        return clicked;
    }

    public static bool DrawHighlightedIcon(
        UiSharedService uiSharedService,
        FontAwesomeIcon icon,
        float cursorX,
        ImGuiHoveredFlags hoverFlags,
        out bool ownsInput)
    {
        bool clicked = DrawIcon(uiSharedService, icon, cursorX, hoverFlags, out ownsInput);
        RegisterHighlight(ownsInput);
        return clicked;
    }

    public static bool DrawHighlightedIconAt(
        UiSharedService uiSharedService,
        FontAwesomeIcon icon,
        Vector2 screenPosition,
        ImGuiHoveredFlags hoverFlags,
        out bool ownsInput)
    {
        ImGui.SetCursorScreenPos(screenPosition);
        bool clicked = uiSharedService.IconButton(icon);
        ownsInput = UiFlatRow.LastItemUsesInput(hoverFlags);
        RegisterHighlight(ownsInput);
        return clicked;
    }

    public static bool DrawHighlightedRowIcon(
        UiSharedService uiSharedService,
        FontAwesomeIcon icon,
        float cursorX,
        ImGuiHoveredFlags hoverFlags,
        ref bool suppressRowClick)
    {
        bool clicked = DrawHighlightedIcon(uiSharedService, icon, cursorX, hoverFlags, out bool ownsInput);
        suppressRowClick |= clicked || ownsInput;
        return clicked;
    }

    private static void RegisterHighlight(bool ownsInput)
    {
        if (!ownsInput)
            return;

        bool active = ImGui.IsItemActive();
        Selune.RegisterHighlight(
            ImGui.GetItemRectMin(),
            ImGui.GetItemRectMax(),
            SeluneHighlightMode.Both,
            borderOnly: true,
            borderThicknessOverride: 4f * ImGuiHelpers.GlobalScale,
            exactSize: true,
            clipToElement: true,
            roundingOverride: ImGui.GetStyle().FrameRounding,
            highlightColorOverride: active ? UIColors.Get("LightlessPurpleActive") : UIColors.Get("LightlessPurple"),
            highlightAlphaOverride: active ? 2.6f : 1.7f);
    }
}
