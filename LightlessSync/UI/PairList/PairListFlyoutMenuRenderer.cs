using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.User;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Intoner;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.Components;
using LightlessSync.UI.Handlers;
using LightlessSync.Utils;
using LightlessSync.WebAPI;

namespace LightlessSync.UI.PairList;

public sealed class PairListFlyoutMenuRenderer
{
    private enum PermissionKind
    {
        Sounds,
        Animations,
        Vfx,
    }

    private readonly ApiController                   _apiController;
    private readonly BlacklistService                _blacklistService;
    private readonly IdDisplayHandler                _displayHandler;
    private readonly LightlessMediator               _mediator;
    private readonly LocationShareService            _locationShareService;
    private readonly PairOptimizationService         _pairOptimizationService;
    private readonly PlayerPerformanceConfigService  _performanceConfigService;
    private readonly RenamePairTagUi                 _renamePairTagUi;
    private readonly RenameSyncshellTagUi            _renameSyncshellTagUi;
    private readonly SelectPairForTagUi              _selectPairForTagUi;
    private readonly SelectSyncshellForTagUi         _selectSyncshellForTagUi;
    private readonly SelectTagForPairUi              _selectTagForPairUi;
    private readonly SelectTagForSyncshellUi         _selectTagForSyncshellUi;
    private readonly ServerConfigurationManager      _serverConfigurationManager;
    private readonly TagHandler                      _tagHandler;
    private readonly UiSharedService                 _uiSharedService;
    private readonly IntonerLayoutUiService          _intonerLayouts;

    private readonly FolderIconPicker _folderIconPicker;

    private Pair _pair = null!;
    private PairUiEntry _entry = null!;
    private float _menuWidth;

    public PairListFlyoutMenuRenderer(
        ApiController apiController,
        BlacklistService blacklistService,
        IdDisplayHandler displayHandler,
        LightlessMediator mediator,
        LocationShareService locationShareService,
        PairOptimizationService pairOptimizationService,
        PlayerPerformanceConfigService performanceConfigService,
        RenamePairTagUi renamePairTagUi,
        RenameSyncshellTagUi renameSyncshellTagUi,
        SelectPairForTagUi selectPairForTagUi,
        SelectSyncshellForTagUi selectSyncshellForTagUi,
        SelectTagForPairUi selectTagForPairUi,
        SelectTagForSyncshellUi selectTagForSyncshellUi,
        ServerConfigurationManager serverConfigurationManager,
        TagHandler tagHandler,
        UiSharedService uiSharedService,
        IntonerLayoutUiService intonerLayouts)
    {
        _apiController              = apiController;
        _blacklistService           = blacklistService;
        _displayHandler             = displayHandler;
        _mediator                   = mediator;
        _locationShareService       = locationShareService;
        _pairOptimizationService    = pairOptimizationService;
        _performanceConfigService   = performanceConfigService;
        _renamePairTagUi            = renamePairTagUi;
        _renameSyncshellTagUi       = renameSyncshellTagUi;
        _selectPairForTagUi         = selectPairForTagUi;
        _selectSyncshellForTagUi    = selectSyncshellForTagUi;
        _selectTagForPairUi         = selectTagForPairUi;
        _selectTagForSyncshellUi    = selectTagForSyncshellUi;
        _serverConfigurationManager = serverConfigurationManager;
        _tagHandler                 = tagHandler;
        _uiSharedService            = uiSharedService;
        _intonerLayouts              = intonerLayouts;
        _folderIconPicker           = new FolderIconPicker(uiSharedService);
    }

    public float DrawPairMenu(PairUiEntry entry, float menuWidth)
    {
        _entry = entry;
        _pair = entry.DisplayEntry.Pair;
        _menuWidth = menuWidth;

        using (ImRaii.PushId($"compact_pair_menu_{_pair.UserData.UID}"))
        {
            ImGui.TextUnformatted("Common Pair Functions");
            DrawCommonPairActions();
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
            DrawPairSpecificActions();
        }

        return CaptureMenuWidth(menuWidth);
    }

