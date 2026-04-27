using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Handlers;
using LightlessSync.UI.Models;
using LightlessSync.WebAPI;
using System.Collections.Immutable;

namespace LightlessSync.UI.Components;

public class DrawFolderGroup : DrawFolderBase
{
    private readonly ApiController _apiController;
    private readonly GroupFullInfoDto _groupFullInfoDto;
    private readonly IdDisplayHandler _idDisplayHandler;
    private readonly LightlessMediator _lightlessMediator;
    private readonly SelectTagForSyncshellUi _selectTagForSyncshellUi;

    public DrawFolderGroup(string id, GroupFullInfoDto groupFullInfoDto, ApiController apiController,
        IImmutableList<DrawUserPair> drawPairs, IImmutableList<PairUiEntry> allPairs, TagHandler tagHandler, IdDisplayHandler idDisplayHandler,
        LightlessMediator lightlessMediator, UiSharedService uiSharedService, SelectTagForSyncshellUi selectTagForSyncshellUi) :
        base(id, drawPairs, allPairs, tagHandler, uiSharedService)
    {
        _groupFullInfoDto = groupFullInfoDto;
        _apiController = apiController;
        _idDisplayHandler = idDisplayHandler;
        _lightlessMediator = lightlessMediator;
        _selectTagForSyncshellUi = selectTagForSyncshellUi;
    }

    protected override bool RenderIfEmpty => true;
    protected override bool RenderMenu => true;
    protected override bool EnableRowClick => false;
    private bool IsModerator => IsOwner || _groupFullInfoDto.GroupUserInfo.IsModerator();
    private bool IsOwner => string.Equals(_groupFullInfoDto.OwnerUID, _apiController.UID, StringComparison.Ordinal);
    private bool IsPinned => _groupFullInfoDto.GroupUserInfo.IsPinned();

