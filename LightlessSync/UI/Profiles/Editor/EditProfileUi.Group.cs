using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using LightlessSync.API.Dto.Group;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Profiles;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private void OpenGroupEditor(GroupFullInfoDto groupInfo)
    {
        CloseEditorSession();
        _editorSession = new ProfileEditorSession(groupInfo, _apiController.ConnectionSession?.Lifetime ?? default);
        ResetGroupEditorState();
        LightlessGroupProfileData profile = _lightlessProfileManager.GetLightlessGroupProfile(groupInfo.Group, allowNsfw: true);
        SyncGroupProfileState(profile);
        float scale = ImGuiHelpers.GlobalScale;
        ProfileEditorLayoutCoordinator.Enable(groupInfo.Group.GID);
        ProfileEditorLayoutCoordinator.EnsureAnchor(ImGui.GetMainViewport().WorkPos, scale);
        UpdateGroupProfilePreview();
        Mediator.Publish(new OpenGroupProfilePreviewMessage(groupInfo.Group));
        IsOpen = true;
    }

    private void ResetGroupEditorState()
    {
        _descriptionEditorOpen = false;
        _groupIsHidden = false;
        _groupServerIsHidden = false;
        _selectedGroupPage = ProfileEditorPage.Media;
        _showProfileImageError = false;
        _showBannerImageError = false;
        _availableTagPage = 0;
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
            Settings.Capture(),
            _groupIsHidden);
    }

    private void DrawGroupProfileVisibilityControls()
    {
        bool changedNsfw = DrawCheckboxRow("Profile is NSFW", Settings.IsNsfw, out var newNsfw, "Flag this profile as not safe for work.");
        if (changedNsfw)
            Settings.IsNsfw = newNsfw;

        bool changedHidden = DrawCheckboxRow("Disable profile for viewers", _groupIsHidden, out var newHidden, "Temporarily hide this profile from members.");
        if (changedHidden)
            _groupIsHidden = newHidden;
    }

    private void SyncGroupProfileState(LightlessGroupProfileData profile)
    {
        if (profile.IsModerationDisabled || profile.State != ProfileDataState.Ready)
            return;
        bool unchangedVisibility = !Settings.IsInitialized || _groupIsHidden == _groupServerIsHidden;
        SyncSettings(new ProfileEditorSettings(profile.Description, profile.Tags, CreateEditorColors(profile.Colors),
            profile.Location, profile.IsNSFW));
        if (unchangedVisibility)
            _groupIsHidden = profile.IsHidden;
        _groupServerIsHidden = profile.IsHidden;
    }

}

