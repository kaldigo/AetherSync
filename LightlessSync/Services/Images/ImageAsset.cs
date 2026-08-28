using LightlessSync.API.Dto.Profile;
using LightlessSync.WebAPI.SignalR;

namespace LightlessSync.Services.Images;

/// <summary> identifies an image managed by <see cref="ImageAssetService"/> </summary>
public readonly record struct ImageAsset(string Key)
{
    public static ImageAsset Empty => default;
    public bool IsEmpty => string.IsNullOrEmpty(Key);
}

/// <summary> limits encoded and decoded image input before creating a GPU texture </summary>
public readonly record struct ImageAssetLimits(int MaxBytes, int MaxWidth, int MaxHeight)
{
    public static ImageAssetLimits Default { get; } = new(2 * 1024 * 1024, 2048, 2048);
    public static ImageAssetLimits Thumbnail { get; } = new(2 * 1024 * 1024, 512, 512);
    public static ImageAssetLimits Banner { get; } = new(2 * 1024 * 1024, 840, 260);
    public static ImageAssetLimits Portrait { get; } = new(2000 * 1024, 512, 768);
    public static ImageAssetLimits PortraitFrame { get; } = new(2000 * 1024, 512, 768);
    public static ImageAssetLimits QuickProfileFrame { get; } = new(2000 * 1024, 784, 1184);

    public static ImageAssetLimits ForProfileFrame(ProfileFrameKind kind)
        => kind switch
        {
            ProfileFrameKind.Portrait => PortraitFrame,
            ProfileFrameKind.QuickProfile => QuickProfileFrame,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported profile frame kind"),
        };

    internal void Validate()
    {
        if (MaxBytes <= 0 || MaxWidth <= 0 || MaxHeight <= 0)
            throw new InvalidOperationException("Image limits must be positive");
    }
}

internal sealed record ImageAssetSource(
    Uri? Uri,
    ApiConnectionSession? Session,
    ImageAsset Fallback,
    ImageAssetLimits Limits,
    Func<byte[]>? LoadBytes,
    bool IsPinned)
{
    public static ImageAssetSource Embedded(Func<byte[]> loadBytes)
        => new(null, null, ImageAsset.Empty, ImageAssetLimits.Default, loadBytes, true);

    public static ImageAssetSource InMemory(Func<byte[]> loadBytes, ImageAssetLimits limits)
        => new(null, null, ImageAsset.Empty, limits, loadBytes, false);

    public static ImageAssetSource Remote(
        Uri uri,
        ApiConnectionSession? session,
        ImageAsset fallback,
        ImageAssetLimits limits)
        => new(uri, session, fallback, limits, null, false);
}
