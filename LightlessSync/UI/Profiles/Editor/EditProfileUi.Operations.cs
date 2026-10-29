using LightlessSync.API.Dto.Profile;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Profiles;
using LightlessSync.WebAPI;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private bool IsCurrentEditor(ProfileEditorSession session)
        => ReferenceEquals(_editorSession, session) && !session.Token.IsCancellationRequested;

    private void SetImageError(ProfileImageKind kind, bool value)
    {
        switch (kind)
        {
            case ProfileImageKind.Avatar:
                _showProfileImageError = value;
                break;
            case ProfileImageKind.Banner:
                _showBannerImageError = value;
                break;
            case ProfileImageKind.Portrait:
                _showPortraitImageError = value;
                break;
        }
    }

    private static string GetProfileImageName(ProfileImageKind kind)
        => kind switch
        {
            ProfileImageKind.Avatar => "picture",
            ProfileImageKind.Banner => "banner",
            ProfileImageKind.Portrait => "portrait",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

    private Task<bool> SubmitProfileMediaAsync(ProfileEditorSession session, ProfileMediaDraftEntry entry)
        => SubmitProfileOperationAsync(session, token =>
        {
            ProfileMediaChange change = entry.Change;
            if (session.Group is { } group)
                return change.IsClear
                    ? _profileMediaClient.ClearGroupImageAsync(group, entry.Kind, token)
                    : _profileMediaClient.UploadGroupImageAsync(group, entry.Kind, change.Bytes!, token);
            return change.IsClear
                ? _profileMediaClient.ClearUserImageAsync(entry.Kind, token)
                : _profileMediaClient.UploadUserImageAsync(entry.Kind, change.Bytes!, token);
        }, $"save profile {GetProfileImageName(entry.Kind)}", "Could not update the profile image. Please try again.");

    private Task<bool> SubmitSettingsAsync(ProfileEditorSession session, ProfileEditorSettings settings,
        ProfilePresentation presentation, bool groupIsHidden)
        => SubmitProfileOperationAsync(session, async token =>
        {
            ProfileUpdate update = settings.ToUpdate();
            if (session.Group is { } group)
            {
                await _apiController.GroupSetProfile(update.ToGroupDto(group, groupIsHidden), token).ConfigureAwait(false);
                Mediator.Publish(new ClearProfileGroupDataMessage(group));
            }
            else
                await _apiController.UserSetProfile(update.ToUserDto(session.User!, presentation), token).ConfigureAwait(false);
        }, "update profile settings", "Could not update the profile. Please try again.");

    private Task<bool> SubmitProfileFrameAsync(ProfileEditorSession session, ProfileFrameKind kind, ProfileFrameDto? frame)
        => SubmitProfileOperationAsync(session, token => _profileMediaClient.SaveFrameAsync(kind, frame, token),
            $"save {kind} profile frame", "Could not save your profile frame. Please try again.");

    private async Task<bool> SubmitProfileOperationAsync(ProfileEditorSession session,
        Func<CancellationToken, Task> submit, string operation, string errorMessage)
    {
        try
        {
            await session.SubmitAsync(_profileUpdateLock, submit).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (session.Token.IsCancellationRequested)
                return false;
            _logger.LogWarning(ex, "Failed to {ProfileOperation}", operation);
            if (session.Group is { } group)
                Mediator.Publish(new ClearProfileGroupDataMessage(group));
            else
                Mediator.Publish(new ClearProfileUserDataMessage(session.User));
            string message = ex is HubException or ProfileMediaRequestException ? ex.Message : errorMessage;
            await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                if (IsCurrentEditor(session))
                    _notificationService.ShowErrorNotification("Profile update failed", message);
            }).ConfigureAwait(false);
            return false;
        }
    }

    private async Task SubmitVanityColorsAsync(VanityState state)
    {
        if (_editorSession is not { } session)
            return;
        string text = state.TextEnabled ? UIColors.RgbaToHex(state.TextColor) : string.Empty;
        string glow = state.GlowEnabled ? UIColors.RgbaToHex(state.GlowColor) : string.Empty;
        await SubmitProfileOperationAsync(session, _ => _apiController.UserUpdateVanityColors(new(text, glow)),
            "update profile vanity colors", "Could not update your vanity colors. Please try again.").ConfigureAwait(false);
    }
}