    protected override float DrawIcon()
    {
        ImGui.AlignTextToFramePadding();

        var groupIcon = _groupFullInfoDto.GroupPermissions.IsDisableInvites()
            ? FontAwesomeIcon.Lock
            : FontAwesomeIcon.Users;

        _uiSharedService.IconText(groupIcon);

        var groupIconHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        if (groupIconHovered && _groupFullInfoDto.GroupPermissions.IsDisableInvites())
        {
            _uiSharedService.AttachLightlessTextTooltip(
                $"tt_group_closed_{_groupFullInfoDto.GID}",
                groupIconHovered,
                "Syncshell " + _groupFullInfoDto.GroupAliasOrGID + " is closed for invites",
                delaySeconds: 0.15f,
                wrapEms: 60f);
        }

        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing,
                   ImGui.GetStyle().ItemSpacing with { X = ImGui.GetStyle().ItemSpacing.X / 2f }))
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("[" + OnlinePairs.ToString() + "]");
        }

        var countHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        if (countHovered)
        {
            var text =
                $"{OnlinePairs} online"
                + UiSharedService.TooltipSeparator
                + $"{TotalPairs} total";

            _uiSharedService.AttachLightlessTextTooltip(
                $"tt_group_counts_{_groupFullInfoDto.GID}",
                countHovered,
                text,
                delaySeconds: 0.15f,
                wrapEms: 40f);
        }

        ImGui.SameLine();

        FontAwesomeIcon roleIcon = FontAwesomeIcon.None;
        string? roleText = null;

        if (IsOwner)
        {
            ImGui.AlignTextToFramePadding();
            roleIcon = FontAwesomeIcon.Crown;
            roleText = "You are the owner of " + _groupFullInfoDto.GroupAliasOrGID;
        }
        else if (IsModerator)
        {
            ImGui.AlignTextToFramePadding();
            roleIcon = FontAwesomeIcon.UserShield;
            roleText = "You are a moderator in " + _groupFullInfoDto.GroupAliasOrGID;
        }
        else if (IsPinned)
        {
            ImGui.AlignTextToFramePadding();
            roleIcon = FontAwesomeIcon.Thumbtack;
            roleText = "You are pinned in " + _groupFullInfoDto.GroupAliasOrGID;
        }

        if (roleIcon != FontAwesomeIcon.None)
        {
            _uiSharedService.IconText(roleIcon);

            var roleHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
            if (roleHovered && !string.IsNullOrEmpty(roleText))
            {
                _uiSharedService.AttachLightlessTextTooltip(
                    $"tt_group_role_{_groupFullInfoDto.GID}",
                    roleHovered,
                    roleText!,
                    delaySeconds: 0.15f,
                    wrapEms: 60f);
            }
        }

        ImGui.SameLine();
        return ImGui.GetCursorPosX();
    }


    protected override void DrawMenu(float menuWidth)
    {
        ImGui.TextUnformatted("Syncshell Menu (" + _groupFullInfoDto.GroupAliasOrGID + ")");
        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);

        ImGui.TextUnformatted("General Syncshell Actions");

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.AddressCard, "Open Syncshell Profile", menuWidth, true))
        {
            ImGui.CloseCurrentPopup();
            _lightlessMediator.Publish(new GroupProfileOpenStandaloneMessage(_groupFullInfoDto.Group));
        }
        {
            bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
            if (_uiSharedService.LightlessTooltipReady($"tt_group_open_profile_{_groupFullInfoDto.GID}", hovered, 0.15f))
            {
                UiSharedService.DrawLightlessTooltip(() => ImGui.TextUnformatted("Opens the profile for this syncshell in a new window."));
            }
        }

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Copy, "Copy ID", menuWidth, true))
        {
            ImGui.CloseCurrentPopup();
            ImGui.SetClipboardText(_groupFullInfoDto.GroupAliasOrGID);
        }
        {
            bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
            if (_uiSharedService.LightlessTooltipReady($"tt_group_copy_id_{_groupFullInfoDto.GID}", hovered, 0.15f))
            {
                UiSharedService.DrawLightlessTooltip(() =>
                {
                    ImGui.TextUnformatted("Copy Syncshell ID to clipboard");
                });
            }
        }

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.StickyNote, "Copy Notes", menuWidth, true))
        {
            ImGui.CloseCurrentPopup();
            ImGui.SetClipboardText(UiSharedService.GetNotes(DrawPairs.Select(k => k.Pair).ToList()));
        }
        {
            bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
            if (_uiSharedService.LightlessTooltipReady($"tt_group_copy_notes_{_groupFullInfoDto.GID}", hovered, 0.15f))
            {
                UiSharedService.DrawLightlessTooltip(() =>
                {
                    ImGui.TextUnformatted("Copies all your notes for all users in this Syncshell to the clipboard.");
                    UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
                    ImGui.TextUnformatted("Import via: Settings → General → Notes → Import notes from clipboard");
                });
            }
        }

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Folder, "Syncshell Groups", menuWidth, true))
        {
            ImGui.CloseCurrentPopup();
            _selectTagForSyncshellUi.Open(_groupFullInfoDto);
        }
        {
            bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
            if (_uiSharedService.LightlessTooltipReady($"tt_group_tags_{_groupFullInfoDto.GID}", hovered, 0.15f))
            {
                UiSharedService.DrawLightlessTooltip(() => ImGui.TextUnformatted("Choose syncshell groups for " + _groupFullInfoDto.GID));
            }
        }

        bool leaveEnabled = UiSharedService.CtrlPressed();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.ArrowCircleLeft, "Leave Syncshell", menuWidth, true) && leaveEnabled)
        {
            _ = _apiController.GroupLeave(_groupFullInfoDto);
            _lightlessMediator.Publish(new UserLeftSyncshell(_groupFullInfoDto.GID));
            ImGui.CloseCurrentPopup();
        }
        {
            bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
            if (_uiSharedService.LightlessTooltipReady($"tt_group_leave_{_groupFullInfoDto.GID}", hovered, 0.15f))
            {
                UiSharedService.DrawLightlessTooltip(() =>
                {
                    ImGui.TextUnformatted("Hold CTRL and click to leave this Syncshell.");
                    if (string.Equals(_groupFullInfoDto.OwnerUID, _apiController.UID, StringComparison.Ordinal))
                    {
                        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
                        ImGui.TextUnformatted("WARNING: This action is irreversible.");
                        ImGui.TextUnformatted("Leaving an owned Syncshell transfers ownership to a random member.");
                    }
                });
            }
        }

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        ImGui.TextUnformatted("Permission Settings");

        var perm = _groupFullInfoDto.GroupUserPermissions;
        bool disableSounds = perm.IsDisableSounds();
        bool disableAnims = perm.IsDisableAnimations();
        bool disableVfx = perm.IsDisableVFX();

        bool showAlign =
            _groupFullInfoDto.GroupPermissions.IsPreferDisableAnimations() != disableAnims
            || _groupFullInfoDto.GroupPermissions.IsPreferDisableSounds() != disableSounds
            || _groupFullInfoDto.GroupPermissions.IsPreferDisableVFX() != disableVfx;

        if (showAlign && _uiSharedService.IconTextButton(FontAwesomeIcon.Check, "Align with suggested permissions", menuWidth, true))
        {
            perm.SetDisableVFX(_groupFullInfoDto.GroupPermissions.IsPreferDisableVFX());
            perm.SetDisableSounds(_groupFullInfoDto.GroupPermissions.IsPreferDisableSounds());
            perm.SetDisableAnimations(_groupFullInfoDto.GroupPermissions.IsPreferDisableAnimations());
            _ = _apiController.GroupChangeIndividualPermissionState(new(_groupFullInfoDto.Group, new(_apiController.UID), perm));
            ImGui.CloseCurrentPopup();
        }

        if (showAlign)
        {
            bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
            if (_uiSharedService.LightlessTooltipReady($"tt_group_align_{_groupFullInfoDto.GID}", hovered, 0.15f))
            {
                UiSharedService.DrawLightlessTooltip(() => ImGui.TextUnformatted("Sets your permissions to match this syncshell’s suggested permissions."));
            }
        }

        if (_uiSharedService.IconTextButton(disableSounds ? FontAwesomeIcon.VolumeUp : FontAwesomeIcon.VolumeOff,
                disableSounds ? "Enable Sound Sync" : "Disable Sound Sync", menuWidth, true))
        {
            perm.SetDisableSounds(!disableSounds);
            _ = _apiController.GroupChangeIndividualPermissionState(new(_groupFullInfoDto.Group, new(_apiController.UID), perm));
            ImGui.CloseCurrentPopup();
        }
        {
            bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
            if (_uiSharedService.LightlessTooltipReady($"tt_group_sound_{_groupFullInfoDto.GID}", hovered, 0.15f))
            {
                UiSharedService.DrawLightlessTooltip(() => ImGui.TextUnformatted(disableSounds ? "Enable sound sync for this syncshell." : "Disable sound sync for this syncshell."));
            }
        }
        
        if (_uiSharedService.IconTextButton(disableAnims ? FontAwesomeIcon.Running : FontAwesomeIcon.Stop,
                disableAnims ? "Enable Animation Sync" : "Disable Animation Sync", menuWidth, true))
        {
            perm.SetDisableAnimations(!disableAnims);
            _ = _apiController.GroupChangeIndividualPermissionState(new(_groupFullInfoDto.Group, new(_apiController.UID), perm));
            ImGui.CloseCurrentPopup();
        }
        {
            bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
            if (_uiSharedService.LightlessTooltipReady($"tt_group_anim_{_groupFullInfoDto.GID}", hovered, 0.15f))
            {
                UiSharedService.DrawLightlessTooltip(() => ImGui.TextUnformatted(disableAnims ? "Enable animation sync for this syncshell." : "Disable animation sync for this syncshell."));
            }
        }

        if (_uiSharedService.IconTextButton(disableVfx ? FontAwesomeIcon.Sun : FontAwesomeIcon.Circle,
                disableVfx ? "Enable VFX Sync" : "Disable VFX Sync", menuWidth, true))
        {
            perm.SetDisableVFX(!disableVfx);
            _ = _apiController.GroupChangeIndividualPermissionState(new(_groupFullInfoDto.Group, new(_apiController.UID), perm));
            ImGui.CloseCurrentPopup();
        }
        {
            bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
            if (_uiSharedService.LightlessTooltipReady($"tt_group_vfx_{_groupFullInfoDto.GID}", hovered, 0.15f))
            {
                UiSharedService.DrawLightlessTooltip(() => ImGui.TextUnformatted(disableVfx ? "Enable VFX sync for this syncshell." : "Disable VFX sync for this syncshell."));
            }
        }

        if (IsModerator || IsOwner)
        {
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
            ImGui.TextUnformatted("Syncshell Admin Functions");

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.UserEdit, "Open Profile Editor", menuWidth, true))
            {
                ImGui.CloseCurrentPopup();
                _lightlessMediator.Publish(new OpenGroupProfileEditorMessage(_groupFullInfoDto));
            }
            {
                bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
                if (_uiSharedService.LightlessTooltipReady($"tt_group_editor_{_groupFullInfoDto.GID}", hovered, 0.15f))
                {
                    UiSharedService.DrawLightlessTooltip(() => ImGui.TextUnformatted("Open the syncshell profile editor."));
                }
            }

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Cog, "Open Admin Panel", menuWidth, true))
            {
                ImGui.CloseCurrentPopup();
                _lightlessMediator.Publish(new OpenSyncshellAdminPanel(_groupFullInfoDto));
            }
            {
                bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
                if (_uiSharedService.LightlessTooltipReady($"tt_group_adminpanel_{_groupFullInfoDto.GID}", hovered, 0.15f))
                {
                    UiSharedService.DrawLightlessTooltip(() => ImGui.TextUnformatted("Open the syncshell admin panel."));
                }
            }
        }
    }

    protected override void DrawName(float width)
    {
        _idDisplayHandler.DrawGroupText(_id, _groupFullInfoDto, ImGui.GetCursorPosX(), () => width);
    }

    protected override float DrawRightSide(float currentRightSideX)
    {
        var spacingX = ImGui.GetStyle().ItemSpacing.X;

        FontAwesomeIcon pauseIcon = _groupFullInfoDto.GroupUserPermissions.IsPaused() ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause;
        var pauseButtonSize = _uiSharedService.GetIconButtonSize(pauseIcon);

        var userCogButtonSize = _uiSharedService.GetIconSize(FontAwesomeIcon.UsersCog);

        var individualSoundsDisabled = _groupFullInfoDto.GroupUserPermissions.IsDisableSounds();
        var individualAnimDisabled = _groupFullInfoDto.GroupUserPermissions.IsDisableAnimations();
        var individualVFXDisabled = _groupFullInfoDto.GroupUserPermissions.IsDisableVFX();

        var infoIconPosDist = currentRightSideX - pauseButtonSize.X - spacingX;

        ImGui.SameLine(infoIconPosDist - userCogButtonSize.X);

        ImGui.AlignTextToFramePadding();

        _uiSharedService.IconText(FontAwesomeIcon.UsersCog, (_groupFullInfoDto.GroupPermissions.IsPreferDisableAnimations() != individualAnimDisabled
            || _groupFullInfoDto.GroupPermissions.IsPreferDisableSounds() != individualSoundsDisabled
            || _groupFullInfoDto.GroupPermissions.IsPreferDisableVFX() != individualVFXDisabled) ? UIColors.Get("LightlessYellow") : null);

        var isHovered = ImGui.IsItemHovered();

        if (_uiSharedService.LightlessTooltipReady($"rightside_menu_{_groupFullInfoDto.Group.GID}", isHovered))
        {
            UiSharedService.DrawLightlessTooltip(() =>
            {
                ImGui.TextUnformatted("Syncshell Permissions");
                ImGuiHelpers.ScaledDummy(2f);

                _uiSharedService.BooleanToColoredIcon(!individualSoundsDisabled, inline: false);
                ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("Sound Sync");

                _uiSharedService.BooleanToColoredIcon(!individualAnimDisabled, inline: false);
                ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("Animation Sync");

                _uiSharedService.BooleanToColoredIcon(!individualVFXDisabled, inline: false);
                ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("VFX Sync");

                UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);

                ImGuiHelpers.ScaledDummy(2f);
                ImGui.TextUnformatted("Suggested Permissions");
                ImGuiHelpers.ScaledDummy(2f);

                _uiSharedService.BooleanToColoredIcon(!_groupFullInfoDto.GroupPermissions.IsPreferDisableSounds(), inline: false);
                ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("Sound Sync");

                _uiSharedService.BooleanToColoredIcon(!_groupFullInfoDto.GroupPermissions.IsPreferDisableAnimations(), inline: false);
                ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("Animation Sync");

                _uiSharedService.BooleanToColoredIcon(!_groupFullInfoDto.GroupPermissions.IsPreferDisableVFX(), inline: false);
                ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("VFX Sync");

            });
        }

        ImGui.SameLine();
        if (_uiSharedService.IconButton(pauseIcon))
        {
            SuppressNextRowToggle();
            var perm = _groupFullInfoDto.GroupUserPermissions;
            perm.SetPaused(!perm.IsPaused());
            _ = _apiController.GroupChangeIndividualPermissionState(new GroupPairUserPermissionDto(_groupFullInfoDto.Group, new(_apiController.UID), perm));
        }
        DrawListIconButtonHighlight();
        return currentRightSideX;
    }
}
