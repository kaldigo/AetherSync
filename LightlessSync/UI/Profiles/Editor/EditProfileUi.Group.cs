using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.Group;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Profiles;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private void OpenGroupEditor(GroupFullInfoDto groupInfo)
    {
        CloseProfileImageEditor();
        Mediator.Publish(new ProfileEditorToolbarClosedMessage());
        if (IsOpen)
            CloseCurrentProfilePreview();

        ResetGroupEditorState();
        _profileOpenVersion++;
        _mode = ProfileEditorMode.Group;
        _groupInfo = groupInfo;
        _descriptionEditorOpen = false;
        _selectedGroupPage = ProfileEditorPage.Media;
        _groupColorsInitialized = false;
        _groupHousingInitialized = false;
        _groupWorldInitialized = false;
        _groupTimeInitialized = false;

        LightlessGroupProfileData profile = _lightlessProfileManager.GetLightlessGroupProfile(groupInfo.Group, allowNsfw: true);
        SyncGroupProfileState(profile);

        var scale = ImGuiHelpers.GlobalScale;
        var viewport = ImGui.GetMainViewport();
        ProfileEditorLayoutCoordinator.Enable(groupInfo.Group.GID);
        ProfileEditorPreviewStore.Enable(groupInfo.Group.GID);
        ProfileEditorLayoutCoordinator.EnsureAnchor(viewport.WorkPos, scale);
        UpdateGroupProfilePreview();
        Mediator.Publish(new OpenGroupProfilePreviewMessage(groupInfo.Group));

        _editorSessionActive = true;
        IsOpen = true;
    }

    private void ResetGroupEditorState()
    {
        ReleaseProfileMediaDraft();
        _groupInfo = null;
        _descriptionEditorOpen = false;
        _groupIsNsfw = false;
        _groupIsHidden = false;
        _groupServerIsNsfw = false;
        _groupServerIsHidden = false;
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
        _selectedGroupPage = ProfileEditorPage.Media;
        _profileDescription = string.Empty;
        _descriptionText = string.Empty;
        _profileTagIds = Array.Empty<int>();
        _tagEditorSelection.Clear();
        _showProfileImageError = false;
        _showBannerImageError = false;
        _groupVisibilityInitialized = false;
        _profileChangesSaving = false;
    }

    private void DrawGroupEditor(float scale)
    {
        if (_groupInfo is null)
        {
            UiSharedService.TextWrapped("Open the Syncshell admin panel and choose a group to edit its profile.");
            return;
        }

        LightlessGroupProfileData profile = _lightlessProfileManager.GetLightlessGroupProfile(_groupInfo.Group, allowNsfw: true);
        SyncGroupProfileState(profile);

        DrawGroupEditorLayout(profile, scale);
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
            UpdateGroupProfilePreview,
            scale);
    }

    private void ApplyGroupEditorColors(ProfileEditorColors? state)
    {
        if (state is not { } colors)
            return;

        _groupBackgroundEnabled = colors.BackgroundEnabled;
        _groupBackgroundColor = colors.BackgroundColor;
        _groupAccentEnabled = colors.AccentEnabled;
        _groupAccentColor = colors.AccentColor;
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
            UpdateGroupProfilePreview,
            ImGuiHelpers.GlobalScale);
    }

    private void DrawGroupProfileWorldControls()
    {
        DrawWorldControlsCore(
            "group",
            ref _groupWorldEnabled,
            ref _groupWorldDataCenterId,
            ref _groupWorldId,
            UpdateGroupProfilePreview,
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
            UpdateGroupProfilePreview,
            ImGuiHelpers.GlobalScale);
    }

    private void UpdateGroupProfilePreview()
    {
        if (_mode != ProfileEditorMode.Group
            || _groupInfo is null
            || !AreProfileSettingsReady())
        {
            return;
        }

        ProfileEditorPreviewStore.SetGroup(
            _groupInfo.Group.GID,
            _profileMediaDraft.GetPreview(ProfileImageKind.Avatar),
            _profileMediaDraft.GetPreview(ProfileImageKind.Banner),
            CaptureCurrentGroupSettings(),
            _groupIsHidden);
    }

    private void DrawGroupProfileImageControls()
    {
        DrawImageControlsCore(
            ProfileImageKind.Avatar,
            "avatar",
            "Choose an image, then crop and position it in the profile preview.",
            _showProfileImageError,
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
            "Remove the current avatar from this syncshell.");
    }

    private void DrawGroupProfileBannerControls()
    {
        DrawImageControlsCore(
            ProfileImageKind.Banner,
            "banner",
            "Choose an image, then crop and position it in the profile preview.",
            _showBannerImageError,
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
            });
    }

    private void DrawGroupProfileTagsEditor(float scale)
    {
        DrawTagEditor(scale, contextPrefix: "group");
    }

    private void DrawGroupProfileVisibilityControls()
    {
        EnsureGroupVisibilityStateInitialised();

        bool changedNsfw = DrawCheckboxRow("Profile is NSFW", _groupIsNsfw, out var newNsfw, "Flag this profile as not safe for work.");
        if (changedNsfw)
            _groupIsNsfw = newNsfw;

        bool changedHidden = DrawCheckboxRow("Disable profile for viewers", _groupIsHidden, out var newHidden, "Temporarily hide this profile from members.");
        if (changedHidden)
            _groupIsHidden = newHidden;
    }

    private void EnsureGroupVisibilityStateInitialised()
    {
        if (_groupInfo == null || _groupVisibilityInitialized)
            return;

        _groupIsNsfw = _groupServerIsNsfw;
        _groupIsHidden = _groupServerIsHidden;
        _groupVisibilityInitialized = true;
    }

    private void SyncGroupProfileState(LightlessGroupProfileData profile)
    {
        if (profile.IsModerationDisabled || profile.State != ProfileDataState.Ready)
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

        ProfileEditorColors serverColors = CreateEditorColors(profile.Colors);
        ProfileEditorColors currentColors = CreateEditorColors(
            _groupBackgroundEnabled,
            _groupBackgroundColor,
            _groupAccentEnabled,
            _groupAccentColor);
        if (!_groupColorsInitialized || currentColors == _savedGroupColors)
            ApplyGroupEditorColors(serverColors);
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
            || (_groupIsNsfw == _groupServerIsNsfw && _groupIsHidden == _groupServerIsHidden);
        _groupServerIsNsfw = profile.IsNSFW;
        _groupServerIsHidden = profile.IsHidden;
        if (unchangedVisibility)
        {
            _groupIsNsfw = profile.IsNSFW;
            _groupIsHidden = profile.IsHidden;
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

