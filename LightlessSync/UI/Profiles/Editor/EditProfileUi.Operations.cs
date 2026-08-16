using LightlessSync.API.Data;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Profiles;
using LightlessSync.WebAPI;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private Task SubmitProfileMediaChangeAsync(
        ProfileImageKind kind,
        ProfileMediaChange change,
        GroupData? group,
        CancellationToken cancellationToken)
    {
        if (group is not null)
        {
            return change.IsClear
                ? _profileMediaClient.ClearGroupImageAsync(group, kind, cancellationToken)
                : _profileMediaClient.UploadGroupImageAsync(group, kind, change.Bytes!, cancellationToken);
        }

        return change.IsClear
            ? _profileMediaClient.ClearUserImageAsync(kind, cancellationToken)
            : _profileMediaClient.UploadUserImageAsync(kind, change.Bytes!, cancellationToken);
    }

    private bool IsCurrentUserEditor(int openVersion)
        => _editorSessionActive && _mode == ProfileEditorMode.User && openVersion == _profileOpenVersion;

    private bool IsCurrentGroupEditor(GroupData group, int openVersion)
        => _editorSessionActive
            && _mode == ProfileEditorMode.Group
            && openVersion == _profileOpenVersion
            && string.Equals(_groupInfo?.Group.GID, group.GID, StringComparison.Ordinal);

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

    private async Task<bool> SubmitUserUpdateAsync(
        ProfileUpdate update,
        ProfilePresentation presentation,
        string operation,
        CancellationToken cancellationToken = default)
    {
        UserData user = new(_apiController.UID);
        await _profileUpdateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _apiController.UserSetProfile(update.ToUserDto(user, presentation), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (HubException ex)
        {
            _logger.LogWarning(ex, "Server rejected profile operation {ProfileOperation}", operation);
            Mediator.Publish(new ClearProfileUserDataMessage(user));
            await ShowProfileUpdateErrorAsync(ex.Message).ConfigureAwait(false);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to {ProfileOperation}", operation);
            Mediator.Publish(new ClearProfileUserDataMessage(user));
            await ShowProfileUpdateErrorAsync("Could not update your profile. Please try again.").ConfigureAwait(false);
            return false;
        }
        finally
        {
            _profileUpdateLock.Release();
        }
    }

    private async Task<bool> SubmitGroupUpdateAsync(
        GroupData group,
        ProfileUpdate update,
        bool isHidden,
        string operation,
        CancellationToken cancellationToken = default)
    {
        await _profileUpdateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _apiController.GroupSetProfile(update.ToGroupDto(group, isHidden), cancellationToken).ConfigureAwait(false);
            Mediator.Publish(new ClearProfileGroupDataMessage(group));
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (HubException ex)
        {
            _logger.LogWarning(ex, "Server rejected profile operation {ProfileOperation} for group {GroupGid}", operation, group.GID);
            Mediator.Publish(new ClearProfileGroupDataMessage(group));
            await ShowProfileUpdateErrorAsync(ex.Message).ConfigureAwait(false);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to {ProfileOperation} for group {GroupGid}", operation, group.GID);
            Mediator.Publish(new ClearProfileGroupDataMessage(group));
            await ShowProfileUpdateErrorAsync("Could not update the syncshell profile. Please try again.").ConfigureAwait(false);
            return false;
        }
        finally
        {
            _profileUpdateLock.Release();
        }
    }

    private async Task<bool> SubmitProfileMediaAsync(
        Func<Task> submit,
        string operation,
        CancellationToken cancellationToken)
    {
        await _profileUpdateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await submit().ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (ProfileMediaRequestException ex)
        {
            _logger.LogWarning(ex, "Server rejected profile media operation {ProfileOperation}", operation);
            await ShowProfileUpdateErrorAsync(ex.Message).ConfigureAwait(false);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to {ProfileOperation}", operation);
            await ShowProfileUpdateErrorAsync("Could not update the profile image. Please try again.").ConfigureAwait(false);
            return false;
        }
        finally
        {
            _profileUpdateLock.Release();
        }
    }

    private async Task SubmitVanityColorsAsync(VanityState state)
    {
        string text = state.TextEnabled ? UIColors.RgbaToHex(state.TextColor) : string.Empty;
        string glow = state.GlowEnabled ? UIColors.RgbaToHex(state.GlowColor) : string.Empty;

        await _profileUpdateLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _apiController.UserUpdateVanityColors(new(text, glow)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update profile vanity colors");
            await ShowProfileUpdateErrorAsync("Could not update your vanity colors. Please try again.").ConfigureAwait(false);
        }
        finally
        {
            _profileUpdateLock.Release();
        }
    }

    private Task ShowProfileUpdateErrorAsync(string message)
        => _dalamudUtilService.RunOnFrameworkThread(
            () => _notificationService.ShowErrorNotification("Profile update failed", message));

}
