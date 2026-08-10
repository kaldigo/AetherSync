using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data;
using LightlessSync.Services.Images;
using LightlessSync.Services.Profiles;
using LightlessSync.UI.Components.Selection;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using System.Numerics;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private const string ProfileImagePreviewScope = "profile-editor-preview";
    private readonly CenteredModal _profileImageEditorModal = new();
    private ProfileImageEditorSession? _profileImageEditorSession;
    private CancellationTokenSource? _profileImageLoadCts;
    private int _profileImageLoadVersion;
    private bool _profileImageEditorCloseRequested;

    private readonly record struct ProfileImageEditorTarget(
        ProfileImageKind Kind,
        int OpenVersion,
        GroupData? Group);

    private sealed class ProfileImageEditorSession(
        ProfileImageEditorTarget target,
        ProfileImageSource source,
        ImageAsset previewAsset)
    {
        public ProfileImageEditorTarget Target { get; } = target;
        public ProfileImageSource Source { get; } = source;
        public ImageAsset PreviewAsset { get; } = previewAsset;
        public CancellationTokenSource WorkCts { get; } = new();
        public ProfileImageCrop Crop { get; set; } = ProfileImageCrop.Centered;
        public bool IsApplying { get; set; }
        public string Error { get; set; } = string.Empty;
    }

    private void BeginUserImageEdit(string path, ProfileImageKind kind, int openVersion)
        => BeginProfileImageEdit(path, new ProfileImageEditorTarget(kind, openVersion, Group: null));

    private void BeginGroupImageEdit(string path, ProfileImageKind kind, GroupData group, int openVersion)
        => BeginProfileImageEdit(path, new ProfileImageEditorTarget(kind, openVersion, group));

    private void BeginProfileImageEdit(string path, ProfileImageEditorTarget target)
    {
        if (!IsCurrentImageEditorTarget(target))
            return;

        CancelProfileImageLoad();
        CancellationTokenSource loadCts = new();
        _profileImageLoadCts = loadCts;
        int loadVersion = ++_profileImageLoadVersion;
        SetImageError(target.Kind == ProfileImageKind.Banner, false);
        _ = PrepareProfileImageEditorAsync(path, target, loadVersion, loadCts);
    }

    private async Task PrepareProfileImageEditorAsync(
        string path,
        ProfileImageEditorTarget target,
        int loadVersion,
        CancellationTokenSource loadCts)
    {
        try
        {
            ProfileImageSource source = await ProfileImageInput.ReadAsync(path, loadCts.Token).ConfigureAwait(false);
            await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                if (loadVersion != _profileImageLoadVersion
                    || !ReferenceEquals(_profileImageLoadCts, loadCts)
                    || !IsCurrentImageEditorTarget(target))
                {
                    return;
                }

                ReleaseProfileImageEditorSession();
                ImageAsset preview = _imageAssets.GetTransient(
                    ProfileImagePreviewScope,
                    source.PreviewBytes,
                    ProfileImageInput.PreviewLimits);
                _profileImageEditorSession = new ProfileImageEditorSession(target, source, preview);
                _profileImageEditorModal.Open();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (loadCts.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _logger.LogDebug(ex, "Rejected local profile image {ImagePath}", path);
            await ShowProfileImageInputErrorAsync(target, loadVersion).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to prepare local profile image {ImagePath}", path);
            await ShowProfileImageInputErrorAsync(target, loadVersion).ConfigureAwait(false);
        }
        finally
        {
            if (ReferenceEquals(_profileImageLoadCts, loadCts))
                _profileImageLoadCts = null;
            loadCts.Dispose();
        }
    }

    private Task ShowProfileImageInputErrorAsync(ProfileImageEditorTarget target, int loadVersion)
        => _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            if (loadVersion == _profileImageLoadVersion && IsCurrentImageEditorTarget(target))
                SetImageError(target.Kind == ProfileImageKind.Banner, true);
        });

    private void DrawProfileImageEditor(float scale)
    {
        if (_profileImageEditorSession is not { } session)
            return;

        if (!_profileImageEditorCloseRequested && !IsCurrentImageEditorTarget(session.Target))
            CloseProfileImageEditor();

        string title = session.Target.Kind == ProfileImageKind.Avatar
            ? "Edit Profile Picture###LightlessSyncProfileImageEditor"
            : "Edit Profile Banner###LightlessSyncProfileImageEditor";
        Size target = ProfileImageProcessor.GetTargetSize(session.Target.Kind);
        Vector2 previewSize = GetProfileImageEditorPreviewSize(target, scale);
        Vector2 minimumSize = new(680f * scale, previewSize.Y + 150f * scale);
        Vector2 maximumSize = new(minimumSize.X, ImGui.GetMainViewport().WorkSize.Y);
        bool drawn = _profileImageEditorModal.Draw(
            title,
            minimumSize,
            maximumSize,
            () =>
            {
                if (_profileImageEditorCloseRequested)
                    ImGui.CloseCurrentPopup();
                else
                    DrawProfileImageEditorContent(session, target, previewSize, scale);
            },
            ImGuiWindowFlags.Popup | ImGuiWindowFlags.Modal | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings);

        if (ReferenceEquals(_profileImageEditorSession, session)
            && (_profileImageEditorCloseRequested || !drawn))
        {
            ReleaseProfileImageEditorSession();
        }
    }

    private void DrawProfileImageEditorContent(
        ProfileImageEditorSession session,
        Size target,
        Vector2 previewSize,
        float scale)
    {
        bool isBanner = session.Target.Kind == ProfileImageKind.Banner;
        ImGui.TextColored(UIColors.Get("LightlessBlue"), isBanner ? "Crop profile banner" : "Crop profile picture");
        ImGui.TextDisabled("Drag the image to position it. Use zoom for a tighter crop.");
        ImGuiHelpers.ScaledDummy(6f);

        IDalamudTextureWrap? texture = _imageAssets.GetTexture(session.PreviewAsset);
        DrawProfileImageCropCanvas(session, texture, target, previewSize, scale);

        ImGuiHelpers.ScaledDummy(6f);
        float zoom = session.Crop.Zoom;
        ImGui.SetNextItemWidth(-1f);
        using (ImRaii.Disabled(session.IsApplying || texture is null))
        {
            if (ImGui.SliderFloat("Zoom", ref zoom, ProfileImageCrop.MinZoom, ProfileImageCrop.MaxZoom, "%.1fx"))
            {
                session.Crop = session.Crop.WithZoom(
                    zoom,
                    session.Source.Width,
                    session.Source.Height,
                    target.Width,
                    target.Height);
            }
        }

        if (!string.IsNullOrEmpty(session.Error))
            UiSharedService.ColorTextWrapped(session.Error, ImGuiColors.DalamudRed);

        using (ImRaii.Disabled(session.IsApplying || texture is null))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Undo, "Reset"))
                session.Crop = ProfileImageCrop.Centered;
        }

        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Cancel"))
        {
            ImGui.CloseCurrentPopup();
            CloseProfileImageEditor(releaseImmediately: true);
            return;
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(session.IsApplying || texture is null))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Check, session.IsApplying ? "Applying..." : "Apply"))
                _ = ApplyProfileImageEditAsync(session);
        }
    }

    private static Vector2 GetProfileImageEditorPreviewSize(Size target, float scale)
    {
        float maxWidth = 620f * scale;
        float maxHeight = 420f * scale;
        float aspect = (float)target.Width / target.Height;
        float width = MathF.Min(maxWidth, maxHeight * aspect);
        return new Vector2(width, width / aspect);
    }

    private static void DrawProfileImageCropCanvas(
        ProfileImageEditorSession session,
        IDalamudTextureWrap? texture,
        Size target,
        Vector2 previewSize,
        float scale)
    {
        Vector2 imageMin = ImGui.GetCursorScreenPos();
        using (ImRaii.Disabled(session.IsApplying || texture is null))
        {
            ImGui.InvisibleButton("##ProfileImageCropCanvas", previewSize);
        }

        bool hovered = ImGui.IsItemHovered();
        bool active = ImGui.IsItemActive();
        ImDrawListPtr drawList = ImGui.GetWindowDrawList();
        Vector2 imageMax = imageMin + previewSize;

        if (texture is not null)
        {
            (Vector2 uvMin, Vector2 uvMax) = session.Crop.GetUv(
                session.Source.Width,
                session.Source.Height,
                target.Width,
                target.Height);
            drawList.AddImage(texture.Handle, imageMin, imageMax, uvMin, uvMax);

            if (!session.IsApplying && active)
            {
                Vector2 mouseDelta = ImGui.GetIO().MouseDelta;
                if (mouseDelta != Vector2.Zero)
                {
                    session.Crop = session.Crop.Pan(
                        mouseDelta,
                        previewSize,
                        session.Source.Width,
                        session.Source.Height,
                        target.Width,
                        target.Height);
                }
            }

            if (!session.IsApplying && hovered)
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeAll);
                float wheel = ImGui.GetIO().MouseWheel;
                if (MathF.Abs(wheel) > float.Epsilon)
                {
                    session.Crop = session.Crop.WithZoom(
                        session.Crop.Zoom + wheel * 0.2f,
                        session.Source.Width,
                        session.Source.Height,
                        target.Width,
                        target.Height);
                }
            }
        }
        else
        {
            drawList.AddRectFilled(imageMin, imageMax, ImGui.GetColorU32(ImGuiCol.FrameBg), 4f * scale);
            string loadingText = "Preparing preview...";
            Vector2 textSize = ImGui.CalcTextSize(loadingText);
            drawList.AddText(imageMin + (previewSize - textSize) * 0.5f, ImGui.GetColorU32(ImGuiCol.TextDisabled), loadingText);
        }

        drawList.AddRect(imageMin, imageMax, ImGui.GetColorU32(ImGuiCol.Border), 4f * scale);
    }

    private async Task ApplyProfileImageEditAsync(ProfileImageEditorSession session)
    {
        if (session.IsApplying || !IsCurrentImageEditorTarget(session.Target))
            return;

        session.IsApplying = true;
        session.Error = string.Empty;
        try
        {
            byte[] bytes = await ProfileImageProcessor.RenderAsync(
                session.Source,
                session.Crop,
                session.Target.Kind,
                session.WorkCts.Token).ConfigureAwait(false);
            bool isCurrent = await _dalamudUtilService.RunOnFrameworkThread(
                () => ReferenceEquals(_profileImageEditorSession, session)
                    && IsCurrentImageEditorTarget(session.Target)).ConfigureAwait(false);
            if (!isCurrent)
                return;

            bool isBanner = session.Target.Kind == ProfileImageKind.Banner;
            ProfileUpdate update = isBanner ? ProfileUpdate.ReplaceBanner(bytes) : ProfileUpdate.ReplaceAvatar(bytes);
            bool updated = session.Target.Group is { } group
                ? await SubmitGroupUpdateAsync(
                    group,
                    update,
                    isBanner ? "update syncshell profile banner" : "update syncshell profile picture",
                    session.WorkCts.Token).ConfigureAwait(false)
                : await SubmitUserUpdateAsync(
                    update,
                    isBanner ? "update profile banner" : "update profile picture",
                    session.WorkCts.Token).ConfigureAwait(false);

            await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                if (!ReferenceEquals(_profileImageEditorSession, session)
                    || !IsCurrentImageEditorTarget(session.Target))
                {
                    return;
                }

                session.IsApplying = false;
                if (!updated)
                {
                    session.Error = "Could not apply this image. Please try again.";
                    return;
                }

                SetImageError(isBanner, false);
                CloseProfileImageEditor();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (session.WorkCts.IsCancellationRequested)
        {
        }
        catch (InvalidDataException ex)
        {
            _logger.LogDebug(ex, "Failed to process local profile image");
            await ShowProfileImageProcessingErrorAsync(session).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to apply local profile image");
            await ShowProfileImageProcessingErrorAsync(session).ConfigureAwait(false);
        }
        finally
        {
            if (!ReferenceEquals(_profileImageEditorSession, session))
                session.WorkCts.Dispose();
        }
    }

    private Task ShowProfileImageProcessingErrorAsync(ProfileImageEditorSession session)
        => _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            if (!ReferenceEquals(_profileImageEditorSession, session))
                return;

            session.IsApplying = false;
            session.Error = "Could not process this image. Choose another file and try again.";
        });

    private bool IsCurrentImageEditorTarget(ProfileImageEditorTarget target)
        => target.Group is { } group
            ? IsCurrentGroupEditor(group, target.OpenVersion)
            : IsCurrentUserEditor(target.OpenVersion);

    private void CloseProfileImageEditor(bool releaseImmediately = false)
    {
        CancelProfileImageLoad();
        _profileImageLoadVersion++;
        if (_profileImageEditorSession is not { } session)
        {
            _profileImageEditorModal.Close();
            return;
        }

        session.WorkCts.Cancel();
        if (releaseImmediately)
            ReleaseProfileImageEditorSession();
        else
            _profileImageEditorCloseRequested = true;
    }

    private void ReleaseProfileImageEditorSession()
    {
        _profileImageEditorModal.Close();
        if (_profileImageEditorSession is { } session)
        {
            session.WorkCts.Cancel();
            if (!session.IsApplying)
                session.WorkCts.Dispose();
            _imageAssets.Remove(session.PreviewAsset);
        }
        _profileImageEditorSession = null;
        _profileImageEditorCloseRequested = false;
    }

    private void CancelProfileImageLoad()
    {
        _profileImageLoadCts?.Cancel();
        _profileImageLoadCts = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            CloseProfileImageEditor(releaseImmediately: true);
        base.Dispose(disposing);
    }
}
