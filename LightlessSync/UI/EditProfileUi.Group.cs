using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.Group;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Profiles;
using System.Numerics;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private void OpenGroupEditor(GroupFullInfoDto groupInfo)
    {
        if (_temporarilyHiddenForGpose)
            return;

        CloseProfileImageEditor();
        if (IsOpen)
            CloseCurrentProfilePreview();

        ResetGroupEditorState();
        _profileOpenVersion++;
        _mode = ProfileEditorMode.Group;
        _groupInfo = groupInfo;
        _descriptionEditorOpen = false;
        _selectedGroupTopSection = EditorTopSection.Profile;
        _selectedGroupProfileSection = ProfileSection.Preview;
        _groupColorsInitialized = false;
        _groupHousingInitialized = false;
        _groupWorldInitialized = false;
        _groupTimeInitialized = false;

        LightlessGroupProfileData profile = _lightlessProfileManager.GetLightlessGroupProfile(groupInfo.Group, allowNsfw: true);
        SyncGroupProfileState(profile);

        var scale = ImGuiHelpers.GlobalScale;
        var viewport = ImGui.GetMainViewport();
        ProfileEditorLayoutCoordinator.Enable(groupInfo.Group.GID);
        ProfileEditorLayoutCoordinator.EnsureAnchor(viewport.WorkPos, scale);
        Mediator.Publish(new GroupProfileOpenStandaloneMessage(groupInfo.Group));

        _editorSessionActive = true;
        IsOpen = true;
        _wasOpen = true;
    }

    private void ResetGroupEditorState()
    {
        _groupInfo = null;
        _descriptionEditorOpen = false;
        _groupIsNsfw = false;
        _groupIsDisabled = false;
        _groupServerIsNsfw = false;
        _groupServerIsDisabled = false;
        _groupColorsInitialized = false;
        _groupBackgroundEnabled = false;
        _groupAccentEnabled = false;
        _groupBackgroundColor = GetDefaultProfileBackgroundColor();
        _groupAccentColor = DefaultProfileAccentColor;
        _savedGroupColors = null;
        _groupHousingInitialized = false;
        _groupWorldInitialized = false;
        _groupTimeInitialized = false;
        _groupHousingEnabled = false;
        _groupHousingDistrict = ProfileHousingDistrict.Mist;
        _groupHousingWard = 1;
        _groupHousingPlot = 1;
        _groupHousingLocked = false;
        _savedGroupHousing = null;
        _groupWorldEnabled = false;
        _groupWorldDataCenterId = 0;
        _groupWorldId = 0;
        _savedGroupWorld = null;
        _groupTimeEnabled = false;
        _groupTimeOffsetMinutes = 0;
        _groupTimeUse24Hour = true;
        _groupPlayWindowEnabled = false;
        _groupPlayWindowStartMinutes = DefaultPlayWindowStartMinutes;
        _groupPlayWindowEndMinutes = DefaultPlayWindowEndMinutes;
        _groupTimeDaysEnabled = false;
        _groupTimeDaysMask = ProfileTimeInfo.AllDaysMask;
        _savedGroupTime = null;
        _groupProfileInitialized = false;
        _selectedGroupTopSection = EditorTopSection.Profile;
        _selectedGroupProfileSection = ProfileSection.Preview;
        _profileDescription = string.Empty;
        _descriptionText = string.Empty;
        _profileTagIds = Array.Empty<int>();
        _tagEditorSelection.Clear();
        _avatarTexture = null;
        _bannerTexture = null;
        _showProfileImageError = false;
        _showBannerImageError = false;
        _groupVisibilityInitialized = false;
    }

    private void DrawGroupEditor(float scale)
    {
        if (_groupInfo is null)
        {
            UiSharedService.TextWrapped("Open the Syncshell admin panel and choose a group to edit its profile.");
            return;
        }

        var viewport = ImGui.GetMainViewport();
        var linked = ProfileEditorLayoutCoordinator.IsActive(_groupInfo.Group.GID);

        if (linked)
        {
            ProfileEditorLayoutCoordinator.EnsureAnchor(viewport.WorkPos, scale);

            var desiredSize = ProfileEditorLayoutCoordinator.GetEditorSize(scale);
            if (!ProfileEditorLayoutCoordinator.NearlyEquals(ImGui.GetWindowSize(), desiredSize))
                ImGui.SetWindowSize(desiredSize, ImGuiCond.Always);

            var currentPos = ImGui.GetWindowPos();
            if (IsWindowBeingDragged())
                ProfileEditorLayoutCoordinator.UpdateAnchorFromEditor(currentPos, scale);

            var desiredPos = ProfileEditorLayoutCoordinator.GetEditorPosition(scale);
            if (!ProfileEditorLayoutCoordinator.NearlyEquals(currentPos, desiredPos))
                ImGui.SetWindowPos(desiredPos, ImGuiCond.Always);
        }
        else
        {
            var defaultProfilePos = viewport.WorkPos + new Vector2(50f, 70f) * scale;
            var defaultEditorPos = defaultProfilePos + ProfileEditorLayoutCoordinator.GetEditorOffset(scale);
            ImGui.SetWindowPos(defaultEditorPos, ImGuiCond.FirstUseEver);
        }

        LightlessGroupProfileData profile = _lightlessProfileManager.GetLightlessGroupProfile(_groupInfo.Group, allowNsfw: true);
        SyncGroupProfileState(profile);

        var accent = UIColors.Get("LightlessPurple");
        var accentBg = new Vector4(accent.X, accent.Y, accent.Z, 0.015f);
        var accentBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.07f);

        using var panelBg = ImRaii.PushColor(ImGuiCol.ChildBg, accentBg);
        using var panelBorder = ImRaii.PushColor(ImGuiCol.Border, accentBorder);
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f * scale))
        using (var canvas = ImRaii.Child("##GroupProfileEditorCanvas", -Vector2.One, true))
        {
            if (canvas)
            {
                DrawGroupMainSectionInterface(profile, scale);
            }
        }
    }

    private void DrawGroupMainSectionInterface(LightlessGroupProfileData profile, float scale)
    {
        var selected = _selectedGroupTopSection;
        UiSharedService.Tab("##GroupProfileEditorTopSections", GroupTopSectionOptions, ref selected);
        _selectedGroupTopSection = selected;

        if (_selectedGroupTopSection == EditorTopSection.Profile || _selectedGroupTopSection == EditorTopSection.Vanity)
            DrawSectionRowSeparator(scale);
        else
            ImGuiHelpers.ScaledDummy(6f);

        switch (_selectedGroupTopSection)
        {
            case EditorTopSection.Guidelines:
                DrawGroupGuidelinesSection(scale);
                break;
            case EditorTopSection.Profile:
                DrawGroupProfileSectionInterface(profile, scale);
                break;
            case EditorTopSection.Vanity:
                DrawGroupProfileSectionInterface(profile, scale);
                break;
        }
    }

    private void DrawGroupGuidelinesSection(float scale)
    {
        DrawSectionHeader("Guidelines", scale);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(1f, 1f));

        _uiSharedService.DrawNoteLine("# ", UIColors.Get("LightlessBlue"), "All users that are paired and unpaused with you will be able to see your profile pictures, tags and description.");
        _uiSharedService.DrawNoteLine("! ", UIColors.Get("LightlessYellow"), "Other users have the possibility to report this profile for breaking the rules.");
        _uiSharedService.DrawNoteLine("!!! ", UIColors.Get("DimRed"), "AVOID: Anything as profile image that can be considered highly illegal or obscene (bestiality, anything that could be considered a sexual act with a minor (that includes Lalafells), etc.)");
        _uiSharedService.DrawNoteLine("!!! ", UIColors.Get("DimRed"), "AVOID: Slurs of any kind in the description that can be considered highly offensive");
        _uiSharedService.DrawNoteLine("! ", UIColors.Get("LightlessYellow"), "In case of valid reports from other users this can lead to disabling the profile forever or terminating syncshell owner's Lightless account indefinitely.");
        _uiSharedService.DrawNoteLine("! ", UIColors.Get("LightlessYellow"), "Judgement of the profile validity from reports through staff is not up to debate and the decisions to disable the profile or your account permanent.");
        _uiSharedService.DrawNoteLine("! ", UIColors.Get("LightlessBlue"), "If the profile picture or profile description could be considered NSFW, enable the toggle in visibility settings.");

        ImGui.PopStyleVar();
    }

    private void DrawGroupProfileSectionInterface(LightlessGroupProfileData profile, float scale)
    {
        if (!DrawProfileAvailability(profile.State, scale))
            return;

        var section = _selectedGroupProfileSection;
        UiSharedService.Tab("##GroupProfileEditorProfileSections", ProfileSectionOptions, ref section);
        _selectedGroupProfileSection = section;

        ImGuiHelpers.ScaledDummy(6f);

        switch (_selectedGroupProfileSection)
        {
            case ProfileSection.Preview:
                DrawSectionHeader("Profile Preview", scale);
                DrawGroupProfileSnapshot(profile, scale);
                break;
            case ProfileSection.Media:
                DrawSectionHeader("Profile Image", scale);
                DrawGroupProfileImageControls();
                ImGui.Dummy(new Vector2(0f, 8f * scale));
                DrawSectionHeader("Profile Banner", scale);
                DrawGroupProfileBannerControls();
                break;
            case ProfileSection.Details:
                DrawSectionHeader("Profile Description", scale);
                DrawGroupProfileDescriptionEditor();
                ImGui.Dummy(new Vector2(0f, 8f * scale));
                DrawSectionHeader("Profile Tags", scale);
                DrawGroupProfileTagsEditor(scale);
                break;
            case ProfileSection.Style:
                DrawSectionHeader("Profile Colors", scale);
                if (_groupColorsInitialized)
                    DrawGroupProfileColorControls();
                break;
            case ProfileSection.Location:
                DrawSectionHeader("World/Server", scale);
                DrawGroupProfileWorldControls();
                ImGui.Dummy(new Vector2(0f, 8f * scale));
                DrawSectionHeader("Time Zone", scale);
                DrawGroupProfileTimeControls();
                ImGui.Dummy(new Vector2(0f, 8f * scale));
                DrawSectionHeader("House Address", scale);
                DrawGroupProfileHousingControls();
                break;
            case ProfileSection.Visibility:
                DrawSectionHeader("Visibility", scale);
                DrawGroupProfileVisibilityControls();
                break;
        }
    }

    private void DrawGroupProfileColorControls()
    {
        var scale = ImGuiHelpers.GlobalScale;
        DrawProfileColorControlsCore(
            "groupProfile",
            ref _groupBackgroundEnabled,
            ref _groupBackgroundColor,
            ref _groupAccentEnabled,
            ref _groupAccentColor,
            ref _savedGroupColors,
            SubmitGroupProfileColors,
            ApplyGroupProfileColorState,
            UpdateLiveGroupProfileColors,
            scale);
    }

    private async Task SubmitGroupProfileColors()
    {
        if (_groupInfo is null)
            return;

        string? backgroundHex = _groupBackgroundEnabled ? UIColors.RgbaToHex(_groupBackgroundColor) : null;
        string? accentHex = _groupAccentEnabled ? UIColors.RgbaToHex(_groupAccentColor) : null;
        var payloadBackground = _groupBackgroundEnabled ? backgroundHex : string.Empty;
        var payloadAccent = _groupAccentEnabled ? accentHex : string.Empty;
        GroupData group = _groupInfo.Group;

        await SubmitGroupUpdateAsync(
            group,
            new ProfileUpdate(Colors: new LightlessSync.API.Dto.Profile.ProfileColorsDto(payloadBackground, payloadAccent)),
            "update syncshell profile colors").ConfigureAwait(false);
    }

    private void UpdateLiveGroupProfileColors(bool backgroundEnabled, Vector4 backgroundColor, bool accentEnabled, Vector4 accentColor)
    {
        if (_groupInfo is null)
            return;

        string? backgroundHex = backgroundEnabled ? UIColors.RgbaToHex(backgroundColor) : null;
        string? accentHex = accentEnabled ? UIColors.RgbaToHex(accentColor) : null;
        _lightlessProfileManager.UpdateGroupProfileColors(_groupInfo.Group, backgroundHex, accentHex);
    }

    private void ApplyGroupProfileColorState(ProfileColorState? state)
    {
        if (state is null)
            return;

        _groupBackgroundEnabled = state.BackgroundEnabled;
        _groupBackgroundColor = state.BackgroundColor;
        _groupAccentEnabled = state.AccentEnabled;
        _groupAccentColor = state.AccentColor;
    }

    private void DrawGroupProfileHousingControls()
    {
        DrawHousingControlsCore(
            "group",
            ref _groupHousingEnabled,
            ref _groupHousingDistrict,
            ref _groupHousingWard,
            ref _groupHousingPlot,
            ref _groupHousingLocked,
            ref _savedGroupHousing,
            SubmitGroupHousingAddress,
            UpdateLiveGroupProfileHousingAddress,
            ImGuiHelpers.GlobalScale);
    }

    private void DrawGroupProfileWorldControls()
    {
        DrawWorldControlsCore(
            "group",
            ref _groupWorldEnabled,
            ref _groupWorldDataCenterId,
            ref _groupWorldId,
            ref _savedGroupWorld,
            SubmitGroupWorldInfo,
            UpdateLiveGroupProfileWorldInfo,
            ImGuiHelpers.GlobalScale);
    }

    private void DrawGroupProfileTimeControls()
    {
        DrawTimeControlsCore(
            "group",
            ref _groupTimeEnabled,
            ref _groupTimeOffsetMinutes,
            ref _groupTimeUse24Hour,
            ref _groupPlayWindowEnabled,
            ref _groupPlayWindowStartMinutes,
            ref _groupPlayWindowEndMinutes,
            ref _groupTimeDaysEnabled,
            ref _groupTimeDaysMask,
            ref _savedGroupTime,
            SubmitGroupTimeInfo,
            UpdateLiveGroupProfileTimeInfo,
            ImGuiHelpers.GlobalScale);
    }

    private void UpdateLiveGroupProfileHousingAddress(ProfileHousingAddress? address)
    {
        if (_groupInfo is null)
            return;

        _lightlessProfileManager.UpdateGroupProfileHousingAddress(_groupInfo.Group, address);
    }

    private void UpdateLiveGroupProfileWorldInfo(ProfileWorldInfo? worldInfo)
    {
        if (_groupInfo is null)
            return;

        _lightlessProfileManager.UpdateGroupProfileWorldInfo(_groupInfo.Group, worldInfo);
    }

    private void UpdateLiveGroupProfileTimeInfo(ProfileTimeInfo? timeInfo)
    {
        if (_groupInfo is null)
            return;

        _lightlessProfileManager.UpdateGroupProfileTimeInfo(_groupInfo.Group, timeInfo);
    }

    private void SubmitGroupWorldInfo(ProfileWorldInfo? worldInfo)
    {
        if (_groupInfo is null)
            return;

        GroupData group = _groupInfo.Group;

        var payload = worldInfo.HasValue
            ? new LightlessSync.API.Dto.Profile.ProfileWorldDto(worldInfo.Value.DataCenterId, worldInfo.Value.WorldId)
            : new LightlessSync.API.Dto.Profile.ProfileWorldDto(null, null);

        _ = SubmitGroupUpdateAsync(
            group,
            new ProfileUpdate(World: payload),
            "update syncshell profile world");
    }

    private void SubmitGroupTimeInfo(ProfileTimeInfo? timeInfo)
    {
        if (_groupInfo is null)
            return;

        GroupData group = _groupInfo.Group;

        var payload = timeInfo.HasValue
            ? new LightlessSync.API.Dto.Profile.ProfileTimeDto(
                timeInfo.Value.UtcOffsetMinutes,
                timeInfo.Value.Use24Hour,
                timeInfo.Value.HasPlayWindow,
                timeInfo.Value.PlayWindowStartMinutes,
                timeInfo.Value.PlayWindowEndMinutes,
                timeInfo.Value.HasDayAvailability,
                timeInfo.Value.AvailableDaysMask)
            : new LightlessSync.API.Dto.Profile.ProfileTimeDto();

        _ = SubmitGroupUpdateAsync(
            group,
            new ProfileUpdate(Time: payload),
            "update syncshell profile time");
    }

    private void SubmitGroupHousingAddress(ProfileHousingAddress? address)
    {
        if (_groupInfo is null)
            return;

        GroupData group = _groupInfo.Group;

        var payload = address.HasValue
            ? new LightlessSync.API.Dto.Profile.ProfileHousingDto(
                (int)address.Value.District,
                address.Value.Ward,
                address.Value.Plot,
                address.Value.IsLocked)
            : new LightlessSync.API.Dto.Profile.ProfileHousingDto();

        _ = SubmitGroupUpdateAsync(
            group,
            new ProfileUpdate(Housing: payload),
            "update syncshell profile housing");
    }

    private void RestoreGroupProfilePreview(GroupData group)
    {
        if (_groupColorsInitialized && _savedGroupColors is { } colors)
        {
            string? backgroundHex = colors.BackgroundEnabled ? UIColors.RgbaToHex(colors.BackgroundColor) : null;
            string? accentHex = colors.AccentEnabled ? UIColors.RgbaToHex(colors.AccentColor) : null;
            _lightlessProfileManager.UpdateGroupProfileColors(group, backgroundHex, accentHex);
        }

        if (_groupHousingInitialized)
            _lightlessProfileManager.UpdateGroupProfileHousingAddress(group, _savedGroupHousing);
        if (_groupWorldInitialized)
            _lightlessProfileManager.UpdateGroupProfileWorldInfo(group, _savedGroupWorld);
        if (_groupTimeInitialized)
            _lightlessProfileManager.UpdateGroupProfileTimeInfo(group, _savedGroupTime);
    }

    private void DrawGroupProfileSnapshot(LightlessGroupProfileData profile, float scale)
    {
        var bannerHeight = 140f * scale;
        DrawBannerPreviewCore("##GroupProfileBannerPreview", _bannerTexture, bannerHeight, "No profile banner uploaded.", scale);

        ImGui.Dummy(new Vector2(0f, 6f * scale));

        DrawProfileImagePreviewCore("##GroupProfileImagePlaceholder", _avatarTexture, 160f, "No profile picture uploaded.", scale);

        ImGui.SameLine();
        ImGui.BeginGroup();
        ImGui.TextColored(UIColors.Get("LightlessBlue"), _groupInfo!.GroupAliasOrGID);
        ImGui.TextDisabled($"ID: {_groupInfo.Group.GID}");
        ImGui.TextDisabled($"Owner: {_groupInfo.Owner.AliasOrUID}");
        ImGui.EndGroup();

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        DrawDescriptionPreviewCore(
            "##GroupProfileDescriptionPreview",
            profile.Description,
            "Syncshell has no description set.",
            120f * scale,
            scale,
            useGameFont: false);
    }

    private void DrawGroupProfileImageControls()
    {
        DrawImageControlsCore(
            "Choose an image, then crop and position it before upload.",
            "Upload new profile picture",
            "Select a PNG/JPG/JPEG/WEBP/BMP image up to 4096x4096 pixels and 16 MiB.",
            "Clear profile picture",
            "Remove the current profile picture from this syncshell.",
            _showProfileImageError,
            "Choose a valid PNG/JPG/JPEG/WEBP/BMP image up to 4096x4096 pixels and 16 MiB.",
            () =>
            {
                if (_groupInfo is not { } groupInfo)
                    return;

                GroupData group = groupInfo.Group;
                int openVersion = _profileOpenVersion;
                _fileDialogManager.OpenFileDialog("Select syncshell profile picture", _imageFileDialogFilter, (success, file) =>
                {
                    if (!success || string.IsNullOrEmpty(file) || !IsCurrentGroupEditor(group, openVersion))
                        return;
                    BeginGroupImageEdit(file, ProfileImageKind.Avatar, group, openVersion);
                });
            },
            () =>
            {
                if (_groupInfo is { } groupInfo)
                    _ = SubmitGroupImageClearAsync(groupInfo.Group, isBanner: false, openVersion: _profileOpenVersion);
            });
    }

    private void DrawGroupProfileBannerControls()
    {
        DrawImageControlsCore(
            "Choose an image, then crop and position it before upload.", "Upload new profile banner",
            "Select a PNG/JPG/JPEG/WEBP/BMP image up to 4096x4096 pixels and 16 MiB.",
            "Clear profile banner", "Remove the current profile banner.",
            _showBannerImageError,
            "Choose a valid PNG/JPG/JPEG/WEBP/BMP image up to 4096x4096 pixels and 16 MiB.",
            () =>
            {
                if (_groupInfo is not { } groupInfo)
                    return;

                GroupData group = groupInfo.Group;
                int openVersion = _profileOpenVersion;
                _fileDialogManager.OpenFileDialog("Select syncshell profile banner", _imageFileDialogFilter, (success, file) =>
                {
                    if (!success || string.IsNullOrEmpty(file) || !IsCurrentGroupEditor(group, openVersion))
                        return;
                    BeginGroupImageEdit(file, ProfileImageKind.Banner, group, openVersion);
                });
            },
            () =>
            {
                if (_groupInfo is { } groupInfo)
                    _ = SubmitGroupImageClearAsync(groupInfo.Group, isBanner: true, openVersion: _profileOpenVersion);
            });
    }

    private void DrawGroupProfileDescriptionEditor()
    {
        var scale = ImGuiHelpers.GlobalScale;
        DrawDescriptionHeader($"{_descriptionText.Length}/{MaxDescriptionLength} characters", disabled: true);
        DrawDescriptionEditorLauncher(isGroup: true, scale);

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        ImGui.TextColored(UIColors.Get("LightlessBlue"), "Preview");
        DrawDescriptionPreviewCore(
            "##groupDescriptionPreviewInline",
            _descriptionText,
            "-- Description preview --",
            120f * scale,
            scale,
            useGameFont: true);
    }

    private void DrawGroupProfileTagsEditor(float scale)
    {
        DrawTagEditor(
            scale,
            contextPrefix: "group",
            saveTooltip: "Apply the selected tags to this syncshell profile.",
            submitAction: SubmitGroupTagChanges);
    }

    private void DrawGroupProfileVisibilityControls()
    {
        EnsureGroupVisibilityStateInitialised();

        bool changedNsfw = DrawCheckboxRow("Profile is NSFW", _groupIsNsfw, out var newNsfw, "Flag this profile as not safe for work.");
        if (changedNsfw)
            _groupIsNsfw = newNsfw;

        bool changedDisabled = DrawCheckboxRow("Disable profile for viewers", _groupIsDisabled, out var newDisabled, "Temporarily hide this profile from members.");
        if (changedDisabled)
            _groupIsDisabled = newDisabled;

        bool visibilityChanged = (_groupIsNsfw != _groupServerIsNsfw) || (_groupIsDisabled != _groupServerIsDisabled);

        if (!visibilityChanged)
            ImGui.BeginDisabled();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Apply Visibility Changes"))
        {
            _ = SubmitGroupVisibilityChanges(_groupIsNsfw, _groupIsDisabled);
        }
        UiSharedService.AttachToolTip("Apply the visibility toggles above.");
        if (!visibilityChanged)
            ImGui.EndDisabled();

        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Reset"))
        {
            _groupIsNsfw = _groupServerIsNsfw;
            _groupIsDisabled = _groupServerIsDisabled;
        }
    }

    private async Task SubmitGroupDescription(string description)
    {
        if (_groupInfo is null)
            return;

        GroupData group = _groupInfo.Group;
        await SubmitGroupUpdateAsync(
            group,
            new ProfileUpdate(Description: description),
            "update syncshell profile description").ConfigureAwait(false);
    }

    private void EnsureGroupVisibilityStateInitialised()
    {
        if (_groupInfo == null || _groupVisibilityInitialized)
            return;

        _groupIsNsfw = _groupServerIsNsfw;
        _groupIsDisabled = _groupServerIsDisabled;
        _groupVisibilityInitialized = true;
    }

    private async Task SubmitGroupTagChanges(int[] payload)
    {
        if (_groupInfo is null)
            return;

        GroupData group = _groupInfo.Group;
        await SubmitGroupUpdateAsync(
            group,
            new ProfileUpdate(Tags: payload),
            "update syncshell profile tags").ConfigureAwait(false);
    }

    private async Task SubmitGroupVisibilityChanges(bool isNsfw, bool isDisabled)
    {
        if (_groupInfo is null)
            return;

        GroupData group = _groupInfo.Group;
        await SubmitGroupUpdateAsync(
            group,
            new ProfileUpdate(IsNSFW: isNsfw, IsDisabled: isDisabled),
            "update syncshell profile visibility").ConfigureAwait(false);
    }

    private void SyncGroupProfileState(LightlessGroupProfileData profile)
    {
        _avatarTexture = _imageAssets.GetTexture(profile.AvatarImage);
        _bannerTexture = _imageAssets.GetTexture(profile.BannerImage);

        if (profile.State != ProfileDataState.Ready)
            return;

        if (!_groupProfileInitialized)
        {
            _profileDescription = profile.Description;
            _descriptionText = _profileDescription;
            _descriptionSelectionStart = _descriptionText.Length;
            _descriptionSelectionEnd = _descriptionText.Length;
            _descriptionCursorPos = _descriptionText.Length;
            _profileTagIds = profile.Tags.Count == 0 ? [] : [.. profile.Tags];
            SetTagEditorSelection(_profileTagIds);
            _groupProfileInitialized = true;
        }
        else
        {
            SyncDescription(profile.Description);
            SyncTagSelection(profile.Tags);
        }

        ProfileColorState serverColors = BuildProfileColorState(profile.Colors);
        ProfileColorState currentColors = BuildProfileColorState(
            _groupBackgroundEnabled,
            _groupBackgroundColor,
            _groupAccentEnabled,
            _groupAccentColor);
        if (!_groupColorsInitialized || Equals(currentColors, _savedGroupColors))
            ApplyGroupProfileColorState(serverColors);
        _savedGroupColors = serverColors;
        _groupColorsInitialized = true;

        ProfileHousingAddress? currentHousing = CreateHousingAddress(
            _groupHousingEnabled,
            _groupHousingDistrict,
            _groupHousingWard,
            _groupHousingPlot,
            _groupHousingLocked);
        if (!_groupHousingInitialized || currentHousing == _savedGroupHousing)
            ApplyHousingState(profile.HousingAddress, ref _groupHousingEnabled, ref _groupHousingDistrict, ref _groupHousingWard, ref _groupHousingPlot, ref _groupHousingLocked);
        _savedGroupHousing = profile.HousingAddress;
        _groupHousingInitialized = true;

        ProfileWorldInfo? currentWorld = CreateWorldInfo(_groupWorldEnabled, _groupWorldDataCenterId, _groupWorldId);
        if (!_groupWorldInitialized || currentWorld == _savedGroupWorld)
            ApplyWorldState(profile.WorldInfo, ref _groupWorldEnabled, ref _groupWorldDataCenterId, ref _groupWorldId);
        _savedGroupWorld = profile.WorldInfo;
        _groupWorldInitialized = true;

        ProfileTimeInfo? currentTime = CreateTimeInfo(
            _groupTimeEnabled,
            _groupTimeOffsetMinutes,
            _groupTimeUse24Hour,
            _groupPlayWindowEnabled,
            _groupPlayWindowStartMinutes,
            _groupPlayWindowEndMinutes,
            _groupTimeDaysEnabled,
            _groupTimeDaysMask);
        if (!_groupTimeInitialized || currentTime == _savedGroupTime)
            ApplyTimeState(profile.TimeInfo, ref _groupTimeEnabled, ref _groupTimeOffsetMinutes, ref _groupTimeUse24Hour, ref _groupPlayWindowEnabled, ref _groupPlayWindowStartMinutes, ref _groupPlayWindowEndMinutes, ref _groupTimeDaysEnabled, ref _groupTimeDaysMask);
        _savedGroupTime = profile.TimeInfo;
        _groupTimeInitialized = true;

        bool unchangedVisibility = !_groupVisibilityInitialized
            || (_groupIsNsfw == _groupServerIsNsfw && _groupIsDisabled == _groupServerIsDisabled);
        _groupServerIsNsfw = profile.IsNSFW;
        _groupServerIsDisabled = profile.IsDisabled;
        if (unchangedVisibility)
        {
            _groupIsNsfw = profile.IsNSFW;
            _groupIsDisabled = profile.IsDisabled;
        }
        _groupVisibilityInitialized = true;
    }

    private void SyncDescription(string description)
    {
        if (string.Equals(_profileDescription, description, StringComparison.Ordinal))
            return;

        bool unchangedDraft = string.Equals(_descriptionText, _profileDescription, StringComparison.Ordinal);
        _profileDescription = description;
        if (!unchangedDraft)
            return;

        _descriptionText = description;
        _descriptionSelectionStart = description.Length;
        _descriptionSelectionEnd = description.Length;
        _descriptionCursorPos = description.Length;
    }

    private void SyncTagSelection(IReadOnlyList<int> tags)
    {
        if (TagsEqual(tags, _profileTagIds))
            return;

        int[] previous = _profileTagIds;
        _profileTagIds = tags.Count == 0 ? [] : [.. tags];
        if (TagsEqual(_tagEditorSelection, previous))
            SetTagEditorSelection(_profileTagIds);
    }

    private void SetTagEditorSelection(IReadOnlyList<int> tags)
    {
        _tagEditorSelection.Clear();
        if (tags.Count > 0)
            _tagEditorSelection.AddRange(tags);
    }
}

