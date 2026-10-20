using LightlessSync.API.Dto.Profile;
using LightlessSync.Services.Images;
using LightlessSync.Services.Profiles;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private bool AreProfileSettingsReady()
        => IsEditorActive && Settings.IsInitialized
            && (_mode == ProfileEditorMode.Group || _presentationDraft.IsInitialized);

    private bool HasUnsavedProfileSettings()
        => AreProfileSettingsReady() && (Settings.HasChanges
            || (_mode == ProfileEditorMode.Group
                ? _groupIsHidden != _groupServerIsHidden
                : _presentationDraft.Current != _presentationDraft.Saved));

    private bool HasUnsavedProfileChanges()
        => HasUnsavedProfileSettings() || _profileMediaDraft.HasChanges || HasUnsavedProfileFrames();

    private string? GetProfileSaveUnavailableReason()
        => _profileMediaDraft.HasChanges || HasUnsavedProfileFrames() ? _profileMediaClient.UnavailableReason : null;

    private bool HasUnsavedProfileFrames()
        => _mode == ProfileEditorMode.User && FrameDrafts.Any(draft => draft.IsLoaded && draft.HasChanges);


    private async Task SaveProfileChangesAsync()
    {
        if (!AreProfileSettingsReady()
            || IsSaving
            || !HasUnsavedProfileChanges()
            || GetProfileSaveUnavailableReason() is not null)
        {
            return;
        }

        ProfileEditorSession session = _editorSession!;
        ProfileEditorMode mode = _mode;
        bool settingsChanged = HasUnsavedProfileSettings();
        ProfileEditorSettings? settings = settingsChanged
            ? Settings.Capture().Snapshot()
            : null;
        ProfilePresentation presentation = _presentationDraft.Current;
        bool groupIsHidden = _groupIsHidden;
        IReadOnlyList<ProfileMediaDraftEntry> media = _profileMediaDraft.Capture();
        bool portraitWillBeCleared = media.Any(entry => entry.Kind == ProfileImageKind.Portrait && entry.Change.IsClear);
        if (portraitWillBeCleared)
            presentation = presentation.WithoutPortrait();
        List<PendingProfileFrame> frames = mode == ProfileEditorMode.User
            ? FrameDrafts
                .Where(draft => draft.IsLoaded
                    && draft.HasChanges
                    && !(portraitWillBeCleared && draft.Kind == ProfileFrameKind.Portrait))
                .Select(draft => new PendingProfileFrame(
                    draft,
                    draft.CaptureDto()))
                .ToList()
            : [];
        IsSaving = true;
        foreach (PendingProfileFrame frame in frames)
        {
            frame.Draft.IsSaving = true;
            frame.Draft.Error = string.Empty;
        }

        List<ProfileMediaDraftEntry> savedMedia = [];
        bool saveContinues = true;
        foreach (ProfileMediaDraftEntry entry in media)
        {
            if (!saveContinues)
                break;

            saveContinues = await SubmitProfileMediaAsync(session, entry).ConfigureAwait(false);
            if (saveContinues)
                savedMedia.Add(entry);
        }

        bool settingsSaved = settings is null;
        if (saveContinues && settings is { } pendingSettings)
        {
            settingsSaved = await SubmitSettingsAsync(session, pendingSettings, presentation, groupIsHidden).ConfigureAwait(false);
            saveContinues = settingsSaved;
        }

        List<PendingProfileFrame> savedFrames = [];
        ProfileFrameDraft? failedFrame = null;
        foreach (PendingProfileFrame frame in frames)
        {
            if (!saveContinues)
                break;

            saveContinues = await SubmitProfileFrameAsync(session, frame.Draft.Kind, frame.Dto).ConfigureAwait(false);
            if (saveContinues)
                savedFrames.Add(frame);
            else
                failedFrame = frame.Draft;
        }

        await _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            if (!IsCurrentEditor(session))
                return;

            IsSaving = false;
            foreach (PendingProfileFrame frame in frames)
                frame.Draft.IsSaving = false;

            if (settingsSaved && settings is { } savedSettings)
            {
                if (mode == ProfileEditorMode.Group)
                {
                    Settings.Commit(savedSettings);
                    _groupServerIsHidden = groupIsHidden;
                }
                else
                {
                    Settings.Commit(savedSettings);
                    _presentationDraft.Commit(presentation);
                }
            }

            foreach (ProfileMediaDraftEntry entry in savedMedia)
                CommitProfileMediaDraft(entry, mode);

            foreach (PendingProfileFrame frame in savedFrames)
                CommitProfileFrameDraft(frame.Draft, frame.Dto);
            if (failedFrame is not null)
                failedFrame.Error = "Could not save your profile frame. Please try again.";

            UpdateCurrentProfileMediaPreview();
        }).ConfigureAwait(false);
    }

    private void RevertProfileChanges()
    {
        if (IsSaving || !AreProfileSettingsReady())
            return;
        ReleaseProfileMediaDraft();
        Settings.Revert();
        ResetDescriptionSelection();
        if (_mode == ProfileEditorMode.Group)
            _groupIsHidden = _groupServerIsHidden;
        else
        {
            foreach (ProfileFrameDraft draft in FrameDrafts.Where(draft => draft.IsLoaded && draft.HasChanges))
                ResetProfileFrameDraft(draft);
            _presentationDraft.Set(_presentationDraft.Saved);
        }
        UpdateCurrentProfileMediaPreview();
    }

    private void CommitProfileMediaDraft(ProfileMediaDraftEntry entry, ProfileEditorMode mode)
    {
        if (!_profileMediaDraft.Remove(entry.Kind, entry.Change, out ImageAsset previewImage))
            return;
        _imageAssets.Remove(previewImage);
        SetImageError(entry.Kind, false);
        if (mode == ProfileEditorMode.User && entry.Kind == ProfileImageKind.Portrait && entry.Change.IsClear)
        {
            ResetProfileFrameDraft(_portraitFrameDraft);
            _portraitFrameDraft.Clear();
            _presentationDraft.RemovePortraitModes();
            UpdateUserProfilePreview();
        }
    }

    private readonly record struct PendingProfileFrame(ProfileFrameDraft Draft, ProfileFrameDto? Dto);
}
