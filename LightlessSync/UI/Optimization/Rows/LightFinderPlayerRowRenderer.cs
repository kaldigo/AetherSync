using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.Services.LightFinder;

namespace LightlessSync.UI.Optimization.Rows;

public sealed class LightFinderPlayerRowRenderer(
    UiSharedService uiSharedService,
    LightFinderPlayerService playerService)
{
    public void Draw(LightFinderPlayer player, ImGuiHoveredFlags hoverFlags, ref bool suppressRowClick)
    {
        DrawStatus(player);
        ImGui.SameLine();
        float labelStart = ImGui.GetCursorPosX();
        float right = DrawActions(player, hoverFlags, ref suppressRowClick);
        ImGui.SameLine(labelStart);
        ImGui.TextUnformatted(UiText.ClipToWidth(player.DisplayName, MathF.Max(1f, right - labelStart)));
    }

    private void DrawStatus(LightFinderPlayer player)
    {
        bool directlyPaired = player.Pair?.IsDirectlyPaired == true;
        FontAwesomeIcon icon = directlyPaired
            ? FontAwesomeIcon.UserCheck
            : player.Pair?.UserPair.Groups.Count > 0 ? FontAwesomeIcon.Users : FontAwesomeIcon.Wifi;

        ImGui.AlignTextToFramePadding();
        uiSharedService.IconText(
            icon,
            directlyPaired ? UIColors.Get("LightlessGreen") : UIColors.Get("LightlessPurple"));
    }

    private float DrawActions(
        LightFinderPlayer player,
        ImGuiHoveredFlags hoverFlags,
        ref bool suppressRowClick)
    {
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float right = ImGui.GetWindowContentRegionMin().X + UiSharedService.GetWindowContentRegionWidth();
        right -= uiSharedService.GetIconButtonSize(FontAwesomeIcon.Crosshairs).X;
        if (UiRowActionButton.DrawHighlightedRowIcon(
            uiSharedService,
            FontAwesomeIcon.Crosshairs,
            right,
            hoverFlags,
            ref suppressRowClick))
        {
            playerService.Target(player);
        }
        UiSharedService.AttachToolTip("Target player.");

        right -= spacing + uiSharedService.GetIconButtonSize(FontAwesomeIcon.UserPlus).X;
        bool directlyPaired = player.Pair?.IsDirectlyPaired == true;
        using (ImRaii.Disabled(directlyPaired))
        {
            if (UiRowActionButton.DrawHighlightedRowIcon(
                uiSharedService,
                FontAwesomeIcon.UserPlus,
                right,
                hoverFlags,
                ref suppressRowClick))
            {
                _ = playerService.SendPairRequestAsync(player);
            }
        }
        UiSharedService.AttachToolTip(directlyPaired ? "Already directly paired." : "Send a pair request.");
        return right - spacing;
    }
}
