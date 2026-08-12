#if DEBUG
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using LightlessSync.API.Dto.Profile;
using LightlessSync.Services.Images;
using LightlessSync.Services.Profiles;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private void DrawLocalPortraitDebugControls(LightlessUserProfileData profile)
    {
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Bug, "Load Local Portrait"))
        {
            int openVersion = _profileOpenVersion;
            _fileDialogManager.OpenFileDialog("Select local profile portrait", _imageFileDialogFilter, (success, file) =>
            {
                if (!success || string.IsNullOrEmpty(file) || !IsCurrentUserEditor(openVersion))
                    return;

                BeginUserImageEdit(file, ProfileImageKind.Portrait, openVersion);
            });
        }

        if (_localPortraitPreviewAsset.IsEmpty)
            return;

        ImGui.SameLine();
        if (!_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Clear"))
            return;

        ReleaseLocalPortraitPreview();
        if (profile.PortraitImage.IsEmpty)
        {
            ReleaseLocalPortraitFramePreview();
            _profileLayout = _savedProfileLayout == ProfileLayoutMode.Portrait
                ? ProfileLayoutMode.Standard
                : _savedProfileLayout;
            _profileOpenMode = _savedProfileOpenMode == ProfileOpenMode.QuickPortrait
                ? ProfileOpenMode.FullProfile
                : _savedProfileOpenMode;
        }
        UpdateProfilePresentationPreview();
    }

    private void DrawPortraitFrameDebugControls(bool hasPortrait, bool allowWithoutServer)
    {
        if (!hasPortrait
            || _portraitFrameLoadCts is not null
            || (!allowWithoutServer && (_portraitFrameLoaded || string.IsNullOrEmpty(_portraitFrameError))))
        {
            return;
        }

        string label = _portraitFrameLoaded ? "Edit Local Frame" : "Create Local Frame";
        if (!_uiSharedService.IconTextButton(FontAwesomeIcon.Bug, label))
            return;

        if (!_portraitFrameLoaded)
        {
            _portraitFrameDesign.Reset();
            _savedPortraitFrame = null;
            _portraitFrameLoaded = true;
            _portraitFrameUndo.Clear();
            _portraitFrameRedo.Clear();
        }
        _portraitFrameCanApply = false;
        _portraitFrameError = string.Empty;
        _profileLayout = ProfileLayoutMode.Portrait;
        UpdateProfilePresentationPreview();
        OpenPortraitFrameEditor();
    }
}
#endif
