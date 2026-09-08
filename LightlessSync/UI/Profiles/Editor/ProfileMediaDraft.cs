using LightlessSync.Services.Images;

namespace LightlessSync.UI;

internal sealed class ProfileMediaDraft
{
    private readonly Dictionary<ProfileImageKind, ProfileMediaChange> _changes = [];
    private long _version;

    public bool HasChanges => _changes.Count > 0;

    public bool TryGet(ProfileImageKind kind, out ProfileMediaChange change)
        => _changes.TryGetValue(kind, out change);

    public ProfileMediaChange Replace(ProfileImageKind kind, byte[] bytes, ImageAsset previewImage)
    {
        ProfileMediaChange change = new(++_version, bytes, previewImage);
        _changes[kind] = change;
        return change;
    }

    public ProfileMediaChange Clear(ProfileImageKind kind)
    {
        ProfileMediaChange change = new(++_version, Bytes: null, ImageAsset.Empty);
        _changes[kind] = change;
        return change;
    }

    public bool Remove(ProfileImageKind kind, ProfileMediaChange? expected, out ImageAsset previewImage)
    {
        if (!_changes.TryGetValue(kind, out ProfileMediaChange current)
            || expected is { } expectedChange && current.Version != expectedChange.Version)
        {
            previewImage = ImageAsset.Empty;
            return false;
        }

        _changes.Remove(kind);
        previewImage = current.PreviewImage;
        return true;
    }

    public IReadOnlyList<ImageAsset> Reset()
    {
        ImageAsset[] images = [.. _changes.Values
            .Select(change => change.PreviewImage)
            .Where(image => !image.IsEmpty)
            .Distinct()];
        _changes.Clear();
        return images;
    }

    public ProfileImageOverride GetPreview(ProfileImageKind kind)
        => _changes.TryGetValue(kind, out ProfileMediaChange change)
            ? new ProfileImageOverride(IsSet: true, change.PreviewImage)
            : default;

    public IReadOnlyList<ProfileMediaDraftEntry> Capture()
        => [.. _changes
            .OrderBy(entry => entry.Key)
            .Select(entry => new ProfileMediaDraftEntry(entry.Key, entry.Value))];
}

internal readonly record struct ProfileMediaChange(long Version, byte[]? Bytes, ImageAsset PreviewImage)
{
    public bool IsClear => Bytes is null;
}

internal readonly record struct ProfileMediaDraftEntry(ProfileImageKind Kind, ProfileMediaChange Change);

internal readonly record struct ProfileImageOverride(bool IsSet, ImageAsset Image)
{
    public ImageAsset Apply(ImageAsset current)
        => IsSet ? Image : current;
}
