using LightlessSync.API.Data;
using LightlessSync.API.Dto.Profile;
using LightlessSync.Services.Images;
using LightlessSync.Services.Profiles;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private bool _profileChangesSaving;

    private bool AreProfileSettingsReady()
        => _mode == ProfileEditorMode.Group
            ? _groupInfo is not null
                && _groupProfileInitialized
                && _groupColorsInitialized
                && _groupHousingInitialized
                && _groupWorldInitialized
                && _groupTimeInitialized
                && _groupVisibilityInitialized
            : _isNsfwInitialized
                && _profileColorsInitialized
                && _presentationDraft.IsInitialized
                && _profileHousingInitialized
                && _profileWorldInitialized
                && _profileTimeInitialized;

    private bool HasUnsavedProfileSettings()
    {
        if (!AreProfileSettingsReady())
            return false;

        ProfileEditorSettings current = CaptureCurrentProfileSettings();
        ProfileEditorSettings saved = CaptureSavedProfileSettings();
        if (!current.HasSameValues(saved))
            return true;

        return _mode == ProfileEditorMode.Group
            ? _groupIsHidden != _groupServerIsHidden
            : _presentationDraft.Current != _presentationDraft.Saved;
    }

    private bool HasUnsavedProfileChanges()
        => HasUnsavedProfileSettings()
            || _profileMediaDraft.HasChanges
            || HasUnsavedProfileFrames();

    private string? GetProfileSaveUnavailableReason()
        => (_profileMediaDraft.HasChanges
                || HasUnsavedProfileFrames())
            ? _profileMediaClient.UnavailableReason
            : null;

    private bool HasUnsavedProfileFrames()
        => _mode == ProfileEditorMode.User
            && FrameDrafts.Any(draft => draft.IsLoaded && draft.HasChanges);

    private ProfileEditorSettings CaptureCurrentProfileSettings()
        => _mode == ProfileEditorMode.Group
            ? CaptureCurrentGroupSettings()
            : CaptureCurrentUserSettings();

    private ProfileEditorSettings CaptureSavedProfileSettings()
        => _mode == ProfileEditorMode.Group
            ? CaptureSavedGroupSettings()
            : CaptureSavedUserSettings();

    private ProfileEditorSettings CaptureCurrentUserSettings()
        => new(
            _descriptionText,
            _tagEditorSelection,
            GetCurrentUserColors(),
            GetCurrentUserLocation(),
            _isNsfw);

    private ProfileEditorSettings CaptureSavedUserSettings()
        => new(
            _profileDescription,
            _profileTagIds,
            _savedProfileColors!.Value,
            new ProfileLocationInfo(_savedProfileHousing, _savedProfileWorld, _savedProfileTime),
            _userServerIsNsfw);

    private ProfileEditorSettings CaptureCurrentGroupSettings()
        => new(
            _descriptionText,
            _tagEditorSelection,
            GetCurrentGroupColors(),
            GetCurrentGroupLocation(),
            _groupIsNsfw);

    private ProfileEditorSettings CaptureSavedGroupSettings()
        => new(
            _profileDescription,
            _profileTagIds,
            _savedGroupColors!.Value,
            new ProfileLocationInfo(_savedGroupHousing, _savedGroupWorld, _savedGroupTime),
            _groupServerIsNsfw);

    private async Task SaveProfileChangesAsync()
    {
        if (_profileChangesSaving
            || !HasUnsavedProfileChanges()
            || GetProfileSaveUnavailableReason() is not null)
        {
            return;
        }

        int openVersion = _profileOpenVersion;
        ProfileEditorMode mode = _mode;
        bool settingsChanged = HasUnsavedProfileSettings();
        ProfileEditorSettings? settings = settingsChanged
            ? CaptureCurrentProfileSettings().Snapshot()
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
        GroupData? group = mode == ProfileEditorMode.Group ? _groupInfo?.Group : null;
        if (mode == ProfileEditorMode.Group && group is null)
            return;

        _profileChangesSaving = true;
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

            saveContinues = await SubmitProfileMediaAsync(
                () => SubmitProfileMediaChangeAsync(entry.Kind, entry.Change, group, CancellationToken.None),
                $"save {(group is null ? "profile" : "syncshell profile")} {GetProfileImageName(entry.Kind)}",
                CancellationToken.None).ConfigureAwait(false);
            if (saveContinues)
                savedMedia.Add(entry);
        }

        bool settingsSaved = settings is null;
        if (saveContinues && settings is { } pendingSettings)
        {
            settingsSaved = mode == ProfileEditorMode.Group
                ? await SubmitGroupUpdateAsync(
                    group!,
                    pendingSettings.ToUpdate(),
                    groupIsHidden,
                    "update syncshell profile settings").ConfigureAwait(false)
                : await SubmitUserUpdateAsync(
                    pendingSettings.ToUpdate(),
                    presentation,
                    "update profile settings").ConfigureAwait(false);
            saveContinues = settingsSaved;
        }

        List<PendingProfileFrame> savedFrames = [];
        ProfileFrameDraft? failedFrame = null;
        foreach (PendingProfileFrame frame in frames)
        {
            if (!saveContinues)
                break;

            saveContinues = await SubmitProfileFrameAsync(frame.Draft.Kind, frame.Dto).ConfigureAwait(false);
            if (saveContinues)
                savedFrames.Add(frame);
            else
                failedFrame = frame.Draft;
        }

        await _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            if (!_editorSessionActive || openVersion != _profileOpenVersion || mode != _mode)
                return;

            _profileChangesSaving = false;
            foreach (PendingProfileFrame frame in frames)
                frame.Draft.IsSaving = false;

            if (settingsSaved && settings is { } savedSettings)
            {
                if (mode == ProfileEditorMode.Group)
                    CommitGroupSettings(savedSettings, groupIsHidden);
                else
                    CommitUserSettings(savedSettings, presentation);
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
        if (_profileChangesSaving || !AreProfileSettingsReady())
            return;

        ProfileEditorSettings saved = CaptureSavedProfileSettings();
        ReleaseProfileMediaDraft();
        if (_mode == ProfileEditorMode.Group)
        {
            ApplyGroupSettings(saved, _groupServerIsHidden);
        }
        else
        {
            foreach (ProfileFrameDraft draft in FrameDrafts.Where(draft => draft.IsLoaded && draft.HasChanges))
                ResetProfileFrameDraft(draft);
            ApplyUserSettings(saved, _presentationDraft.Saved);
        }
    }

    private void CommitProfileMediaDraft(ProfileMediaDraftEntry entry, ProfileEditorMode mode)
    {
        if (!_profileMediaDraft.Remove(entry.Kind, entry.Change, out ImageAsset previewImage))
            return;

        _imageAssets.Remove(previewImage);
        SetImageError(entry.Kind, false);
        if (mode == ProfileEditorMode.User
            && entry.Kind == ProfileImageKind.Portrait
            && entry.Change.IsClear)
        {
            ResetProfileFrameDraft(_portraitFrameDraft);
            _portraitFrameDraft.Clear();
            _presentationDraft.RemovePortraitModes();
            UpdateUserProfilePreview();
        }
    }

    private void CommitUserSettings(in ProfileEditorSettings settings, ProfilePresentation presentation)
    {
        CommitSharedSettings(settings);
        _savedProfileColors = settings.Colors;
        _savedProfileHousing = settings.Location.Housing;
        _savedProfileWorld = settings.Location.World;
        _savedProfileTime = settings.Location.Time;
        _userServerIsNsfw = settings.IsNsfw;
        _presentationDraft.Commit(presentation);
    }

    private void CommitGroupSettings(in ProfileEditorSettings settings, bool isHidden)
    {
        CommitSharedSettings(settings);
        _savedGroupColors = settings.Colors;
        _savedGroupHousing = settings.Location.Housing;
        _savedGroupWorld = settings.Location.World;
        _savedGroupTime = settings.Location.Time;
        _groupServerIsNsfw = settings.IsNsfw;
        _groupServerIsHidden = isHidden;
    }

    private void CommitSharedSettings(in ProfileEditorSettings settings)
    {
        _profileDescription = settings.Description;
        _profileTagIds = settings.Tags as int[] ?? [.. settings.Tags];
    }

    private void ApplyUserSettings(in ProfileEditorSettings settings, ProfilePresentation presentation)
    {
        ApplySharedSettings(settings);
        ApplyUserEditorColors(settings.Colors);
        ApplyUserLocation(settings.Location);
        _isNsfw = settings.IsNsfw;
        _presentationDraft.Set(presentation);
        UpdateUserProfilePreview();
    }

    private void ApplyGroupSettings(in ProfileEditorSettings settings, bool isHidden)
    {
        ApplySharedSettings(settings);
        ApplyGroupEditorColors(settings.Colors);
        ApplyGroupLocation(settings.Location);
        _groupIsNsfw = settings.IsNsfw;
        _groupIsHidden = isHidden;
        UpdateGroupProfilePreview();
    }

    private void ApplySharedSettings(in ProfileEditorSettings settings)
    {
        _descriptionText = settings.Description;
        _descriptionSelectionStart = _descriptionText.Length;
        _descriptionSelectionEnd = _descriptionText.Length;
        _descriptionCursorPos = _descriptionText.Length;
        SetTagEditorSelection(settings.Tags);
    }

    private void ApplyUserLocation(in ProfileLocationInfo location)
    {
        ApplyHousingState(
            location.Housing,
            ref _profileHousingEnabled,
            ref _profileHousingDistrict,
            ref _profileHousingWard,
            ref _profileHousingPlot,
            ref _profileHousingLocked);
        ApplyWorldState(location.World, ref _profileWorldEnabled, ref _profileWorldDataCenterId, ref _profileWorldId);
        ApplyTimeState(
            location.Time,
            ref _profileTimeEnabled,
            ref _profileTimeOffsetMinutes,
            ref _profileTimeUse24Hour,
            ref _profilePlayWindowEnabled,
            ref _profilePlayWindowStartMinutes,
            ref _profilePlayWindowEndMinutes,
            ref _profileTimeDaysEnabled,
            ref _profileTimeDaysMask);
    }

    private void ApplyGroupLocation(in ProfileLocationInfo location)
    {
        ApplyHousingState(
            location.Housing,
            ref _groupHousingEnabled,
            ref _groupHousingDistrict,
            ref _groupHousingWard,
            ref _groupHousingPlot,
            ref _groupHousingLocked);
        ApplyWorldState(location.World, ref _groupWorldEnabled, ref _groupWorldDataCenterId, ref _groupWorldId);
        ApplyTimeState(
            location.Time,
            ref _groupTimeEnabled,
            ref _groupTimeOffsetMinutes,
            ref _groupTimeUse24Hour,
            ref _groupPlayWindowEnabled,
            ref _groupPlayWindowStartMinutes,
            ref _groupPlayWindowEndMinutes,
            ref _groupTimeDaysEnabled,
            ref _groupTimeDaysMask);
    }

    private ProfileEditorColors GetCurrentUserColors()
        => CreateEditorColors(
            _profileBackgroundEnabled,
            _profileBackgroundColor,
            _profileAccentEnabled,
            _profileAccentColor);

    private ProfileEditorColors GetCurrentGroupColors()
        => CreateEditorColors(
            _groupBackgroundEnabled,
            _groupBackgroundColor,
            _groupAccentEnabled,
            _groupAccentColor);

    private ProfileLocationInfo GetCurrentUserLocation()
        => CreateProfileLocation(
            _profileHousingEnabled,
            _profileHousingDistrict,
            _profileHousingWard,
            _profileHousingPlot,
            _profileHousingLocked,
            _profileWorldEnabled,
            _profileWorldDataCenterId,
            _profileWorldId,
            _profileTimeEnabled,
            _profileTimeOffsetMinutes,
            _profileTimeUse24Hour,
            _profilePlayWindowEnabled,
            _profilePlayWindowStartMinutes,
            _profilePlayWindowEndMinutes,
            _profileTimeDaysEnabled,
            _profileTimeDaysMask);

    private ProfileLocationInfo GetCurrentGroupLocation()
        => CreateProfileLocation(
            _groupHousingEnabled,
            _groupHousingDistrict,
            _groupHousingWard,
            _groupHousingPlot,
            _groupHousingLocked,
            _groupWorldEnabled,
            _groupWorldDataCenterId,
            _groupWorldId,
            _groupTimeEnabled,
            _groupTimeOffsetMinutes,
            _groupTimeUse24Hour,
            _groupPlayWindowEnabled,
            _groupPlayWindowStartMinutes,
            _groupPlayWindowEndMinutes,
            _groupTimeDaysEnabled,
            _groupTimeDaysMask);

    private static ProfileLocationInfo CreateProfileLocation(
        bool housingEnabled,
        ProfileHousingDistrict housingDistrict,
        int housingWard,
        int housingPlot,
        bool housingLocked,
        bool worldEnabled,
        uint worldDataCenterId,
        ushort worldId,
        bool timeEnabled,
        int timeOffsetMinutes,
        bool timeUse24Hour,
        bool playWindowEnabled,
        int playWindowStartMinutes,
        int playWindowEndMinutes,
        bool timeDaysEnabled,
        byte timeDaysMask)
        => new(
            CreateHousingAddress(housingEnabled, housingDistrict, housingWard, housingPlot, housingLocked),
            CreateWorldInfo(worldEnabled, worldDataCenterId, worldId),
            CreateTimeInfo(
                timeEnabled,
                timeOffsetMinutes,
                timeUse24Hour,
                playWindowEnabled,
                playWindowStartMinutes,
                playWindowEndMinutes,
                timeDaysEnabled,
                timeDaysMask));

    private readonly record struct PendingProfileFrame(
        ProfileFrameDraft Draft,
        ProfileFrameDto? Dto);
}
