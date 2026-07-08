using Dalamud.Bindings.ImGui;
using Dalamud.Interface;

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
}