    public float DrawPairTagMenu(string tag, float menuWidth, IReadOnlyList<string> visibleOrderKeys)
    {
        ImGui.TextUnformatted("Group Menu");
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Users, "Select Pairs", menuWidth, true))
        {
            _selectPairForTagUi.Open(tag);
        }

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Edit, "Rename Pair Group", menuWidth, true))
        {
            _renamePairTagUi.Open(tag);
        }

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Delete Pair Group", menuWidth, true) && UiSharedService.CtrlPressed())
        {
            _tagHandler.RemovePairTag(tag);
        }

        AttachTooltip(
            $"compact-delete-pair-group-{tag}",
            "Hold CTRL to remove this Group permanently." + Environment.NewLine +
            "Note: this will not unpair with users in this Group.");

        DrawFolderColorPicker(
            "##pair-tag-color",
            _tagHandler.GetPairTagColor(tag),
            (color, save) => _tagHandler.SetPairTagColor(tag, color, save));

        _folderIconPicker.Draw(
            "pair-tag-icon",
            menuWidth,
            FontAwesomeIcon.Folder,
            _tagHandler.GetPairTagIcon(tag),
            icon =>
            {
                _tagHandler.SetPairTagIcon(tag, icon);
                NotifyFolderStyleChanged();
            });

        DrawFolderReorderSection(PairListFolderOrderKey.PairTag(tag), menuWidth, visibleOrderKeys);

        return CaptureMenuWidth(menuWidth);
    }

    private void DrawFolderColorPicker(string id, uint? current, Action<uint?, bool> setColor)
    {
        var colorVec = current is { } packed
            ? ImGui.ColorConvertU32ToFloat4(packed)
            : new Vector4(1f, 1f, 1f, 1f);

        var framePadding = ImGui.GetStyle().FramePadding;
        var iconTextGap = 3f * ImGuiHelpers.GlobalScale;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + framePadding.X);
        ImGui.AlignTextToFramePadding();
        _uiSharedService.IconText(FontAwesomeIcon.Palette);
        ImGui.SameLine(0f, iconTextGap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Folder color");
        ImGui.SameLine();

        void Apply(uint? color, bool save)
        {
            setColor(color, save);
            NotifyFolderStyleChanged();
        }

        if (ImGui.ColorEdit4(id, ref colorVec, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel | ImGuiColorEditFlags.NoAlpha))
        {
            Apply(ImGui.ColorConvertFloat4ToU32(colorVec), false);
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            Apply(ImGui.ColorConvertFloat4ToU32(colorVec), true);
        }

        if (current is not null)
        {
            ImGui.SameLine();
            if (_uiSharedService.IconButton(FontAwesomeIcon.Undo))
            {
                Apply(null, true);
            }
            UiSharedService.AttachToolTip("Reset this folder's color to default.");
        }
    }

    private void NotifyFolderStyleChanged() => _mediator.Publish(new PairListFolderStyleChangedMessage());

    public float DrawFolderOrderMenu(string label, string orderKey, float menuWidth, IReadOnlyList<string> visibleOrderKeys)
    {
        ImGui.TextUnformatted(label + " Folder Menu");
        DrawFolderReorderSection(orderKey, menuWidth, visibleOrderKeys);
        return CaptureMenuWidth(menuWidth);
    }
    
    private void DrawFolderReorderSection(string orderKey, float menuWidth, IReadOnlyList<string> visibleOrderKeys)
    {
        if (!visibleOrderKeys.Contains(orderKey, StringComparer.Ordinal))
        {
            return;
        }

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        ImGui.TextUnformatted("Folder Order");

        var canUp = _tagHandler.CanMoveFolder(orderKey, up: true, visibleOrderKeys);
        var canDown = _tagHandler.CanMoveFolder(orderKey, up: false, visibleOrderKeys);

        using (ImRaii.Disabled(!canUp))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.AngleDoubleUp, "Move to top", menuWidth, true))
            {
                _tagHandler.MoveFolderToEdge(orderKey, top: true, visibleOrderKeys);
                ImGui.CloseCurrentPopup();
            }
        }

        using (ImRaii.Disabled(!canUp))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.ArrowUp, "Move up", menuWidth, true))
            {
                _tagHandler.MoveFolder(orderKey, up: true, visibleOrderKeys);
                ImGui.CloseCurrentPopup();
            }
        }

        using (ImRaii.Disabled(!canDown))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.ArrowDown, "Move down", menuWidth, true))
            {
                _tagHandler.MoveFolder(orderKey, up: false, visibleOrderKeys);
                ImGui.CloseCurrentPopup();
            }
        }

        using (ImRaii.Disabled(!canDown))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.AngleDoubleDown, "Move to bottom", menuWidth, true))
            {
                _tagHandler.MoveFolderToEdge(orderKey, top: false, visibleOrderKeys);
                ImGui.CloseCurrentPopup();
            }
        }
    }

    public float DrawSyncshellTagMenu(string tag, float menuWidth, IReadOnlyList<string> visibleOrderKeys)
    {
        ImGui.TextUnformatted("Syncshell Group Menu");
        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Users, "Select Syncshells", menuWidth, true))
        {
            _selectSyncshellForTagUi.Open(tag);
        }

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Edit, "Rename Syncshell Group", menuWidth, true))
        {
            _renameSyncshellTagUi.Open(tag);
        }

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Delete Syncshell Group", menuWidth, true) && UiSharedService.CtrlPressed())
        {
            _tagHandler.RemoveSyncshellTag(tag);
        }

        AttachTooltip($"compact-delete-syncshell-group-{tag}", "Hold CTRL to remove this Group permanently.");

        DrawFolderColorPicker(
            "##syncshell-tag-color",
            _tagHandler.GetSyncshellTagColor(tag),
            (color, save) => _tagHandler.SetSyncshellTagColor(tag, color, save));

        _folderIconPicker.Draw(
            "syncshell-tag-icon",
            menuWidth,
            FontAwesomeIcon.FolderPlus,
            _tagHandler.GetSyncshellTagIcon(tag),
            icon =>
            {
                _tagHandler.SetSyncshellTagIcon(tag, icon);
                NotifyFolderStyleChanged();
            });

        DrawFolderReorderSection(PairListFolderOrderKey.SyncshellTag(tag), menuWidth, visibleOrderKeys);
        return CaptureMenuWidth(menuWidth);
    }

    public float DrawAllSyncshellsFolderMenu(float menuWidth, IReadOnlyList<string> visibleOrderKeys)
    {
        ImGui.TextUnformatted("All Syncshells Menu");
        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);

        DrawFolderColorPicker(
            "##all-syncshells-color",
            _tagHandler.GetSyncshellTagColor(TagHandler.CustomAllSyncshellsTag),
            (color, save) => _tagHandler.SetSyncshellTagColor(TagHandler.CustomAllSyncshellsTag, color, save));

        _folderIconPicker.Draw(
            "all-syncshells-icon",
            menuWidth,
            FontAwesomeIcon.UsersRectangle,
            _tagHandler.GetSyncshellTagIcon(TagHandler.CustomAllSyncshellsTag),
            icon =>
            {
                _tagHandler.SetSyncshellTagIcon(TagHandler.CustomAllSyncshellsTag, icon);
                NotifyFolderStyleChanged();
            });

        DrawFolderReorderSection(PairListFolderOrderKey.AllSyncshells, menuWidth, visibleOrderKeys);
        return CaptureMenuWidth(menuWidth);
    }

    public float DrawSyncshellGroupMenu(GroupFullInfoDto group, IReadOnlyList<PairUiEntry> drawEntries, IReadOnlyList<PairUiEntry> allEntries, float menuWidth, IReadOnlyList<string> visibleOrderKeys)
    {
        _menuWidth = menuWidth;
        ImGui.TextUnformatted("Syncshell Menu (" + group.GroupAliasOrGID + ")");
        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        ImGui.TextUnformatted("General Syncshell Actions");

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.AddressCard, "Open Syncshell Profile", menuWidth, true))
        {
            ImGui.CloseCurrentPopup();
            _mediator.Publish(new GroupProfileOpenStandaloneMessage(group.Group));
        }
        AttachTooltip($"tt_group_open_profile_{group.GID}", "Opens the profile for this syncshell in a new window.");

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Copy, "Copy ID", menuWidth, true))
        {
            ImGui.CloseCurrentPopup();
            ImGui.SetClipboardText(group.GroupAliasOrGID);
        }
        AttachTooltip($"tt_group_copy_id_{group.GID}", "Copy Syncshell ID to clipboard");

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.StickyNote, "Copy Notes", menuWidth, true))
        {
            ImGui.CloseCurrentPopup();
            ImGui.SetClipboardText(UiSharedService.GetNotes(drawEntries.Select(entry => entry.DisplayEntry.Pair).ToList()));
        }
        AttachTooltip(
            $"tt_group_copy_notes_{group.GID}",
            "Copies all your notes for all users in this Syncshell to the clipboard." + UiSharedService.TooltipSeparator +
            "Import via: Settings > General > Notes > Import notes from clipboard",
            64f);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Folder, "Syncshell Groups", menuWidth, true))
        {
            ImGui.CloseCurrentPopup();
            _selectTagForSyncshellUi.Open(group);
        }
        AttachTooltip($"tt_group_tags_{group.GID}", "Choose syncshell groups for " + group.GID);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.ArrowCircleLeft, "Leave Syncshell", menuWidth, true) && UiSharedService.CtrlPressed())
        {
            _ = _apiController.GroupLeave(group);
            _mediator.Publish(new UserLeftSyncshell(group.GID));
            ImGui.CloseCurrentPopup();
        }
        DrawLeaveSyncshellTooltip(group);

        DrawIntonerSyncshellAction(group);
        DrawSyncshellPermissionActions(group, menuWidth);
        DrawLocationSharingMenu(() => allEntries.Select(entry => entry.DisplayEntry.User.UID).ToList());
        DrawSyncshellAdminActions(group, menuWidth);

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        DrawFolderColorPicker(
            "##syncshell-color",
            _tagHandler.GetSyncshellColor(group.GID),
            (color, save) => _tagHandler.SetSyncshellColor(group.GID, color, save));

        _folderIconPicker.Draw(
            "syncshell-icon",
            menuWidth,
            group.GroupPermissions.IsDisableInvites() ? FontAwesomeIcon.Lock : FontAwesomeIcon.Users,
            _tagHandler.GetSyncshellIcon(group.GID),
            icon =>
            {
                _tagHandler.SetSyncshellIcon(group.GID, icon);
                NotifyFolderStyleChanged();
            });

        DrawFolderReorderSection(PairListFolderOrderKey.Syncshell(group.GID), menuWidth, visibleOrderKeys);

        return CaptureMenuWidth(menuWidth);
    }

    private void DrawCommonPairActions()
    {
        if (!_pair.IsPaused && _uiSharedService.IconTextButton(FontAwesomeIcon.User, "Open Profile", _menuWidth, true))
        {
            _displayHandler.OpenProfile(_pair);
            ImGui.CloseCurrentPopup();
        }
        if (!_pair.IsPaused)
        {
            AttachTooltip("tt_open_profile", "Opens the profile for this user in a new window", 46f);
        }

        if (_pair.IsVisible && _uiSharedService.IconTextButton(FontAwesomeIcon.Sync, "Reload last data", _menuWidth, true))
        {
            _pair.ApplyLastReceivedData(forced: true);
            ImGui.CloseCurrentPopup();
        }
        if (_pair.IsVisible)
        {
            AttachTooltip("tt_reload_last", "This reapplies the last received character data to this character", 56f);
        }

        var isPaused = _pair.UserPair!.OwnPermissions.IsPaused();
        if (_uiSharedService.IconTextButton(isPaused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause, isPaused ? "Toggle Unpause State" : "Toggle Pause State", _menuWidth, true))
        {
            _ = isPaused ? _apiController.UnpauseAsync(_pair.UserData) : _apiController.PauseAsync(_pair.UserData);
            ImGui.CloseCurrentPopup();
        }
        AttachTooltip(isPaused ? "tt_unpause" : "tt_pause", isPaused ? "Resumes syncing with this user." : "Pauses syncing with this user.", 44f);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.PlayCircle, "Cycle pause state", _menuWidth, true))
        {
            _ = _apiController.CyclePauseAsync(_pair);
            ImGui.CloseCurrentPopup();
        }

        DrawAutoPauseSnoozeAction();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Truck, "Blacklist Pair", _menuWidth, true))
        {
            _ = _blacklistService.BlockAsync(_pair.UserData.UID);
            ImGui.CloseCurrentPopup();
        }
        AttachTooltip("tt_blacklist_pair", "Blacklists the pair from being paired completely", 48f);

        DrawOptimizationActions();
        DrawPermissionActions();
        DrawLocationSharingMenu();
    }

    private void DrawAutoPauseSnoozeAction()
    {
        var config = _performanceConfigService.Current;
        var autoPauseEnabled = config.AutoPausePlayersExceedingThresholds
            || config.AutoPausePlayersExceedingHeightThresholds;
        var uid = _pair.UserData.UID;
        var isSnoozed = config.AutoPauseSnoozedUntil.TryGetValue(uid, out var snoozedUntil)
            && DateTime.UtcNow < snoozedUntil;

        if (!autoPauseEnabled && !isSnoozed)
        {
            return;
        }

        if (isSnoozed)
        {
            var remaining = AutoPauseSnoozeDisplay.FormatRemaining(snoozedUntil - DateTime.UtcNow);
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.TimesCircle, $"End auto-pause snooze ({remaining})", _menuWidth, true))
            {
                config.AutoPauseSnoozedUntil.Remove(uid);
                _performanceConfigService.Save();
                ImGui.CloseCurrentPopup();
            }
            AttachTooltip("tt_snooze_clear", "Ends the temporary exemption early. This pair can be auto-paused again as soon as they exceed a threshold.", 62f);
            return;
        }

        var duration = AutoPauseSnoozeDisplay.FormatDuration(config.AutoPauseSnoozeDurationMinutes);
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Clock, $"Allow for {duration}", _menuWidth, true))
        {
            _mediator.Publish(new SnoozeAutoPauseMessage(_pair.UserData));
            ImGui.CloseCurrentPopup();
        }
        AttachTooltip("tt_snooze_allow", $"Unpauses this pair and exempts them from threshold auto-pause for {duration}." + Environment.NewLine +
            "Unlike whitelisting, this expires on its own and can be revoked from here or the performance settings.", 62f);
    }

    private void DrawOptimizationActions()
    {
        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        ImGui.TextUnformatted("Optimization Functions");

        var config = _performanceConfigService.Current;
        var textureEnabled = PairOptimizationService.IsTextureOptimizationEnabled(config);
        var modelEnabled = config.EnableModelDecimation;
        var optimizationsEnabled = textureEnabled || modelEnabled;
        var hasCachedData = _pair.LastReceivedCharacterData is not null;

        using (ImRaii.Disabled(!hasCachedData || !optimizationsEnabled))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.CompressArrowsAlt, "Reprocess downloaded assets", _menuWidth, true))
            {
                StartPairAssetReprocess(textureEnabled, modelEnabled);
                ImGui.CloseCurrentPopup();
            }
        }
        DrawOptimizationTooltip(hasCachedData, optimizationsEnabled, true);

        using (ImRaii.Disabled(!hasCachedData || !optimizationsEnabled))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Undo, "Use original assets", _menuWidth, true))
            {
                RestorePairOriginalAssets(textureEnabled, modelEnabled);
                ImGui.CloseCurrentPopup();
            }
        }
        DrawOptimizationTooltip(hasCachedData, optimizationsEnabled, false);
    }

    private void DrawOptimizationTooltip(bool hasCachedData, bool optimizationsEnabled, bool reprocess)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            return;
        }

        using var tooltip = ImRaii.Tooltip();
        if (!optimizationsEnabled)
        {
            _uiSharedService.IconText(FontAwesomeIcon.ExclamationTriangle, UIColors.Get("LightlessYellow"));
            ImGui.SameLine();
            ImGui.TextColored(UIColors.Get("LightlessYellow"), "Enable any optimization option to use this.");
            ImGui.Separator();
        }

        if (!hasCachedData)
        {
            _uiSharedService.IconText(FontAwesomeIcon.ExclamationTriangle, UIColors.Get("DimRed"));
            ImGui.SameLine();
            ImGui.TextColored(UIColors.Get("DimRed"), "Requires cached data for this pair.");
            ImGui.Separator();
        }

        ImGui.TextUnformatted(reprocess
            ? "Runs the current optimization settings on already downloaded assets for this pair."
            : "Stops using processed copies for this pair and reapplies the original assets.");
        ImGui.Separator();
        _uiSharedService.IconText(FontAwesomeIcon.InfoCircle, UIColors.Get("LightlessGreen"));
        ImGui.SameLine();
        ImGui.TextColored(UIColors.Get("LightlessGreen"), reprocess ? "Originals are preserved when reprocessing." : "Missing originals are redownloaded automatically.");
        if (!reprocess)
        {
            ImGui.Separator();
            _uiSharedService.IconText(FontAwesomeIcon.InfoCircle, UIColors.Get("LightlessGreen"));
            ImGui.SameLine();
            ImGui.TextColored(UIColors.Get("LightlessGreen"), "Shared processed files are kept when another pair still uses them.");
        }
    }

    private void DrawPermissionActions()
    {
        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        ImGui.TextUnformatted("Pair Permission Functions");

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.WindowMaximize, "Open Permissions Window", _menuWidth, true))
        {
            _mediator.Publish(new OpenPermissionWindow(_pair));
            ImGui.CloseCurrentPopup();
        }
        AttachTooltip("tt_perm_window", "Opens the Permissions Window which allows you to manage multiple permissions at once.", 60f);

        var permissions = _pair.UserPair!.OwnPermissions;
        var sticky = permissions.IsSticky();
        if (_uiSharedService.IconTextButton(sticky ? FontAwesomeIcon.ArrowCircleDown : FontAwesomeIcon.ArrowCircleUp, sticky ? "Disable Preferred Permissions" : "Enable Preferred Permissions", _menuWidth, true))
        {
            permissions.SetSticky(!sticky);
            _ = _apiController.UserSetPairPermissions(new(_pair.UserData, permissions));
        }
        AttachTooltip("tt_preferred", "Preferred permissions means that this pair will not" + Environment.NewLine + "be affected by any syncshell permission changes through you.", 62f);

        DrawPermissionToggle(PermissionKind.Sounds, permissions.IsDisableSounds(), FontAwesomeIcon.VolumeUp, FontAwesomeIcon.VolumeMute, "Enable sound sync", "Disable sound sync", "tt_sounds", "Changes sound sync permissions with this user.");
        DrawPermissionToggle(PermissionKind.Animations, permissions.IsDisableAnimations(), FontAwesomeIcon.Running, FontAwesomeIcon.Stop, "Enable animation sync", "Disable animation sync", "tt_anims", "Changes animation sync permissions with this user.");
        DrawPermissionToggle(PermissionKind.Vfx, permissions.IsDisableVFX(), FontAwesomeIcon.Sun, FontAwesomeIcon.Circle, "Enable VFX sync", "Disable VFX sync", "tt_vfx", "Changes VFX sync permissions with this user.");
    }

    private void DrawPermissionToggle(
        PermissionKind kind,
        bool disabled,
        FontAwesomeIcon enabledIcon,
        FontAwesomeIcon disabledIcon,
        string enabledText,
        string disabledText,
        string tooltipId,
        string tooltipText)
    {
        if (_uiSharedService.IconTextButton(disabled ? enabledIcon : disabledIcon, disabled ? enabledText : disabledText, _menuWidth, true))
        {
            var permissions = _pair.UserPair!.OwnPermissions;
            SetPairPermission(ref permissions, kind, !disabled);
            _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(_pair.UserData, permissions));
        }

        var individualText = !_pair.IsDirectlyPaired && _apiController.DefaultPermissions!.IndividualIsSticky
            ? Environment.NewLine + Environment.NewLine + "Note: changing this permission will turn the permissions for this" +
              Environment.NewLine + "user to preferred permissions. You can change this behavior" +
              Environment.NewLine + "in the permission settings."
            : string.Empty;

        AttachTooltip(tooltipId, tooltipText + individualText, 70f);
    }

    private void DrawLocationSharingMenu()
        => DrawLocationSharingMenu(() => [_pair.UserData.UID]);

    private void DrawLocationSharingMenu(Func<List<string>> resolveUsers)
    {
        ImGui.SetCursorPosX(10f);
        _uiSharedService.IconText(FontAwesomeIcon.Globe);
        ImGui.SameLine();
        if (!ImGui.BeginMenu("Toggle Location sharing"))
        {
            return;
        }

        if (ImGui.MenuItem("Share for 30 Mins"))
            _ = ToggleLocationSharing(resolveUsers(), DateTimeOffset.UtcNow.AddMinutes(30));
        if (ImGui.MenuItem("Share for 1 Hour"))
            _ = ToggleLocationSharing(resolveUsers(), DateTimeOffset.UtcNow.AddHours(1));
        if (ImGui.MenuItem("Share for 3 Hours"))
            _ = ToggleLocationSharing(resolveUsers(), DateTimeOffset.UtcNow.AddHours(3));
        if (ImGui.MenuItem("Share until manually stop"))
            _ = ToggleLocationSharing(resolveUsers(), DateTimeOffset.MaxValue);

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);

        if (ImGui.MenuItem("Stop Sharing"))
            _ = ToggleLocationSharing(resolveUsers(), DateTimeOffset.MinValue);

        ImGui.EndMenu();
    }

    private async Task ToggleLocationSharing(List<string> users, DateTimeOffset expireAt)
    {
        var updated = await _apiController.ToggleLocationSharing(new LocationSharingToggleDto(users, expireAt)).ConfigureAwait(false);
        if (updated)
        {
            _locationShareService.UpdateSharingStatus(users, expireAt);
        }
    }

    private void DrawPairSpecificActions()
    {
        using var idScope = ImRaii.PushId(_pair.UserData.UID);

        ImGui.TextUnformatted("Individual Pair Functions");
        DrawIntonerPairAction();
        var display = _pair.UserData.AliasOrUID;
        if (_pair.IndividualPairStatus != IndividualPairStatus.None)
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Folder, "Pair Groups", _menuWidth, true))
            {
                _selectTagForPairUi.Open(_pair);
            }
            AttachTooltip("tt_pair_groups", "Choose pair groups for " + display, 40f);

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Unpair Permanently", _menuWidth, true) && UiSharedService.CtrlPressed())
            {
                _ = _apiController.UserRemovePair(new(_pair.UserData));
            }
            AttachTooltip("tt_unpair_perm", "Hold CTRL and click to unpair permanently from " + display, 50f);
        }
        else
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Plus, "Pair individually", _menuWidth, true))
            {
                _ = _apiController.UserAddPair(new(_pair.UserData));
            }
            AttachTooltip("tt_pair_individual", "Pair individually with " + display, 42f);
        }

        var groups = _entry.Groups;
        if (groups.Count == 0)
        {
            return;
        }

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        foreach (var group in groups)
        {
            var selfIsOwner = string.Equals(_apiController.UID, group.Owner.UID, StringComparison.Ordinal);
            var selfIsModerator = group.GroupUserInfo.IsModerator();
            if (!selfIsOwner && !selfIsModerator)
            {
                continue;
            }

            var userIsModerator = group.GroupPairUserInfos.TryGetValue(_pair.UserData.UID, out var modInfo) && modInfo.IsModerator();
            var userIsPinned = group.GroupPairUserInfos.TryGetValue(_pair.UserData.UID, out var info) && info.IsPinned();
            var groupNote = _serverConfigurationManager.GetNoteForGid(group.GID);
            var label = string.IsNullOrEmpty(groupNote) ? group.GroupAliasOrGID : $"{groupNote} ({group.GroupAliasOrGID})";

            if (ImGui.BeginMenu(label + " Moderation Functions"))
            {
                DrawPairSyncshellModeration(group, selfIsOwner, selfIsModerator, userIsPinned, userIsModerator);
                ImGui.EndMenu();
            }
        }
    }

    private void DrawIntonerPairAction()
    {
        var state = _entry.IntonerLayout;
        if (state is null || state.Summary is null && !state.ReceiveIntent)
            return;

        var canChange = IntonerLayoutReceiveIntentUi.CanToggle(state);
        var label = state.ReceiveIntent
            ? "Unsubscribe from Intoner layout"
            : "Subscribe to published Intoner layout";
        using (ImRaii.Disabled(!canChange))
        {
            if (_uiSharedService.IconTextButton(
                    state.ReceiveIntent ? FontAwesomeIcon.Unlink : FontAwesomeIcon.Cubes,
                    label,
                    _menuWidth,
                    true))
            {
                _ = _intonerLayouts.SetReceiveIntentAsync(
                    new(IntonerLayoutActivationKind.Pair, _pair.UserData.UID),
                    !state.ReceiveIntent);
                ImGui.CloseCurrentPopup();
            }
        }
        AttachIntonerTooltip("tt_intoner_pair", state);
    }

    private void DrawIntonerSyncshellAction(GroupFullInfoDto group)
    {
        var state = _intonerLayouts.GetSyncshell(group.GID);
        if (state is null || state.Summary is null && !state.ReceiveIntent)
            return;

        var canChange = IntonerLayoutReceiveIntentUi.CanToggle(state);
        var label = state.ReceiveIntent
            ? "Unsubscribe from Intoner layout"
            : "Subscribe to Intoner layout";
        using (ImRaii.Disabled(!canChange))
        {
            if (_uiSharedService.IconTextButton(
                    state.ReceiveIntent ? FontAwesomeIcon.Unlink : FontAwesomeIcon.Cubes,
                    label,
                    _menuWidth,
                    true))
            {
                _ = _intonerLayouts.SetReceiveIntentAsync(
                    new(IntonerLayoutActivationKind.Syncshell, group.GID),
                    !state.ReceiveIntent);
                ImGui.CloseCurrentPopup();
            }
        }
        AttachIntonerTooltip($"tt_intoner_syncshell_{group.GID}", state);
    }

    private void AttachIntonerTooltip(string id, IntonerLayoutUiState state)
    {
        var hovered = ImGui.IsItemHovered(
            ImGuiHoveredFlags.AllowWhenDisabled | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        if (!_uiSharedService.LightlessTooltipReady(id, hovered, delaySeconds: 0.05f))
            return;

        var action = IntonerLayoutReceiveIntentUi.FormatToggleAction(state, inputEnabled: true);
        UiSharedService.DrawLightlessTooltip(
            () => IntonerLayoutUiText.DrawTooltip(_uiSharedService, state, action));
    }

    private void DrawPairSyncshellModeration(GroupFullInfoDto group, bool selfIsOwner, bool selfIsModerator, bool userIsPinned, bool userIsModerator)
    {
        var showModeratorActions = selfIsOwner || (selfIsModerator && !userIsModerator);
        if (showModeratorActions)
        {
            ImGui.TextUnformatted("Syncshell Moderator Functions");

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Thumbtack, userIsPinned ? "Unpin user" : "Pin user", _menuWidth, true))
            {
                ImGui.CloseCurrentPopup();
                if (!group.GroupPairUserInfos.TryGetValue(_pair.UserData.UID, out var userInfo))
                    userInfo = GroupPairUserInfo.IsPinned;
                else
                    userInfo.SetPinned(!userInfo.IsPinned());

                _ = _apiController.GroupSetUserInfo(new GroupPairUserInfoDto(group.Group, _pair.UserData, userInfo));
            }
            AttachTooltip($"tt_syncshell_pin_{group.GID}_{_pair.UserData.UID}", "Pin this user to the Syncshell." + UiSharedService.TooltipSeparator + "Pinned users will not be deleted in case of a manually initiated Syncshell clean", 64f);

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Remove user", _menuWidth, true) && UiSharedService.CtrlPressed())
            {
                ImGui.CloseCurrentPopup();
                _ = _apiController.GroupRemoveUser(new(group.Group, _pair.UserData));
            }
            AttachTooltip($"tt_syncshell_remove_{group.GID}_{_pair.UserData.UID}", "Hold CTRL and click to remove user " + _pair.UserData.AliasOrUID + " from Syncshell", 60f);

            var banEnabled = UiSharedService.CtrlPressed();
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.UserSlash, banEnabled ? "Ban user" : "Ban user (Hold CTRL)", _menuWidth, true) && banEnabled)
            {
                _mediator.Publish(new OpenBanUserPopupMessage(_pair, group));
                ImGui.CloseCurrentPopup();
            }
            AttachTooltip($"tt_syncshell_ban_{group.GID}_{_pair.UserData.UID}", "Hold CTRL to ban user " + _pair.UserData.AliasOrUID + " from this Syncshell", 60f);
        }

        if (!selfIsOwner)
        {
            return;
        }

        if (showModeratorActions)
        {
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        }

        ImGui.TextUnformatted("Syncshell Owner Functions");

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.UserShield, userIsModerator ? "Demod user" : "Mod user", _menuWidth, true) && UiSharedService.CtrlPressed())
        {
            ImGui.CloseCurrentPopup();
            if (!group.GroupPairUserInfos.TryGetValue(_pair.UserData.UID, out var userInfo))
                userInfo = GroupPairUserInfo.IsModerator;
            else
                userInfo.SetModerator(!userInfo.IsModerator());

            _ = _apiController.GroupSetUserInfo(new GroupPairUserInfoDto(group.Group, _pair.UserData, userInfo));
        }
        AttachTooltip($"tt_syncshell_mod_{group.GID}_{_pair.UserData.UID}", "Hold CTRL to change the moderator status for " + _pair.UserData.AliasOrUID + UiSharedService.TooltipSeparator + "Moderators can kick, ban/unban, pin/unpin users and clear the Syncshell.", 66f);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Crown, "Transfer Ownership", _menuWidth, true) && UiSharedService.CtrlPressed() && UiSharedService.ShiftPressed())
        {
            ImGui.CloseCurrentPopup();
            _ = _apiController.GroupChangeOwnership(new(group.Group, _pair.UserData));
        }
        AttachTooltip($"tt_syncshell_transfer_{group.GID}_{_pair.UserData.UID}", "Hold CTRL and SHIFT and click to transfer ownership of this Syncshell to " + _pair.UserData.AliasOrUID + UiSharedService.TooltipSeparator + "WARNING: This action is irreversible.", 70f);
    }

    private void DrawSyncshellPermissionActions(GroupFullInfoDto group, float menuWidth)
    {
        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        ImGui.TextUnformatted("Permission Settings");

        var permissions = group.GroupUserPermissions;
        var soundsDisabled = permissions.IsDisableSounds();
        var animsDisabled = permissions.IsDisableAnimations();
        var vfxDisabled = permissions.IsDisableVFX();
        var showAlign =
            group.GroupPermissions.IsPreferDisableAnimations() != animsDisabled ||
            group.GroupPermissions.IsPreferDisableSounds() != soundsDisabled ||
            group.GroupPermissions.IsPreferDisableVFX() != vfxDisabled;

        if (showAlign && _uiSharedService.IconTextButton(FontAwesomeIcon.Check, "Align with suggested permissions", menuWidth, true))
        {
            permissions.SetDisableVFX(group.GroupPermissions.IsPreferDisableVFX());
            permissions.SetDisableSounds(group.GroupPermissions.IsPreferDisableSounds());
            permissions.SetDisableAnimations(group.GroupPermissions.IsPreferDisableAnimations());
            _ = _apiController.GroupChangeIndividualPermissionState(new(group.Group, new(_apiController.UID), permissions));
            ImGui.CloseCurrentPopup();
        }
        if (showAlign)
        {
            AttachTooltip($"tt_group_align_{group.GID}", "Sets your permissions to match this syncshell's suggested permissions.");
        }

        DrawSyncshellPermissionToggle(group, permissions, PermissionKind.Sounds, soundsDisabled, FontAwesomeIcon.VolumeUp, FontAwesomeIcon.VolumeOff, "Enable Sound Sync", "Disable Sound Sync", "tt_group_sound", "sound");
        DrawSyncshellPermissionToggle(group, permissions, PermissionKind.Animations, animsDisabled, FontAwesomeIcon.Running, FontAwesomeIcon.Stop, "Enable Animation Sync", "Disable Animation Sync", "tt_group_anim", "animation");
        DrawSyncshellPermissionToggle(group, permissions, PermissionKind.Vfx, vfxDisabled, FontAwesomeIcon.Sun, FontAwesomeIcon.Circle, "Enable VFX Sync", "Disable VFX Sync", "tt_group_vfx", "VFX");
    }

    private void DrawSyncshellPermissionToggle(
        GroupFullInfoDto group,
        GroupUserPreferredPermissions permissions,
        PermissionKind kind,
        bool disabled,
        FontAwesomeIcon enabledIcon,
        FontAwesomeIcon disabledIcon,
        string enabledText,
        string disabledText,
        string tooltipId,
        string permissionName)
    {
        if (_uiSharedService.IconTextButton(disabled ? enabledIcon : disabledIcon, disabled ? enabledText : disabledText, _menuWidth, true))
        {
            SetSyncshellPermission(ref permissions, kind, !disabled);
            _ = _apiController.GroupChangeIndividualPermissionState(new(group.Group, new(_apiController.UID), permissions));
            ImGui.CloseCurrentPopup();
        }

        AttachTooltip($"{tooltipId}_{group.GID}", disabled ? $"Enable {permissionName} sync for this syncshell." : $"Disable {permissionName} sync for this syncshell.");
    }

    private void DrawSyncshellAdminActions(GroupFullInfoDto group, float menuWidth)
    {
        var isOwner = string.Equals(group.OwnerUID, _apiController.UID, StringComparison.Ordinal);
        var isModerator = isOwner || group.GroupUserInfo.IsModerator();
        if (!isModerator)
        {
            return;
        }

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        ImGui.TextUnformatted("Syncshell Admin Functions");

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.UserEdit, "Open Profile Editor", menuWidth, true))
        {
            ImGui.CloseCurrentPopup();
            _mediator.Publish(new OpenGroupProfileEditorMessage(group));
        }
        AttachTooltip($"tt_group_editor_{group.GID}", "Open the syncshell profile editor.");

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Cog, "Open Admin Panel", menuWidth, true))
        {
            ImGui.CloseCurrentPopup();
            _mediator.Publish(new OpenSyncshellAdminPanel(group));
        }
        AttachTooltip($"tt_group_adminpanel_{group.GID}", "Open the syncshell admin panel.");
    }

    private void DrawLeaveSyncshellTooltip(GroupFullInfoDto group)
    {
        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        if (!_uiSharedService.LightlessTooltipReady($"tt_group_leave_{group.GID}", hovered, 0.15f))
        {
            return;
        }

        UiSharedService.DrawLightlessTooltip(() =>
        {
            ImGui.TextUnformatted("Hold CTRL and click to leave this Syncshell.");
            if (string.Equals(group.OwnerUID, _apiController.UID, StringComparison.Ordinal))
            {
                UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
                ImGui.TextUnformatted("WARNING: This action is irreversible.");
                ImGui.TextUnformatted("Leaving an owned Syncshell transfers ownership to a random member.");
            }
        });
    }

    private void StartPairAssetReprocess(bool textureOptimizationsEnabled, bool modelOptimizationsEnabled)
    {
        var data = _pair.LastReceivedCharacterData;
        if (data is not null)
        {
            _pairOptimizationService.StartPairAssetReprocess(_pair.UniqueIdent, data, textureOptimizationsEnabled, modelOptimizationsEnabled);
        }
    }

    private void RestorePairOriginalAssets(bool textureOptimizationsEnabled, bool modelOptimizationsEnabled)
    {
        var data = _pair.LastReceivedCharacterData;
        if (data is not null)
        {
            _pairOptimizationService.RestorePairOriginalAssets(_pair.UniqueIdent, data, textureOptimizationsEnabled, modelOptimizationsEnabled);
        }
    }

    private static void SetPairPermission(ref UserPermissions permissions, PermissionKind kind, bool disabled)
    {
        switch (kind)
        {
            case PermissionKind.Sounds:
                permissions.SetDisableSounds(disabled);
                break;
            case PermissionKind.Animations:
                permissions.SetDisableAnimations(disabled);
                break;
            case PermissionKind.Vfx:
                permissions.SetDisableVFX(disabled);
                break;
        }
    }

    private static void SetSyncshellPermission(ref GroupUserPreferredPermissions permissions, PermissionKind kind, bool disabled)
    {
        switch (kind)
        {
            case PermissionKind.Sounds:
                permissions.SetDisableSounds(disabled);
                break;
            case PermissionKind.Animations:
                permissions.SetDisableAnimations(disabled);
                break;
            case PermissionKind.Vfx:
                permissions.SetDisableVFX(disabled);
                break;
        }
    }

    private void AttachTooltip(string id, string text, float wrapEms = 52f)
        => _uiSharedService.AttachLightlessTextTooltip(
            id,
            ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem),
            text,
            delaySeconds: 0.05f,
            wrapEms: wrapEms);

    private static float CaptureMenuWidth(float fallback)
    {
        var width = ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X;
        return width > 0 ? width : fallback;
    }
}
