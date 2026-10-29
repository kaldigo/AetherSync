using LightlessSync.API.Dto.Profile;
using LightlessSync.Services.Images;

namespace LightlessSync.UI;

internal sealed class ProfileFrameDraft(ProfileFrameKind kind)
{
    public ProfileFrameDesign Design { get; } = new(kind);
    public ProfileFrameSnapshot? Saved { get; private set; }
    public ImageAsset PreviewAsset { get; set; }
    public CancellationTokenSource? LoadCancellation { get; set; }
    public bool IsLoaded { get; set; }
    public bool IsSaving { get; set; }
    public string Error { get; set; } = string.Empty;

    public ProfileFrameKind Kind => Design.Kind;

    public bool HasChanges
        => Design.IsEmpty
            ? Saved is not null
            : Saved is null || !Design.Matches(Saved);

    public ProfileImageOverride GetPreview()
        => HasChanges ? new ProfileImageOverride(IsSet: true, PreviewAsset) : default;

    public ProfileFrameDto? CaptureDto()
    {
        if (Design.IsEmpty)
            return null;

        ProfileFrameDto frame = Design.ToDto();
        return frame.BorderPixels.Any(pixel => pixel != 0) ? frame : null;
    }

    public void Load(ProfileFrameDto? frame)
    {
        Commit(frame);
        IsLoaded = true;
    }

    public void Commit(ProfileFrameDto? frame)
    {
        Design.Reset();
        if (frame is not null)
            Design.Restore(frame);

        Saved = frame is null ? null : Design.Capture();
        Error = string.Empty;
    }

    public void Revert()
    {
        Design.Reset();
        if (Saved is not null)
            Design.Restore(Saved);
    }

    public void Clear()
    {
        LoadCancellation?.Cancel();
        LoadCancellation = null;
        Saved = null;
        Design.Reset();
        IsLoaded = false;
        IsSaving = false;
        Error = string.Empty;
        PreviewAsset = ImageAsset.Empty;
    }
}
