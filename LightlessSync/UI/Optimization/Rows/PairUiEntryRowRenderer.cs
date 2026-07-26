using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.PairList;
using LightlessSync.WebAPI;

namespace LightlessSync.UI.Optimization.Rows;

public sealed class PairUiEntryRowRenderer(
    ApiController apiController,
    LightlessMediator mediator,
    UiSharedService uiSharedService)
{
    public void Draw(PairUiEntry entry, ImGuiHoveredFlags hoverFlags, ref bool suppressRowClick)
    {
        Pair pair = entry.DisplayEntry.Pair;
        DrawStatus(entry);
        ImGui.SameLine();
        float labelStart = ImGui.GetCursorPosX();
        float right = DrawActions(entry, pair, hoverFlags, ref suppressRowClick);
        string label = string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.AliasOrUid : entry.DisplayName;
        ImGui.SameLine(labelStart);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(UiText.ClipToWidth(label, MathF.Max(1f, right - labelStart)));
    }

    public void OpenProfile(PairUiEntry entry)
        => mediator.Publish(new ProfileOpenStandaloneMessage(entry.DisplayEntry.Pair));

    private void DrawStatus(PairUiEntry entry)
    {
        ImGui.AlignTextToFramePadding();
        if (entry.IsPaused)
        {
            uiSharedService.IconText(FontAwesomeIcon.PauseCircle, UIColors.Get("LightlessYellow"));
        }
        else if (!entry.IsOnline)
        {
            uiSharedService.IconText(FontAwesomeIcon.User, UIColors.Get("DimRed"));
        }
        else if (entry.IsVisible)
        {
            uiSharedService.IconText(FontAwesomeIcon.Eye, UIColors.Get("LightlessBlue"));
        }
        else
        {
            uiSharedService.IconText(FontAwesomeIcon.Users, UIColors.Get("PairBlue"));
        }
    }

    private float DrawActions(
        PairUiEntry entry,
        Pair pair,
        ImGuiHoveredFlags hoverFlags,
        ref bool suppressRowClick)
    {
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float right = ImGui.GetWindowContentRegionMin().X + UiSharedService.GetWindowContentRegionWidth();
        FontAwesomeIcon pauseIcon = entry.IsPaused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause;

        right -= uiSharedService.GetIconButtonSize(pauseIcon).X;
        if (UiRowActionButton.DrawHighlightedRowIcon(
            uiSharedService,
            pauseIcon,
            right,
            hoverFlags,
            ref suppressRowClick))
        {
            var permissions = pair.UserPair.OwnPermissions;
            if (UiSharedService.CtrlPressed() && !permissions.IsPaused())
            {
                permissions.SetSticky(true);
            }

            permissions.SetPaused(!permissions.IsPaused());
            _ = apiController.UserSetPairPermissions(new UserPermissionsDto(pair.UserData, permissions));
        }
        UiSharedService.AttachToolTip(entry.IsPaused ? "Resume syncing with this player." : "Pause syncing with this player.");

        if (entry.IsVisible)
        {
            right -= spacing + uiSharedService.GetIconButtonSize(FontAwesomeIcon.Crosshairs).X;
            if (UiRowActionButton.DrawHighlightedRowIcon(
                uiSharedService,
                FontAwesomeIcon.Crosshairs,
                right,
                hoverFlags,
                ref suppressRowClick))
            {
                mediator.Publish(new TargetPairMessage(pair));
            }
            UiSharedService.AttachToolTip("Target player.");
        }

        return right - spacing;
    }
}
