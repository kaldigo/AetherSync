using LightlessSync.API.Data;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Profiles;
using Microsoft.Extensions.Logging;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private async Task SubmitUserImageClearAsync(bool isBanner, int openVersion)
    {
        if (!IsCurrentUserEditor(openVersion))
            return;

        ProfileUpdate update = isBanner ? ProfileUpdate.ClearBanner() : ProfileUpdate.ClearAvatar();
        bool updated = await SubmitUserUpdateAsync(
            update,
            isBanner ? "clear profile banner" : "clear profile picture").ConfigureAwait(false);
        if (!updated)
            return;

        await _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            if (IsCurrentUserEditor(openVersion))
                SetImageError(isBanner, false);
        }).ConfigureAwait(false);
    }

    private async Task SubmitGroupImageClearAsync(GroupData group, bool isBanner, int openVersion)
    {
        if (!IsCurrentGroupEditor(group, openVersion))
            return;

        ProfileUpdate update = isBanner ? ProfileUpdate.ClearBanner() : ProfileUpdate.ClearAvatar();
        bool updated = await SubmitGroupUpdateAsync(
            group,
            update,
            isBanner ? "clear syncshell profile banner" : "clear syncshell profile picture").ConfigureAwait(false);
        if (!updated)
            return;

        await _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            if (IsCurrentGroupEditor(group, openVersion))
                SetImageError(isBanner, false);
        }).ConfigureAwait(false);
    }

    private bool IsCurrentUserEditor(int openVersion)
        => _editorSessionActive && _mode == ProfileEditorMode.User && openVersion == _profileOpenVersion;

    private bool IsCurrentGroupEditor(GroupData group, int openVersion)
        => _editorSessionActive
            && _mode == ProfileEditorMode.Group
            && openVersion == _profileOpenVersion
            && string.Equals(_groupInfo?.Group.GID, group.GID, StringComparison.Ordinal);

    private void SetImageError(bool isBanner, bool value)
    {
        if (isBanner)
            _showBannerImageError = value;
        else
            _showProfileImageError = value;
    }

    private async Task SubmitUserVisibilityAsync(bool isNsfw)
    {
        await SubmitUserUpdateAsync(
            new ProfileUpdate(IsNSFW: isNsfw),
            "update profile visibility").ConfigureAwait(false);
    }

    private async Task<bool> SubmitUserUpdateAsync(
        ProfileUpdate update,
        string operation,
        CancellationToken cancellationToken = default)
    {
        UserData user = new(_apiController.UID);
        await _profileUpdateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _apiController.UserSetProfile(update.ToUserDto(user)).ConfigureAwait(false);
            Mediator.Publish(new ClearProfileUserDataMessage(user));
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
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
        string operation,
        CancellationToken cancellationToken = default)
    {
        await _profileUpdateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _apiController.GroupSetProfile(update.ToGroupDto(group)).ConfigureAwait(false);
            Mediator.Publish(new ClearProfileGroupDataMessage(group));
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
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
