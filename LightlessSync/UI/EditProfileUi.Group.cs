using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.Group;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Profiles;
using LightlessSync.UI.Tags;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using System.Numerics;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private void OpenGroupEditor(GroupFullInfoDto groupInfo)
    {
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

        var profile = _lightlessProfileManager.GetLightlessGroupProfile(groupInfo.Group);
        _groupProfileData = profile;
        SyncGroupProfileState(profile, resetSelection: true);

        var scale = ImGuiHelpers.GlobalScale;
        var viewport = ImGui.GetMainViewport();
        ProfileEditorLayoutCoordinator.Enable(groupInfo.Group.GID);
        ProfileEditorLayoutCoordinator.EnsureAnchor(viewport.WorkPos, scale);
        Mediator.Publish(new GroupProfileOpenStandaloneMessage(groupInfo.Group));

        IsOpen = true;
        _wasOpen = true;
    }

    private void ResetGroupEditorState()
    {
        _groupInfo = null;
        _groupProfileData = null;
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
        _selectedGroupTopSection = EditorTopSection.Profile;
        _selectedGroupProfileSection = ProfileSection.Preview;
        _queuedProfileImage = null;
        _queuedBannerImage = null;
        _profileImage = Array.Empty<byte>();
        _bannerImage = Array.Empty<byte>();
        _profileDescription = string.Empty;
        _descriptionText = string.Empty;
        _profileTagIds = Array.Empty<int>();
        _tagEditorSelection.Clear();
        _pfpTextureWrap?.Dispose();
        _pfpTextureWrap = null;
        _bannerTextureWrap?.Dispose();
        _bannerTextureWrap = null;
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

        if (_queuedProfileImage is not null)
            ApplyQueuedGroupProfileImage();
        if (_queuedBannerImage is not null)
            ApplyQueuedGroupBannerImage();

        var profile = _lightlessProfileManager.GetLightlessGroupProfile(_groupInfo.Group);
        _groupProfileData = profile;
        SyncGroupProfileState(profile, resetSelection: false);

        var accent = UIColors.Get("LightlessPurple");
        var accentBg = new Vector4(accent.X, accent.Y, accent.Z, 0.015f);
        var accentBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.07f);

        using var panelBg = ImRaii.PushColor(ImGuiCol.ChildBg, accentBg);
        using var panelBorder = ImRaii.PushColor(ImGuiCol.ChildBg, accentBorder);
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

        await _apiController.GroupSetProfile(new GroupProfileDto(
            _groupInfo.Group,
            Description: null,
            Tags: null,
            PictureBase64: null,
            BannerBase64: null,
            IsNsfw: null,
            IsDisabled: null,
            Colors: new LightlessSync.API.Dto.Profile.ProfileColorsDto(payloadBackground, payloadAccent))).ConfigureAwait(false);

        _savedGroupColors = BuildProfileColorState(_groupBackgroundEnabled, _groupBackgroundColor, _groupAccentEnabled, _groupAccentColor);
        _lightlessProfileManager.UpdateGroupProfileColors(_groupInfo.Group, backgroundHex, accentHex);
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

        var payload = worldInfo.HasValue
            ? new LightlessSync.API.Dto.Profile.ProfileWorldDto(worldInfo.Value.DataCenterId, worldInfo.Value.WorldId)
            : new LightlessSync.API.Dto.Profile.ProfileWorldDto(null, null);

        _ = _apiController.GroupSetProfile(new GroupProfileDto(
            _groupInfo.Group,
            Description: null,
            Tags: null,
            PictureBase64: null,
            BannerBase64: null,
            IsNsfw: null,
            IsDisabled: null,
            World: payload));
    }

    private void SubmitGroupTimeInfo(ProfileTimeInfo? timeInfo)
    {
        if (_groupInfo is null)
            return;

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

        _ = _apiController.GroupSetProfile(new GroupProfileDto(
            _groupInfo.Group,
            Description: null,
            Tags: null,
            PictureBase64: null,
            BannerBase64: null,
            IsNsfw: null,
            IsDisabled: null,
            Time: payload));
    }

    private void SubmitGroupHousingAddress(ProfileHousingAddress? address)
    {
        if (_groupInfo is null)
            return;

        var payload = address.HasValue
            ? new LightlessSync.API.Dto.Profile.ProfileHousingDto(
                (int)address.Value.District,
                address.Value.Ward,
                address.Value.Plot,
                address.Value.IsLocked)
            : new LightlessSync.API.Dto.Profile.ProfileHousingDto();

        _ = _apiController.GroupSetProfile(new GroupProfileDto(
            _groupInfo.Group,
            Description: null,
            Tags: null,
            PictureBase64: null,
            BannerBase64: null,
            IsNsfw: null,
            IsDisabled: null,
            Housing: payload));
    }

    private void DrawGroupProfileSnapshot(LightlessGroupProfileData profile, float scale)
    {
        var bannerHeight = 140f * scale;
        DrawBannerPreviewCore("##GroupProfileBannerPreview", _bannerTextureWrap, bannerHeight, "No profile banner uploaded.", scale);

        ImGui.Dummy(new Vector2(0f, 6f * scale));

        DrawProfileImagePreviewCore("##GroupProfileImagePlaceholder", _pfpTextureWrap, 160f, "No profile picture uploaded.", scale);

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
            "Profile pictures must be 512x512 and under 2 MiB.",
            "Upload new profile picture",
            "Select an image up to 512x512 pixels and <= 2 MiB (PNG/JPG/JPEG/WEBP/BMP).",
            "Clear profile picture",
            "Remove the current profile picture from this syncshell.",
            _showProfileImageError,
            "Image must be no larger than 512x512 pixels and under 2 MiB.",
            () =>
            {
                _fileDialogManager.OpenFileDialog("Select syncshell profile picture", _imageFileDialogFilter, (success, file) =>
                {
                    if (!success || string.IsNullOrEmpty(file))
                        return;
                    _showProfileImageError = false;
                    _ = SubmitGroupProfilePicture(file);
                });
            },
            () =>
            {
                _ = ClearGroupProfilePicture();
            });
    }

    private void DrawGroupProfileBannerControls()
    {
        DrawImageControlsCore(
            "Profile banners must be 840x260 and under 2 MiB.", "Upload new profile banner",
            "Select an image up to 840x260 pixels and <= 2 MiB (PNG/JPG/JPEG/WEBP/BMP).",
            "Clear profile banner", "Remove the current profile banner.",
            _showBannerImageError,
            "Banner must be no larger than 840x260 pixels and under 2 MiB.",
            () =>
            {
                _fileDialogManager.OpenFileDialog("Select syncshell profile banner", _imageFileDialogFilter, (success, file) =>
                {
                    if (!success || string.IsNullOrEmpty(file))
                        return;
                    _showBannerImageError = false;
                    _ = SubmitGroupProfileBanner(file);
                });
            },
            () =>
            {
                _ = ClearGroupProfileBanner();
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
            submitAction: payload => SubmitGroupTagChanges(payload),
            allowReorder: true,
            sortPayloadBeforeSubmit: false,
            onPayloadPrepared: payload =>
            {
                _tagEditorSelection.Clear();
                if (payload.Length > 0)
                    _tagEditorSelection.AddRange(payload);
            });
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

    private string? GetCurrentGroupProfileImageBase64()
    {
        if (_queuedProfileImage is not null && _queuedProfileImage.Length > 0)
            return Convert.ToBase64String(_queuedProfileImage);

        if (!string.IsNullOrWhiteSpace(_groupProfileData?.Base64ProfilePicture))
            return _groupProfileData!.Base64ProfilePicture;

        return _profileImage.Length > 0 ? Convert.ToBase64String(_profileImage) : null;
    }

    private string? GetCurrentGroupBannerBase64()
    {
        if (_queuedBannerImage is not null && _queuedBannerImage.Length > 0)
            return Convert.ToBase64String(_queuedBannerImage);

        if (!string.IsNullOrWhiteSpace(_groupProfileData?.Base64BannerPicture))
            return _groupProfileData!.Base64BannerPicture;

        return _bannerImage.Length > 0 ? Convert.ToBase64String(_bannerImage) : null;
    }

    private async Task SubmitGroupProfilePicture(string filePath)
    {
        if (_groupInfo is null)
            return;

        try
        {
            var fileContent = await TryReadValidatedImageAsync(filePath, 512, 512, () => _showProfileImageError = true).ConfigureAwait(false);
            if (fileContent is null)
                return;

            await _apiController.GroupSetProfile(new GroupProfileDto(
                _groupInfo.Group,
                Description: null,
                Tags: null,
                PictureBase64: Convert.ToBase64String(fileContent),
                BannerBase64: null,
                IsNsfw: null,
                IsDisabled: null)).ConfigureAwait(false);

            _showProfileImageError = false;
            _queuedProfileImage = fileContent;
            Mediator.Publish(new ClearProfileGroupDataMessage(_groupInfo.Group));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to upload syncshell profile picture.");
        }
    }

    private Task ClearGroupProfilePicture()
    {
        return ClearGroupProfileAsset(
            payloadFactory: group => new GroupProfileDto(
                group,
                Description: null,
                Tags: null,
                PictureBase64: null,
                BannerBase64: null,
                IsNsfw: null,
                IsDisabled: null),
            onCleared: () => _queuedProfileImage = Array.Empty<byte>(),
            logMessage: "Failed to clear syncshell profile picture.");
    }

    private async Task SubmitGroupProfileBanner(string filePath)
    {
        if (_groupInfo is null)
            return;

        try
        {
            var fileContent = await TryReadValidatedImageAsync(filePath, 840, 260, () => _showBannerImageError = true).ConfigureAwait(false);
            if (fileContent is null)
                return;

            await _apiController.GroupSetProfile(new GroupProfileDto(
                _groupInfo.Group,
                Description: null,
                Tags: null,
                PictureBase64: null,
                BannerBase64: Convert.ToBase64String(fileContent),
                IsNsfw: null,
                IsDisabled: null)).ConfigureAwait(false);

            _showBannerImageError = false;
            _queuedBannerImage = fileContent;
            Mediator.Publish(new ClearProfileGroupDataMessage(_groupInfo.Group));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to upload syncshell profile banner.");
        }
    }

    private async Task<byte[]?> TryReadValidatedImageAsync(string filePath, int maxWidth, int maxHeight, Action onInvalid)
    {
        var fileContent = await File.ReadAllBytesAsync(filePath).ConfigureAwait(false);
        var stream = new MemoryStream(fileContent);
        await using (stream.ConfigureAwait(false))
        {
            var format = await Image.DetectFormatAsync(stream).ConfigureAwait(false);
            if (!IsSupportedImageFormat(format))
            {
                onInvalid();
                return null;
            }
        }

        using var image = Image.Load<Rgba32>(fileContent);
        if (image.Width > maxWidth || image.Height > maxHeight || fileContent.Length > 2000 * 1024)
        {
            onInvalid();
            return null;
        }

        return fileContent;
    }

    private Task ClearGroupProfileBanner()
    {
        return ClearGroupProfileAsset(
            payloadFactory: group => new GroupProfileDto(
                group,
                Description: null,
                Tags: null,
                PictureBase64: null,
                BannerBase64: null,
                IsNsfw: null,
                IsDisabled: null),
            onCleared: () => _queuedBannerImage = Array.Empty<byte>(),
            logMessage: "Failed to clear syncshell profile banner.");
    }

    private async Task ClearGroupProfileAsset(Func<GroupData, GroupProfileDto> payloadFactory, Action onCleared, string logMessage)
    {
        if (_groupInfo is null)
            return;

        try
        {
            await _apiController.GroupSetProfile(payloadFactory(_groupInfo.Group)).ConfigureAwait(false);
            onCleared();
            Mediator.Publish(new ClearProfileGroupDataMessage(_groupInfo.Group));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, logMessage);
        }
    }

    private async Task SubmitGroupDescription(string description)
    {
        if (_groupInfo is null)
            return;

        try
        {
            await _apiController.GroupSetProfile(new GroupProfileDto(
                _groupInfo.Group,
                Description: description,
                Tags: null,
                PictureBase64: GetCurrentGroupProfileImageBase64(),
                BannerBase64: GetCurrentGroupBannerBase64(),
                IsNsfw: null,
                IsDisabled: null)).ConfigureAwait(false);

            _profileDescription = description;
            Mediator.Publish(new ClearProfileGroupDataMessage(_groupInfo.Group));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update syncshell profile description.");
        }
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

        try
        {
            await _apiController.GroupSetProfile(new GroupProfileDto(
                _groupInfo.Group,
                Description: null,
                Tags: payload,
                PictureBase64: GetCurrentGroupProfileImageBase64(),
                BannerBase64: GetCurrentGroupBannerBase64(),
                IsNsfw: null,
                IsDisabled: null)).ConfigureAwait(false);

            _profileTagIds = payload.Length == 0 ? [] : [.. payload];
            Mediator.Publish(new ClearProfileGroupDataMessage(_groupInfo.Group));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update syncshell profile tags.");
        }
    }

    private async Task SubmitGroupVisibilityChanges(bool isNsfw, bool isDisabled)
    {
        if (_groupInfo is null)
            return;

        try
        {
            await _apiController.GroupSetProfile(new GroupProfileDto(
                _groupInfo.Group,
                Description: null,
                Tags: null,
                PictureBase64: GetCurrentGroupProfileImageBase64(),
                BannerBase64: GetCurrentGroupBannerBase64(),
                IsNsfw: isNsfw,
                IsDisabled: isDisabled)).ConfigureAwait(false);

            _groupServerIsNsfw = isNsfw;
            _groupServerIsDisabled = isDisabled;
            Mediator.Publish(new ClearProfileGroupDataMessage(_groupInfo.Group));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update syncshell profile visibility.");
        }
    }

    private void ApplyQueuedGroupProfileImage()
    {
        if (_queuedProfileImage is null)
            return;

        _profileImage = _queuedProfileImage;
        _pfpTextureWrap?.Dispose();
        _pfpTextureWrap = _profileImage.Length > 0 ? _uiSharedService.LoadImage(_profileImage) : null;
        _queuedProfileImage = null;
    }

    private void ApplyQueuedGroupBannerImage()
    {
        if (_queuedBannerImage is null)
            return;

        _bannerImage = _queuedBannerImage;
        _bannerTextureWrap?.Dispose();
        _bannerTextureWrap = _bannerImage.Length > 0 ? _uiSharedService.LoadImage(_bannerImage) : null;
        _queuedBannerImage = null;
    }

    private void SyncGroupProfileState(LightlessGroupProfileData profile, bool resetSelection)
    {
        if (ReferenceEquals(profile, _lightlessProfileManager.LoadingProfileGroupData))
            return;

        if (!_profileImage.SequenceEqual(profile.ProfileImageData.Value))
        {
            _profileImage = profile.ProfileImageData.Value;
            _pfpTextureWrap?.Dispose();
            _pfpTextureWrap = _profileImage.Length > 0 ? _uiSharedService.LoadImage(_profileImage) : null;
        }

        if (!_bannerImage.SequenceEqual(profile.BannerImageData.Value))
        {
            _bannerImage = profile.BannerImageData.Value;
            _bannerTextureWrap?.Dispose();
            _bannerTextureWrap = _bannerImage.Length > 0 ? _uiSharedService.LoadImage(_bannerImage) : null;
        }

        if (!string.Equals(_profileDescription, profile.Description, StringComparison.Ordinal))
        {
            _profileDescription = profile.Description;
            _descriptionText = _profileDescription;
            _descriptionSelectionStart = _descriptionText.Length;
            _descriptionSelectionEnd = _descriptionText.Length;
            _descriptionCursorPos = _descriptionText.Length;
        }

        var tags = profile.Tags ?? Array.Empty<int>();
        if (!TagsEqual(tags, _profileTagIds))
        {
            _profileTagIds = tags.Count == 0 ? Array.Empty<int>() : tags.ToArray();
            if (resetSelection)
            {
                _tagEditorSelection.Clear();
                if (_profileTagIds.Length > 0)
                    _tagEditorSelection.AddRange(_profileTagIds);
            }
        }

        if (!_groupColorsInitialized)
        {
            if (TryParseProfileColor(profile.Colors?.BackgroundColorHex, out var backgroundColor))
            {
                _groupBackgroundEnabled = true;
                _groupBackgroundColor = backgroundColor;
            }
            else
            {
                _groupBackgroundEnabled = false;
                _groupBackgroundColor = GetDefaultProfileBackgroundColor();
            }

            if (TryParseProfileColor(profile.Colors?.AccentColorHex, out var accentColor))
            {
                _groupAccentEnabled = true;
                _groupAccentColor = accentColor;
            }
            else
            {
                _groupAccentEnabled = false;
                _groupAccentColor = DefaultProfileAccentColor;
            }

            _savedGroupColors = BuildProfileColorState(_groupBackgroundEnabled, _groupBackgroundColor, _groupAccentEnabled, _groupAccentColor);
            _groupColorsInitialized = true;
        }

        if (!_groupHousingInitialized)
        {
            _savedGroupHousing = profile.HousingAddress;
            ApplyHousingState(_savedGroupHousing, ref _groupHousingEnabled, ref _groupHousingDistrict, ref _groupHousingWard, ref _groupHousingPlot, ref _groupHousingLocked);
            _groupHousingInitialized = true;
        }

        if (!_groupWorldInitialized)
        {
            _savedGroupWorld = profile.WorldInfo;
            ApplyWorldState(_savedGroupWorld, ref _groupWorldEnabled, ref _groupWorldDataCenterId, ref _groupWorldId);
            _groupWorldInitialized = true;
        }

        if (!_groupTimeInitialized)
        {
            _savedGroupTime = profile.TimeInfo;
            ApplyTimeState(_savedGroupTime, ref _groupTimeEnabled, ref _groupTimeOffsetMinutes, ref _groupTimeUse24Hour, ref _groupPlayWindowEnabled, ref _groupPlayWindowStartMinutes, ref _groupPlayWindowEndMinutes, ref _groupTimeDaysEnabled, ref _groupTimeDaysMask);
            _groupTimeInitialized = true;
        }

        _groupServerIsNsfw = profile.IsNsfw;
        _groupServerIsDisabled = profile.IsDisabled;

        if (!_groupVisibilityInitialized)
        {
            _groupIsNsfw = _groupServerIsNsfw;
            _groupIsDisabled = _groupServerIsDisabled;
            _groupVisibilityInitialized = true;
        }
    }
}

