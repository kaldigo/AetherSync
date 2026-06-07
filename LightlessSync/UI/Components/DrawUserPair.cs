using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.User;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.Handlers;
using LightlessSync.UI.Models;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace LightlessSync.UI.Components;

public class DrawUserPair
{
    protected readonly ApiController _apiController;
    protected readonly IdDisplayHandler _displayHandler;
    protected readonly LightlessMediator _mediator;
    protected readonly List<GroupFullInfoDto> _syncedGroups;
    private readonly GroupFullInfoDto? _currentGroup;
    protected Pair? _pair;
    private PairUiEntry _uiEntry;
    protected PairDisplayEntry _displayEntry;
    private readonly string _id;
    private readonly SelectTagForPairUi _selectTagForPairUi;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly UiSharedService _uiSharedService;
    private readonly PlayerPerformanceConfigService _performanceConfigService;
    private readonly LightlessConfigService _configService;
    private readonly LocationShareService _locationShareService;
    private readonly CharaDataManager _charaDataManager;
    private readonly PairOptimizationService _pairOptimizationService;
    private readonly BlacklistService _blacklistService;
    private readonly IpcCallerLifestream _lifestreamIpc;
    private float _menuWidth = -1;
    private bool _wasHovered = false;
    private TooltipSnapshot _tooltipSnapshot = TooltipSnapshot.Empty;
    private string _cachedTooltip = string.Empty;

    internal DrawUserPair(
        string id,
        PairUiEntry uiEntry,
        Pair? legacyPair,
        GroupFullInfoDto? currentGroup,
        ApiController apiController,
        IdDisplayHandler uIDDisplayHandler,
        LightlessMediator lightlessMediator,
        SelectTagForPairUi selectTagForPairUi,
        ServerConfigurationManager serverConfigurationManager,
        UiSharedService uiSharedService,
        PlayerPerformanceConfigService performanceConfigService,
        LightlessConfigService configService,
        LocationShareService locationShareService,
        CharaDataManager charaDataManager,
        PairOptimizationService pairOptimizationService,
        IpcCallerLifestream lifestreamIpc,
        BlacklistService blacklistService)
    {
        _id = id;
        _uiEntry = uiEntry;
        _displayEntry = uiEntry.DisplayEntry;
        _pair = legacyPair ?? throw new ArgumentNullException(nameof(legacyPair));
        _syncedGroups = [.. uiEntry.DisplayEntry.Groups];
        _currentGroup = currentGroup;
        _apiController = apiController;
        _displayHandler = uIDDisplayHandler;
        _mediator = lightlessMediator;
        _selectTagForPairUi = selectTagForPairUi;
        _serverConfigurationManager = serverConfigurationManager;
        _uiSharedService = uiSharedService;
        _performanceConfigService = performanceConfigService;
        _configService = configService;
        _locationShareService = locationShareService;
        _charaDataManager = charaDataManager;
        _pairOptimizationService = pairOptimizationService;
        _lifestreamIpc = lifestreamIpc;
        _blacklistService = blacklistService;
    }

    public PairDisplayEntry DisplayEntry => _displayEntry;
    public PairUiEntry UiEntry => _uiEntry;

    public void UpdateDisplayEntry(PairUiEntry entry)
    {
        _uiEntry = entry;
        _displayEntry = entry.DisplayEntry;
        _syncedGroups.Clear();
        _syncedGroups.AddRange(entry.DisplayEntry.Groups);
    }

    public Pair Pair => _pair;
    public UserFullPairDto UserPair => _pair.UserPair!;

    public void DrawPairedClient()
    {
        using var id = ImRaii.PushId(GetType() + _id);
        var color = ImRaii.PushColor(ImGuiCol.ChildBg, ImGui.GetColorU32(ImGuiCol.FrameBgHovered), _wasHovered);
        using (ImRaii.Child(GetType() + _id, new Vector2(UiSharedService.GetWindowContentRegionWidth() - ImGui.GetCursorPosX(), ImGui.GetFrameHeight())))
        {
            DrawLeftSide();
            ImGui.SameLine();
            var posX = ImGui.GetCursorPosX();
            var rightSide = DrawRightSide();
            DrawName(posX, rightSide);
        }
        _wasHovered = ImGui.IsItemHovered();
        if (_wasHovered)
        {
            Selune.RegisterHighlight(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), spanFullWidth: true);
        }
        color.Dispose();
    }

    private void DrawCommonClientMenu()
    {
        void ToolTip(string id, string text, float wrapEms = 52f)
        {
            var hovered = ImGui.IsItemHovered(
                ImGuiHoveredFlags.AllowWhenDisabled |
                ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);

            _uiSharedService.AttachLightlessTextTooltip(id, hovered, text, delaySeconds: 0.05f, wrapEms: wrapEms);
        }

        if (!_pair.IsPaused)
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.User, "Open Profile", _menuWidth, true))
            {
                _displayHandler.OpenProfile(_pair);
                ImGui.CloseCurrentPopup();
            }
            ToolTip("tt_open_profile", "Opens the profile for this user in a new window", 46f);
        }

        if (_pair.IsVisible)
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Sync, "Reload last data", _menuWidth, true))
            {
                _pair.ApplyLastReceivedData(forced: true);
                ImGui.CloseCurrentPopup();
            }
            ToolTip("tt_reload_last", "This reapplies the last received character data to this character", 56f);
        }

        var isPaused = _pair.UserPair!.OwnPermissions.IsPaused();
        if (!isPaused)
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Pause, "Toggle Pause State", _menuWidth, true))
            {
                _ = _apiController.PauseAsync(_pair.UserData);
                ImGui.CloseCurrentPopup();
            }
            ToolTip("tt_pause", "Pauses syncing with this user.", 44f);
        }
        else
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Play, "Toggle Unpause State", _menuWidth, true))
            {
                _ = _apiController.UnpauseAsync(_pair.UserData);
                ImGui.CloseCurrentPopup();
            }
            ToolTip("tt_unpause", "Resumes syncing with this user.", 44f);
        }

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.PlayCircle, "Cycle pause state", _menuWidth, true))
        {
            _ = _apiController.CyclePauseAsync(_pair);
            ImGui.CloseCurrentPopup();
        }
		if (_uiSharedService.IconTextButton(FontAwesomeIcon.Truck, "Blacklist Pair", _menuWidth, true))
		{
			_ = _blacklistService.BlockAsync(_pair.UserData.UID);
			ImGui.CloseCurrentPopup();
		}
		ToolTip("tt_blacklist_pair", "Blacklists the pair from being paired completely", 48f);


		UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
		var performanceConfig = _performanceConfigService.Current;
        var textureOptimizationsEnabled = PairOptimizationService.IsTextureOptimizationEnabled(performanceConfig);
        var modelOptimizationsEnabled = performanceConfig.EnableModelDecimation;
        var optimizationsEnabled = textureOptimizationsEnabled || modelOptimizationsEnabled;
        ImGui.TextUnformatted("Optimization Functions");

        var hasCachedData = _pair.LastReceivedCharacterData is not null;
        using (ImRaii.Disabled(!hasCachedData || !optimizationsEnabled))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.CompressArrowsAlt, "Reprocess downloaded assets", _menuWidth, true))
            {
                StartPairAssetReprocess(textureOptimizationsEnabled, modelOptimizationsEnabled);
                ImGui.CloseCurrentPopup();
            }
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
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
                ImGui.TextUnformatted("Runs the current optimization settings on already downloaded assets for this pair.");
                ImGui.Separator();
                _uiSharedService.IconText(FontAwesomeIcon.InfoCircle, UIColors.Get("LightlessGreen"));
                ImGui.SameLine();
                ImGui.TextColored(UIColors.Get("LightlessGreen"), "Originals are preserved when reprocessing.");
            }
            else
            {
                ImGui.TextUnformatted("Runs the current optimization settings on already downloaded assets for this pair.");
                ImGui.Separator();
                _uiSharedService.IconText(FontAwesomeIcon.InfoCircle, UIColors.Get("LightlessGreen"));
                ImGui.SameLine();
                ImGui.TextColored(UIColors.Get("LightlessGreen"), "Originals are preserved when reprocessing.");
            }
        }

        var restoreDisabled = !hasCachedData || !optimizationsEnabled;
        using (ImRaii.Disabled(restoreDisabled))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Undo, "Use original assets", _menuWidth, true))
            {
                RestorePairOriginalAssets(textureOptimizationsEnabled, modelOptimizationsEnabled);
                ImGui.CloseCurrentPopup();
            }
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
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
            ImGui.TextUnformatted("Stops using processed copies for this pair and reapplies the original assets.");
            ImGui.Separator();
            _uiSharedService.IconText(FontAwesomeIcon.InfoCircle, UIColors.Get("LightlessGreen"));
            ImGui.SameLine();
            ImGui.TextColored(UIColors.Get("LightlessGreen"), "Missing originals are redownloaded automatically.");
            ImGui.Separator();
            _uiSharedService.IconText(FontAwesomeIcon.InfoCircle, UIColors.Get("LightlessGreen"));
            ImGui.SameLine();
            ImGui.TextColored(UIColors.Get("LightlessGreen"), "Shared processed files are kept when another pair still uses them.");
        }

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);

        ImGui.TextUnformatted("Pair Permission Functions");

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.WindowMaximize, "Open Permissions Window", _menuWidth, true))
        {
            _mediator.Publish(new OpenPermissionWindow(_pair));
            ImGui.CloseCurrentPopup();
        }
        ToolTip("tt_perm_window", "Opens the Permissions Window which allows you to manage multiple permissions at once.", 60f);

        var isSticky = _pair.UserPair!.OwnPermissions.IsSticky();
        string stickyText = isSticky ? "Disable Preferred Permissions" : "Enable Preferred Permissions";
        var stickyIcon = isSticky ? FontAwesomeIcon.ArrowCircleDown : FontAwesomeIcon.ArrowCircleUp;

        if (_uiSharedService.IconTextButton(stickyIcon, stickyText, _menuWidth, true))
        {
            var permissions = _pair.UserPair.OwnPermissions;
            permissions.SetSticky(!isSticky);
            _ = _apiController.UserSetPairPermissions(new(_pair.UserData, permissions));
        }
        ToolTip("tt_preferred",
            "Preferred permissions means that this pair will not" + Environment.NewLine +
            "be affected by any syncshell permission changes through you.",
            62f);

        string individualText =
            Environment.NewLine + Environment.NewLine + "Note: changing this permission will turn the permissions for this" +
            Environment.NewLine + "user to preferred permissions. You can change this behavior" +
            Environment.NewLine + "in the permission settings.";

        bool individual = !_pair.IsDirectlyPaired && _apiController.DefaultPermissions!.IndividualIsSticky;

        var isDisableSounds = _pair.UserPair!.OwnPermissions.IsDisableSounds();
        string disableSoundsText = isDisableSounds ? "Enable sound sync" : "Disable sound sync";
        var disableSoundsIcon = isDisableSounds ? FontAwesomeIcon.VolumeUp : FontAwesomeIcon.VolumeMute;

        if (_uiSharedService.IconTextButton(disableSoundsIcon, disableSoundsText, _menuWidth, true))
        {
            var permissions = _pair.UserPair.OwnPermissions;
            permissions.SetDisableSounds(!isDisableSounds);
            _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(_pair.UserData, permissions));
        }
        ToolTip("tt_sounds", "Changes sound sync permissions with this user." + (individual ? individualText : string.Empty), 70f);

        var isDisableAnims = _pair.UserPair!.OwnPermissions.IsDisableAnimations();
        string disableAnimsText = isDisableAnims ? "Enable animation sync" : "Disable animation sync";
        var disableAnimsIcon = isDisableAnims ? FontAwesomeIcon.Running : FontAwesomeIcon.Stop;

        if (_uiSharedService.IconTextButton(disableAnimsIcon, disableAnimsText, _menuWidth, true))
        {
            var permissions = _pair.UserPair.OwnPermissions;
            permissions.SetDisableAnimations(!isDisableAnims);
            _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(_pair.UserData, permissions));
        }
        ToolTip("tt_anims", "Changes animation sync permissions with this user." + (individual ? individualText : string.Empty), 70f);

        var isDisableVFX = _pair.UserPair!.OwnPermissions.IsDisableVFX();
        string disableVFXText = isDisableVFX ? "Enable VFX sync" : "Disable VFX sync";
        var disableVFXIcon = isDisableVFX ? FontAwesomeIcon.Sun : FontAwesomeIcon.Circle;

        if (_uiSharedService.IconTextButton(disableVFXIcon, disableVFXText, _menuWidth, true))
        {
            var permissions = _pair.UserPair.OwnPermissions;
            permissions.SetDisableVFX(!isDisableVFX);
            _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(_pair.UserData, permissions));
        }
        ToolTip("tt_vfx", "Changes VFX sync permissions with this user." + (individual ? individualText : string.Empty), 70f);

        ImGui.SetCursorPosX(10f);
        _uiSharedService.IconText(FontAwesomeIcon.Globe);
        ImGui.SameLine();
        if (ImGui.BeginMenu("Toggle Location sharing"))
        {
            if (ImGui.MenuItem("Share for 30 Mins"))
                _ = ToggleLocationSharing([_pair.UserData.UID], DateTimeOffset.UtcNow.AddMinutes(30));

            if (ImGui.MenuItem("Share for 1 Hour"))
                _ = ToggleLocationSharing([_pair.UserData.UID], DateTimeOffset.UtcNow.AddHours(1));

            if (ImGui.MenuItem("Share for 3 Hours"))
                _ = ToggleLocationSharing([_pair.UserData.UID], DateTimeOffset.UtcNow.AddHours(3));

            if (ImGui.MenuItem("Share until manually stop"))
                _ = ToggleLocationSharing([_pair.UserData.UID], DateTimeOffset.MaxValue);

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);

            if (ImGui.MenuItem("Stop Sharing"))
                _ = ToggleLocationSharing([_pair.UserData.UID], DateTimeOffset.MinValue);

            ImGui.EndMenu();
        }
    }

    private async Task ToggleLocationSharing(List<string> users, DateTimeOffset expireAt)
    {
        var updated = await _apiController.ToggleLocationSharing(new LocationSharingToggleDto(users,  expireAt)).ConfigureAwait(false);
        if (updated)
        {
            _locationShareService.UpdateSharingStatus(users, expireAt);
        }
    }

    private void DrawIndividualMenu()
    {
        using var idScope = ImRaii.PushId(_pair.UserData.UID);

        ImGui.TextUnformatted("Individual Pair Functions");
        var entryUID = _pair.UserData.AliasOrUID;

        if (_pair.IndividualPairStatus != IndividualPairStatus.None)
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Folder, "Pair Groups", _menuWidth, true))
                _selectTagForPairUi.Open(_pair);

            var groupsHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            _uiSharedService.AttachLightlessTextTooltip("tt_pair_groups", groupsHovered, "Choose pair groups for " + entryUID, delaySeconds: 0.05f, wrapEms: 40f);

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Unpair Permanently", _menuWidth, true) && UiSharedService.CtrlPressed())
            {
                _ = _apiController.UserRemovePair(new(_pair.UserData));
            }

            var unpairHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            _uiSharedService.AttachLightlessTextTooltip("tt_unpair_perm", unpairHovered, "Hold CTRL and click to unpair permanently from " + entryUID, delaySeconds: 0.05f, wrapEms: 50f);
        }
        else
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Plus, "Pair individually", _menuWidth, true))
                _ = _apiController.UserAddPair(new(_pair.UserData));

            var pairHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            _uiSharedService.AttachLightlessTextTooltip("tt_pair_individual", pairHovered, "Pair individually with " + entryUID, delaySeconds: 0.05f, wrapEms: 42f);
        }
    }

    private void DrawLeftSide()
    {
        ImGui.AlignTextToFramePadding();
        
        if (_pair == null)
        {
            return;
        }

        var ownPaused = _pair.UserPair!.OwnPermissions.IsPaused();
        var otherPaused = _pair.UserPair!.OtherPermissions.IsPaused();
        var maskAsOffline = otherPaused && !ownPaused;
        var displayPaused = ownPaused;
        var displayOnline = _pair.IsOnline && !maskAsOffline;
        var displayVisible = _pair.IsVisible && !maskAsOffline;

        if (displayPaused)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow"));
            _uiSharedService.IconText(FontAwesomeIcon.PauseCircle);
        }
        else if (!displayOnline)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("DimRed"));
            _uiSharedService.IconText(_pair.IndividualPairStatus == API.Data.Enum.IndividualPairStatus.OneSided
                ? FontAwesomeIcon.ArrowsLeftRight
                : (_pair.IndividualPairStatus == API.Data.Enum.IndividualPairStatus.Bidirectional
                    ? FontAwesomeIcon.User : FontAwesomeIcon.Users));
        }
        else if (displayVisible)
        {
            if (_configService.Current.ShowVisiblePairsGreenEye)
            {
                _uiSharedService.IconText(FontAwesomeIcon.Eye, UIColors.Get("LightlessGreen"));
            }
            else
            {
                _uiSharedService.IconText(FontAwesomeIcon.Eye, UIColors.Get("LightlessBlue"));
            }

            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem | ImGuiHoveredFlags.AllowWhenOverlapped | ImGuiHoveredFlags.AllowWhenDisabled))
            {
                _mediator.Publish(new PairFocusCharacterMessage(_pair));
            }
            if (ImGui.IsItemClicked())
            {
                _mediator.Publish(new TargetPairMessage(_pair));
            }
        }
        else
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("PairBlue"));
            _uiSharedService.IconText(_pair.IndividualPairStatus == IndividualPairStatus.Bidirectional
                ? FontAwesomeIcon.User : FontAwesomeIcon.Users);
        }

        var stateHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        if (stateHovered)
        {
            _uiSharedService.AttachLightlessTextTooltip("tt_pair_state", true, GetUserTooltip(), delaySeconds: 0.10f, wrapEms: 58f);
        }

        if (_performanceConfigService.Current.ShowPerformanceIndicator
            && !_performanceConfigService.Current.UIDsToIgnore
                .Exists(uid => string.Equals(uid, UserPair.User.Alias, StringComparison.Ordinal) || string.Equals(uid, UserPair.User.UID, StringComparison.Ordinal))
            && ((_performanceConfigService.Current.VRAMSizeWarningThresholdMiB > 0 && _performanceConfigService.Current.VRAMSizeWarningThresholdMiB * 1024 * 1024 < _pair.LastAppliedApproximateVRAMBytes)
                || (_performanceConfigService.Current.TrisWarningThresholdThousands > 0 && _performanceConfigService.Current.TrisWarningThresholdThousands * 1000 < _pair.LastAppliedDataTris))
            && (!_pair.UserPair.OwnPermissions.IsSticky()
                || _performanceConfigService.Current.WarnOnPreferredPermissionsExceedingThresholds))
        {
            ImGui.SameLine();

            _uiSharedService.IconText(FontAwesomeIcon.ExclamationTriangle, UIColors.Get("LightlessYellow"));

            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                string userWarningText = "WARNING: This user exceeds one or more of your defined thresholds:" + UiSharedService.TooltipSeparator;
                bool shownVram = false;
                if (_performanceConfigService.Current.VRAMSizeWarningThresholdMiB > 0
                    && _performanceConfigService.Current.VRAMSizeWarningThresholdMiB * 1024 * 1024 < _pair.LastAppliedApproximateVRAMBytes)
                {
                    shownVram = true;
                    userWarningText += $"Approx. VRAM Usage: Used: {UiSharedService.ByteToString(_pair.LastAppliedApproximateVRAMBytes)}, Threshold: {_performanceConfigService.Current.VRAMSizeWarningThresholdMiB} MiB";
                }
                if (_performanceConfigService.Current.TrisWarningThresholdThousands > 0
                    && _performanceConfigService.Current.TrisWarningThresholdThousands * 1024 < _pair.LastAppliedDataTris)
                {
                    if (shownVram) userWarningText += Environment.NewLine;
                    userWarningText += $"Approx. Triangle count: Used: {_pair.LastAppliedDataTris}, Threshold: {_performanceConfigService.Current.TrisWarningThresholdThousands * 1000}";
                }

                var warnHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
                _uiSharedService.AttachLightlessTextTooltip("tt_pair_warn", warnHovered, userWarningText, delaySeconds: 0.10f, wrapEms: 60f);
            }
        }

        ImGui.SameLine();

        if (_pair.UserData.IsAdmin || _pair.UserData.IsModerator)
        {
            ImGui.SameLine();

            var iconId = _pair.UserData.IsAdmin ? 67 : 68;
            var colorKey = _pair.UserData.IsAdmin ? "LightlessAdminText" : "LightlessModeratorText";
            var roleColor = UIColors.Get(colorKey);

            var iconPos = ImGui.GetCursorScreenPos();
            SeStringUtils.RenderIconWithHitbox(iconId, iconPos);

            var roleHovered = ImGui.IsItemHovered();
            if (roleHovered && _uiSharedService.LightlessTooltipReady("tt_role", true, 0.05f))
            {
                UiSharedService.DrawLightlessTooltip(() =>
                {
                    using (ImRaii.PushColor(ImGuiCol.Text, roleColor))
                    {
                        ImGui.TextUnformatted(_pair.UserData.IsAdmin
                            ? "Official Lightless Developer"
                            : "Official Lightless Moderator");
                    }
                });
            }
        }

    }

    private void DrawName(float leftSide, float rightSide)
    {
        _displayHandler.DrawPairText(_id, _pair, leftSide, () => rightSide - leftSide);
    }

    private string GetUserTooltip()
    {
        List<string>? groupDisplays = null;
        if (_syncedGroups.Count > 0)
        {
            groupDisplays = new List<string>(_syncedGroups.Count);
            foreach (var group in _syncedGroups)
            {
                var groupNote = _serverConfigurationManager.GetNoteForGid(group.GID);
                groupDisplays.Add(string.IsNullOrEmpty(groupNote) ? group.GroupAliasOrGID : $"{groupNote} ({group.GroupAliasOrGID})");
            }
        }

        var ownPaused = _pair.UserPair!.OwnPermissions.IsPaused();
        var otherPaused = _pair.UserPair!.OtherPermissions.IsPaused();
        var maskAsOffline = otherPaused && !ownPaused;
        var displayPaused = ownPaused;
        var displayOnline = _pair.IsOnline && !maskAsOffline;
        var displayVisible = _pair.IsVisible && !maskAsOffline;

        var snapshot = new TooltipSnapshot(
            displayPaused,
            displayOnline,
            displayVisible,
            _pair.IndividualPairStatus,
            _pair.UserData.AliasOrUID,
            _pair.PlayerName ?? string.Empty,
            _pair.LastAppliedDataBytes,
            _pair.LastAppliedApproximateVRAMBytes,
            _pair.LastAppliedApproximateEffectiveVRAMBytes,
            _pair.LastAppliedDataTris,
            _pair.LastAppliedApproximateEffectiveTris,
            _pair.IsPaired,
            groupDisplays is null ? ImmutableArray<string>.Empty : ImmutableArray.CreateRange(groupDisplays));

        if (!_tooltipSnapshot.Equals(snapshot))
        {
            _cachedTooltip = BuildTooltip(snapshot);
            _tooltipSnapshot = snapshot;
        }

        return _cachedTooltip;
    }

    private static string BuildTooltip(in TooltipSnapshot snapshot)
    {
        var builder = new StringBuilder(256);
        static string FormatTriangles(long count) =>
            count > 1000 ? (count / 1000d).ToString("0.0'k'") : count.ToString();

        if (snapshot.IsPaused)
        {
            builder.Append(snapshot.AliasOrUid);
            builder.Append(" is paused");
        }
        else if (!snapshot.IsOnline)
        {
            builder.Append(snapshot.AliasOrUid);
            builder.Append(" is offline");
        }
        else if (snapshot.IsVisible)
        {
            builder.Append(snapshot.AliasOrUid);
            builder.Append(" is visible: ");
            builder.Append(snapshot.PlayerName);
            builder.Append(Environment.NewLine);
            builder.Append("Click to target this player");
        }
        else
        {
            builder.Append(snapshot.AliasOrUid);
            builder.Append(" is online");
        }

        if (snapshot.PairStatus == IndividualPairStatus.OneSided)
        {
            builder.Append(UiSharedService.TooltipSeparator);
            builder.Append("User has not added you back");
        }
        else if (snapshot.PairStatus == IndividualPairStatus.Bidirectional)
        {
            builder.Append(UiSharedService.TooltipSeparator);
            builder.Append("You are directly Paired");
        }

        if (snapshot.LastAppliedDataBytes >= 0)
        {
            builder.Append(UiSharedService.TooltipSeparator);
            if (!snapshot.IsPaired)
            {
                builder.Append("(Last) ");
            }
            builder.Append("Mods Info");
            builder.Append(Environment.NewLine);
            builder.Append("Files Size: ");
            builder.Append(UiSharedService.ByteToString(snapshot.LastAppliedDataBytes, true));

            if (snapshot.LastAppliedApproximateVRAMBytes >= 0)
            {
                builder.Append(Environment.NewLine);
                builder.Append("Approx. VRAM Usage: ");
                var originalText = UiSharedService.ByteToString(snapshot.LastAppliedApproximateVRAMBytes, true);
                builder.Append(originalText);
                if (snapshot.LastAppliedApproximateEffectiveVRAMBytes >= 0)
                {
                    builder.Append(" (Effective: ");
                    builder.Append(UiSharedService.ByteToString(snapshot.LastAppliedApproximateEffectiveVRAMBytes, true));
                    builder.Append(')');
                }
            }

            if (snapshot.LastAppliedDataTris >= 0)
            {
                builder.Append(Environment.NewLine);
                builder.Append("Approx. Triangle Count (excl. Vanilla): ");
                builder.Append(FormatTriangles(snapshot.LastAppliedDataTris));
                if (snapshot.LastAppliedApproximateEffectiveTris >= 0)
                {
                    builder.Append(" (Effective: ");
                    builder.Append(FormatTriangles(snapshot.LastAppliedApproximateEffectiveTris));
                    builder.Append(')');
                }
            }
        }

        if (!snapshot.GroupDisplays.IsEmpty)
        {
            builder.Append(UiSharedService.TooltipSeparator);
            for (int i = 0; i < snapshot.GroupDisplays.Length; i++)
            {
                if (i > 0)
                {
                    builder.Append(Environment.NewLine);
                }
                builder.Append("Paired through ");
                builder.Append(snapshot.GroupDisplays[i]);
            }
        }

        return builder.ToString();
    }

    private readonly record struct TooltipSnapshot(
        bool IsPaused,
        bool IsOnline,
        bool IsVisible,
        IndividualPairStatus PairStatus,
        string AliasOrUid,
        string PlayerName,
        long LastAppliedDataBytes,
        long LastAppliedApproximateVRAMBytes,
        long LastAppliedApproximateEffectiveVRAMBytes,
        long LastAppliedDataTris,
        long LastAppliedApproximateEffectiveTris,
        bool IsPaired,
        ImmutableArray<string> GroupDisplays)
    {
        public static TooltipSnapshot Empty { get; } =
            new(false, false, false, IndividualPairStatus.None, string.Empty, string.Empty, -1, -1, -1, -1, -1, false, ImmutableArray<string>.Empty);
    }

    private void DrawPairedClientMenu()
    {
        DrawIndividualMenu();

        if (_syncedGroups.Any()) UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        foreach (var entry in _syncedGroups)
        {
            bool selfIsOwner = string.Equals(_apiController.UID, entry.Owner.UID, StringComparison.Ordinal);
            bool selfIsModerator = entry.GroupUserInfo.IsModerator();
            bool userIsModerator = entry.GroupPairUserInfos.TryGetValue(_pair.UserData.UID, out var modinfo) && modinfo.IsModerator();
            bool userIsPinned = entry.GroupPairUserInfos.TryGetValue(_pair.UserData.UID, out var info) && info.IsPinned();
            if (selfIsOwner || selfIsModerator)
            {
                var groupNote = _serverConfigurationManager.GetNoteForGid(entry.GID);
                var groupString = string.IsNullOrEmpty(groupNote) ? entry.GroupAliasOrGID : $"{groupNote} ({entry.GroupAliasOrGID})";

                if (ImGui.BeginMenu(groupString + " Moderation Functions"))
                {
                    DrawSyncshellMenu(entry, selfIsOwner, selfIsModerator, userIsPinned, userIsModerator);
                    ImGui.EndMenu();
                }
            }
        }
    }

    private float DrawRightSide()
    {
        var pauseIcon = _pair.UserPair!.OwnPermissions.IsPaused() ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause;
        var pauseButtonSize = _uiSharedService.GetIconButtonSize(pauseIcon);
        var barButtonSize = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.EllipsisV);
        var spacingX = ImGui.GetStyle().ItemSpacing.X;
        var windowEndX = ImGui.GetWindowContentRegionMin().X + UiSharedService.GetWindowContentRegionWidth();
        float currentRightSide = windowEndX - barButtonSize.X;

        ImGui.SameLine(currentRightSide);
        ImGui.AlignTextToFramePadding();
        if (_uiSharedService.IconButton(FontAwesomeIcon.EllipsisV))
        {
            ImGui.OpenPopup("User Flyout Menu");
        }
        DrawListIconButtonHighlight();

        currentRightSide -= (pauseButtonSize.X + spacingX);
        ImGui.SameLine(currentRightSide);
        if (_uiSharedService.IconButton(pauseIcon))
        {
            var perm = _pair.UserPair!.OwnPermissions;

            if (UiSharedService.CtrlPressed() && !perm.IsPaused())
            {
                perm.SetSticky(true);
            }
            perm.SetPaused(!perm.IsPaused());
            _ = _apiController.UserSetPairPermissions(new(_pair.UserData, perm));
        }
        DrawListIconButtonHighlight();

        var hovered = ImGui.IsItemHovered(
            ImGuiHoveredFlags.AllowWhenDisabled |
            ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);

        var tip = !_pair.UserPair!.OwnPermissions.IsPaused()
            ? ("Pause pairing with " + _pair.UserData.AliasOrUID
                + (_pair.UserPair!.OwnPermissions.IsSticky()
                    ? string.Empty
                    : UiSharedService.TooltipSeparator
                      + "Hold CTRL to enable preferred permissions while pausing."
                      + Environment.NewLine
                      + "This will leave this pair paused even if unpausing syncshells including this pair."))
            : "Resume pairing with " + _pair.UserData.AliasOrUID;

        _uiSharedService.AttachLightlessTextTooltip(
            $"tt_pair_pause_{_pair.UserData.UID}",
            hovered,
            tip,
            delaySeconds: 0.08f,
            wrapEms: 64f);

        if (_pair.IsPaired)
        {
            var individualSoundsDisabled = (_pair.UserPair?.OwnPermissions.IsDisableSounds() ?? false) || (_pair.UserPair?.OtherPermissions.IsDisableSounds() ?? false);
            var individualAnimDisabled = (_pair.UserPair?.OwnPermissions.IsDisableAnimations() ?? false) || (_pair.UserPair?.OtherPermissions.IsDisableAnimations() ?? false);
            var individualVFXDisabled = (_pair.UserPair?.OwnPermissions.IsDisableVFX() ?? false) || (_pair.UserPair?.OtherPermissions.IsDisableVFX() ?? false);
            var individualIsSticky = _pair.UserPair!.OwnPermissions.IsSticky();
            var individualIcon = individualIsSticky ? FontAwesomeIcon.ArrowCircleUp : FontAwesomeIcon.InfoCircle;
            
            var shareLocationIcon = FontAwesomeIcon.Globe;
            var location = _locationShareService.GetUserLocation(_pair.UserPair!.User.UID);
            var shareLocation = !string.IsNullOrEmpty(location);
            var expireAt = _locationShareService.GetSharingStatus(_pair.UserPair!.User.UID);
            var shareLocationToOther =  expireAt > DateTimeOffset.UtcNow;
            var shareColor = shareLocation switch
            {
                true when shareLocationToOther => UIColors.Get("LightlessGreen"),
                true when !shareLocationToOther => UIColors.Get("LightlessBlue"),
                _ => UIColors.Get("LightlessYellow"),
            };

            if (shareLocation || shareLocationToOther)
            {
                currentRightSide -= (_uiSharedService.GetIconSize(shareLocationIcon).X + spacingX);
                ImGui.SameLine(currentRightSide);
                using (ImRaii.PushColor(ImGuiCol.Text, shareColor, shareLocation || shareLocationToOther))
                    _uiSharedService.IconText(shareLocationIcon);

                var popupId = $"LocationPopup_{_pair.UserData.UID}";
                
                if (ImGui.IsItemClicked(ImGuiMouseButton.Left) && shareLocation && !string.IsNullOrEmpty(location)
                    && _lifestreamIpc.APIAvailable)
                {
                    ImGui.OpenPopup(popupId);
                }

                var locationHovered = ImGui.IsItemHovered();

                if (_uiSharedService.LightlessTooltipReady($"tt_loc_{_pair.UserData.UID}", locationHovered, 0.08f))
                {
                    UiSharedService.DrawLightlessTooltip(() =>
                    {
                        if (_pair.IsOnline)
                        {
                            if (shareLocation)
                            {
                                if (!string.IsNullOrEmpty(location))
                                {
                                    _uiSharedService.IconText(FontAwesomeIcon.LocationArrow);
                                    ImGui.SameLine();
                                    ImGui.TextUnformatted(location);
                                    if (_lifestreamIpc.APIAvailable)
                                    {
                                        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
                                        ImGui.TextUnformatted("Click to teleport to this location");
                                    }
                                }
                                else
                                {
                                    ImGui.TextUnformatted("Location info not updated, reconnect or wait for update.");
                                }
                            }
                            else
                            {
                                ImGui.TextUnformatted("NOT Sharing location with you. o(TヘTo)");
                            }
                        }
                        else
                        {
                            ImGui.TextUnformatted("User not online. (´･ω･`)?");
                        }
                        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);

                        if (shareLocationToOther)
                        {
                            ImGui.TextUnformatted("Sharing your location. ヾ(•ω•`)o");
                            if (expireAt != DateTimeOffset.MaxValue)
                            {
                                ImGui.TextUnformatted("Expires at " + expireAt.ToLocalTime().ToString("g"));
                            }
                        }
                        else
                        {
                            ImGui.TextUnformatted("NOT sharing your location. ￣へ￣");
                        }
                    });
                }

                if (ImGui.BeginPopup(popupId))
                {
                    var locationInfo = _locationShareService.GetLocationForLifestreamByUid(_pair.UserData.UID);
                    if (locationInfo != null)
                    {
                        var locationLi = locationInfo.Value;
                        var housingAddress = _locationShareService.GetAddressBookEntryByLocation(locationLi);
                        var mapAddress = _locationShareService.GetMapAddressByLocation(locationLi);
                        ImGui.TextUnformatted("Teleport to user?");
                        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
                        if (!_lifestreamIpc.APIAvailable)
                        {
                            ImGui.TextUnformatted("Lifestream IPC is not available. Please ensure Lifestream is enabled");
                        }
                        else if (housingAddress != null || mapAddress != null)
                        {
                            ImGui.TextUnformatted($"Go to {location}?");
                            ImGui.TextUnformatted($"NOTE: Teleporting to maps with multiple aetherytes or instances may not be accurate currently. (ie. Thavnair, Yanxia)");
                        }
                        else
                        {
                            ImGui.TextUnformatted("Lifestream cannot teleport here. If you are in a residential area, please make sure you're inside a plot.");
                        }
                        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
                        if (_lifestreamIpc.APIAvailable && (housingAddress != null || mapAddress != null))
                        {
                            if (locationLi.HouseId is not 0 && housingAddress != null)
                            {
                                if (ImGui.Button("Navigate"))
                                {
                                    _lifestreamIpc.GoToHousingAddress(housingAddress.Value);

                                    ImGui.CloseCurrentPopup();
                                }
                            }
                            else if (mapAddress != null && locationLi.HouseId is 0)
                            {
                                if (ImGui.Button("Navigate"))
                                {
                                    _lifestreamIpc.ExecuteLifestreamCommand(mapAddress);

                                    ImGui.CloseCurrentPopup();
                                }
                            }

                            ImGui.SameLine();
                        }
                        if (ImGui.Button("Close"))
                        {
                            ImGui.CloseCurrentPopup();
                        }
                        ImGui.EndPopup();
                    }
                }
            }

            var recentSoundActivity = _configService.Current.ShowRecentSoundActivityInPairList
                ? _pair.RecentSoundActivity
                : null;
            if (recentSoundActivity is not null)
            {
                var activityIcon = FontAwesomeIcon.VolumeUp;
                var activityColor = UIColors.Get("LightlessGreen");

                currentRightSide -= (_uiSharedService.GetIconSize(activityIcon).X + spacingX);
                ImGui.SameLine(currentRightSide);

                var alpha = recentSoundActivity.IsCurrentlyPlaying ? 1.0f : 0.85f;
                using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, alpha))
                    _uiSharedService.IconText(activityIcon, activityColor);

                var soundHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
                if (_uiSharedService.LightlessTooltipReady($"sound_activity_{_pair.UserData.UID}", soundHovered, 0.08f))
                {
                    UiSharedService.DrawLightlessTooltip(() => DrawRecentSoundTooltip(recentSoundActivity));
                }

                if (ImGui.IsItemClicked(ImGuiMouseButton.Left) && UiSharedService.CtrlPressed())
                {
                    DisableSoundSyncForPair();
                }
            }

            if (individualAnimDisabled || individualSoundsDisabled || individualVFXDisabled || individualIsSticky)
            {
                currentRightSide -= (_uiSharedService.GetIconSize(individualIcon).X + spacingX);

                ImGui.SameLine(currentRightSide);
                using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow"), individualAnimDisabled || individualSoundsDisabled || individualVFXDisabled))
                    _uiSharedService.IconText(individualIcon);
                var indivualPermHovered = ImGui.IsItemHovered();

                if (_uiSharedService.LightlessTooltipReady($"permissions_indiv_{_pair.UserData.UID}", indivualPermHovered, 0.08f))
                {
                    UiSharedService.DrawLightlessTooltip(() =>
                    {
                        ImGui.TextUnformatted("Individual User permissions");
                        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);

                        if (individualIsSticky)
                        {
                            _uiSharedService.IconText(individualIcon);
                            ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted("Preferred permissions enabled");
                            if (individualAnimDisabled || individualSoundsDisabled || individualVFXDisabled)
                                UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
                        }

                        if (individualSoundsDisabled)
                        {
                            var userSoundsText = "Sound sync";
                            _uiSharedService.IconText(FontAwesomeIcon.VolumeOff);
                            ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted(userSoundsText);
                            ImGui.NewLine();
                            ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted("You");
                            _uiSharedService.BooleanToColoredIcon(!_pair.UserPair!.OwnPermissions.IsDisableSounds());
                            ImGui.SameLine();
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted("They");
                            _uiSharedService.BooleanToColoredIcon(!_pair.UserPair!.OtherPermissions.IsDisableSounds());
                        }

                        if (individualAnimDisabled)
                        {
                            var userAnimText = "Animation sync";
                            _uiSharedService.IconText(FontAwesomeIcon.Stop);
                            ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted(userAnimText);
                            ImGui.NewLine();
                            ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted("You");
                            _uiSharedService.BooleanToColoredIcon(!_pair.UserPair!.OwnPermissions.IsDisableAnimations());
                            ImGui.SameLine();
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted("They");
                            _uiSharedService.BooleanToColoredIcon(!_pair.UserPair!.OtherPermissions.IsDisableAnimations());
                        }

                        if (individualVFXDisabled)
                        {
                            var userVFXText = "VFX sync";
                            _uiSharedService.IconText(FontAwesomeIcon.Circle);
                            ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted(userVFXText);
                            ImGui.NewLine();
                            ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted("You");
                            _uiSharedService.BooleanToColoredIcon(!_pair.UserPair!.OwnPermissions.IsDisableVFX());
                            ImGui.SameLine();
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted("They");
                            _uiSharedService.BooleanToColoredIcon(!_pair.UserPair!.OtherPermissions.IsDisableVFX());
                        }
                    });
                }
            }
        }

        if (_charaDataManager.SharedWithYouData.TryGetValue(_pair.UserData, out var sharedData))
        {
            currentRightSide -= (_uiSharedService.GetIconSize(FontAwesomeIcon.Running).X + (spacingX / 2f));
            ImGui.SameLine(currentRightSide);
            _uiSharedService.IconText(FontAwesomeIcon.Running);
            if (ImGui.IsItemClicked())
            {
                _mediator.Publish(new OpenCharaDataHubWithFilterMessage(_pair.UserData));
            }
            var managerHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            var managerTip = $"This user has shared {sharedData.Count} Character Data Sets with you."
                      + UiSharedService.TooltipSeparator
                      + "Click to open the Character Data Hub and show the entries.";

            _uiSharedService.AttachLightlessTextTooltip(
                $"tt_shared_chara_{_pair.UserData.UID}",
                managerHovered,
                managerTip,
                delaySeconds: 0.08f,
                wrapEms: 58f);
        }

        if (_currentGroup != null)
        {
            var icon = FontAwesomeIcon.None;
            var text = string.Empty;
            if (string.Equals(_currentGroup.OwnerUID, _pair.UserData.UID, StringComparison.Ordinal))
            {
                icon = FontAwesomeIcon.Crown;
                text = "User is owner of this syncshell";
            }
            else if (_currentGroup.GroupPairUserInfos.TryGetValue(_pair.UserData.UID, out var userinfo))
            {
                if (userinfo.IsModerator())
                {
                    icon = FontAwesomeIcon.UserShield;
                    text = "User is moderator in this syncshell";
                }
                else if (userinfo.IsPinned())
                {
                    icon = FontAwesomeIcon.Thumbtack;
                    text = "User is pinned in this syncshell";
                }
            }

            if (!string.IsNullOrEmpty(text))
            {
                currentRightSide -= (_uiSharedService.GetIconSize(icon).X + spacingX);
                ImGui.SameLine(currentRightSide);
                _uiSharedService.IconText(icon);

                var groupHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
                _uiSharedService.AttachLightlessTextTooltip(
                    $"tt_group_role_{_pair.UserData.UID}",
                    groupHovered,
                    text,
                    delaySeconds: 0.06f,
                    wrapEms: 52f);
            }
        }

        if (ImGui.BeginPopup("User Flyout Menu"))
        {
            using (ImRaii.PushId($"buttons-{_pair.UserData.UID}"))
            {
                ImGui.TextUnformatted("Common Pair Functions");
                DrawCommonClientMenu();
                UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
                DrawPairedClientMenu();
                if (_menuWidth <= 0)
                {
                    _menuWidth = ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X;
                }
            }

            ImGui.EndPopup();
        }

        return currentRightSide - spacingX;
    }

    private void DrawRecentSoundTooltip(PairSoundActivityInfo activity)
    {
        if (activity.IsCurrentlyPlaying)
        {
            ImGui.TextUnformatted("Currently playing");
        }
        else
        {
            ImGui.TextUnformatted($"Played {FormatRecentSoundAge(activity.LastObservedAtUtc)}");
        }

        var displayName = GetSoundActivityDisplayName(activity.GamePath);

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);

        if (!string.IsNullOrEmpty(displayName))
        {
            ImGui.TextUnformatted($"Sound: {displayName}");
        }

        ImGui.TextUnformatted($"Source: {GetSoundActivitySourceLabel(activity.SourceObjectKind)}");
        ImGui.TextUnformatted($"Played {activity.ObservedLoadCount.ToString(CultureInfo.InvariantCulture)} {(activity.ObservedLoadCount > 1 ? "times" : "time")}");

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        ImGui.TextUnformatted($"CTRL + Click to disable sound sync with {_pair?.UserData.AliasOrUID ?? "unknown"}");
    }

    private void DisableSoundSyncForPair()
    {
        if (_pair is null)
        {
            return;
        }

        var permissions = _pair.UserPair!.OwnPermissions;
        permissions.SetSticky(true);
        permissions.SetDisableSounds(true);
        _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(_pair.UserData, permissions));
        _pair.ClearRecentSoundActivity();
    }

    private static string GetSoundActivityDisplayName(string gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
        {
            return string.Empty;
        }

        var separatorIndex = gamePath.LastIndexOf('/');
        return separatorIndex >= 0 && separatorIndex + 1 < gamePath.Length
            ? gamePath[(separatorIndex + 1)..]
            : gamePath;
    }

    private static string GetSoundActivitySourceLabel(API.Data.Enum.ObjectKind objectKind)
        => objectKind switch
        {
            API.Data.Enum.ObjectKind.Player => "Player",
            API.Data.Enum.ObjectKind.Companion => "Companion",
            API.Data.Enum.ObjectKind.FashionAccessory => "Fashion Accessory",
            API.Data.Enum.ObjectKind.MinionOrMount => "Minion or Mount",
            API.Data.Enum.ObjectKind.Pet => "Pet",
            _ => objectKind.ToString(),
        };

    private static string FormatRecentSoundAge(DateTime observedAtUtc)
    {
        var delta = DateTime.UtcNow - observedAtUtc;
        if (delta <= TimeSpan.FromSeconds(2))
        {
            return "just now";
        }

        if (delta.TotalHours >= 1)
        {
            return $"{Math.Floor(delta.TotalHours).ToString(CultureInfo.InvariantCulture)}h {delta.Minutes:D2}m ago";
        }

        if (delta.TotalMinutes >= 1)
        {
            return $"{Math.Floor(delta.TotalMinutes).ToString(CultureInfo.InvariantCulture)}m {delta.Seconds:D2}s ago";
        }

        return $"{Math.Max(delta.Seconds, 1).ToString(CultureInfo.InvariantCulture)}s ago";
    }

    private void DrawListIconButtonHighlight()
    {
        var isActive = ImGui.IsItemActive();
        var isHovered = isActive || ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        if (isHovered)
        {
            Selune.RegisterHighlight(
                ImGui.GetItemRectMin(),
                ImGui.GetItemRectMax(),
                SeluneHighlightMode.Both,
                borderOnly: true,
                borderThicknessOverride: 4f,
                exactSize: true,
                clipToElement: true,
                roundingOverride: ImGui.GetStyle().FrameRounding,
                highlightColorOverride: isActive ? UIColors.Get("LightlessPurpleActive") : UIColors.Get("LightlessPurple"),
                highlightAlphaOverride: isActive ? 2.6f : 1.7f);
        }
    }

    private void StartPairAssetReprocess(bool textureOptimizationsEnabled, bool modelOptimizationsEnabled)
    {
        var data = _pair.LastReceivedCharacterData;
        if (data is null)
        {
            return;
        }
        _pairOptimizationService.StartPairAssetReprocess(_pair.UniqueIdent, data, textureOptimizationsEnabled, modelOptimizationsEnabled);
    }

    private void RestorePairOriginalAssets(bool textureOptimizationsEnabled, bool modelOptimizationsEnabled)
    {
        var data = _pair.LastReceivedCharacterData;
        if (data is null)
        {
            return;
        }
        _pairOptimizationService.RestorePairOriginalAssets(_pair.UniqueIdent, data, textureOptimizationsEnabled, modelOptimizationsEnabled);
    }

    private void DrawSyncshellMenu(GroupFullInfoDto group, bool selfIsOwner, bool selfIsModerator, bool userIsPinned, bool userIsModerator)
    {
        var showModeratorActions = selfIsOwner || (selfIsModerator && !userIsModerator);
        var showOwnerActions = selfIsOwner;

        void ToolTip(string stableId, string text, float wrapEms = 60f)
        {
            var hovered = ImGui.IsItemHovered(
                ImGuiHoveredFlags.AllowWhenDisabled |
                ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);

            _uiSharedService.AttachLightlessTextTooltip(
                stableId,
                hovered,
                text,
                delaySeconds: 0.06f,
                wrapEms: wrapEms);
        }

        if (showModeratorActions || showOwnerActions)
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);

        if (showModeratorActions)
        {
            ImGui.TextUnformatted("Syncshell Moderator Functions");

            var pinText = userIsPinned ? "Unpin user" : "Pin user";
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Thumbtack, pinText, _menuWidth, true))
            {
                ImGui.CloseCurrentPopup();
                if (!group.GroupPairUserInfos.TryGetValue(_pair.UserData.UID, out var userinfo))
                    userinfo = GroupPairUserInfo.IsPinned;
                else
                    userinfo.SetPinned(!userinfo.IsPinned());

                _ = _apiController.GroupSetUserInfo(new GroupPairUserInfoDto(group.Group, _pair.UserData, userinfo));
            }

            ToolTip($"tt_syncshell_pin_{group.GID}_{_pair.UserData.UID}",
                "Pin this user to the Syncshell."
                + UiSharedService.TooltipSeparator
                + "Pinned users will not be deleted in case of a manually initiated Syncshell clean",
                wrapEms: 64f);

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Remove user", _menuWidth, true) && UiSharedService.CtrlPressed())
            {
                ImGui.CloseCurrentPopup();
                _ = _apiController.GroupRemoveUser(new(group.Group, _pair.UserData));
            }

            ToolTip($"tt_syncshell_remove_{group.GID}_{_pair.UserData.UID}",
                "Hold CTRL and click to remove user " + _pair.UserData.AliasOrUID + " from Syncshell",
                wrapEms: 60f);

            var banEnabled = UiSharedService.CtrlPressed();
            var banLabel = banEnabled ? "Ban user" : "Ban user (Hold CTRL)";
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.UserSlash, banLabel, _menuWidth, true) && banEnabled)
            {
                _mediator.Publish(new OpenBanUserPopupMessage(_pair, group));
                ImGui.CloseCurrentPopup();
            }

            ToolTip($"tt_syncshell_ban_{group.GID}_{_pair.UserData.UID}",
                "Hold CTRL to ban user " + _pair.UserData.AliasOrUID + " from this Syncshell",
                wrapEms: 60f);

            if (showOwnerActions)
                UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        }

        if (showOwnerActions)
        {
            ImGui.TextUnformatted("Syncshell Owner Functions");

            string modText = userIsModerator ? "Demod user" : "Mod user";
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.UserShield, modText, _menuWidth, true) && UiSharedService.CtrlPressed())
            {
                ImGui.CloseCurrentPopup();
                if (!group.GroupPairUserInfos.TryGetValue(_pair.UserData.UID, out var userinfo))
                    userinfo = API.Data.Enum.GroupPairUserInfo.IsModerator;
                else
                    userinfo.SetModerator(!userinfo.IsModerator());

                _ = _apiController.GroupSetUserInfo(new GroupPairUserInfoDto(group.Group, _pair.UserData, userinfo));
            }

            ToolTip($"tt_syncshell_mod_{group.GID}_{_pair.UserData.UID}",
                "Hold CTRL to change the moderator status for " + _pair.UserData.AliasOrUID
                + UiSharedService.TooltipSeparator
                + "Moderators can kick, ban/unban, pin/unpin users and clear the Syncshell.",
                wrapEms: 66f);

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Crown, "Transfer Ownership", _menuWidth, true)
                && UiSharedService.CtrlPressed() && UiSharedService.ShiftPressed())
            {
                ImGui.CloseCurrentPopup();
                _ = _apiController.GroupChangeOwnership(new(group.Group, _pair.UserData));
            }

            ToolTip($"tt_syncshell_transfer_{group.GID}_{_pair.UserData.UID}",
                "Hold CTRL and SHIFT and click to transfer ownership of this Syncshell to " + _pair.UserData.AliasOrUID
                + UiSharedService.TooltipSeparator
                + "WARNING: This action is irreversible.",
                wrapEms: 70f);
        }
    }
}