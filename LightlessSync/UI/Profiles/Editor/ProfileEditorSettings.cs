using LightlessSync.API.Dto.Profile;
using LightlessSync.Services.Profiles;
using System.Numerics;

namespace LightlessSync.UI;

internal readonly record struct ProfileEditorColors(
    bool BackgroundEnabled,
    Vector4 BackgroundColor,
    bool AccentEnabled,
    Vector4 AccentColor)
{
    public bool HasSameValues(ProfileEditorColors other)
        => BackgroundEnabled == other.BackgroundEnabled && AccentEnabled == other.AccentEnabled
            && (!BackgroundEnabled || BackgroundColor == other.BackgroundColor)
            && (!AccentEnabled || AccentColor == other.AccentColor);
}

internal readonly record struct ProfileEditorSettings(
    string Description,
    IReadOnlyList<int> Tags,
    ProfileEditorColors Colors,
    ProfileLocationInfo Location,
    bool IsNsfw)
{
    public ProfileEditorSettings Snapshot()
        => this with { Tags = Tags.Count == 0 ? [] : [.. Tags] };

    public bool HasSameValues(in ProfileEditorSettings other)
        => string.Equals(Description, other.Description, StringComparison.Ordinal)
            && TagsEqual(Tags, other.Tags)
            && Colors.HasSameValues(other.Colors)
            && Location == other.Location
            && IsNsfw == other.IsNsfw;

    public ProfileUpdate ToUpdate()
        => new(
            Description: Description,
            Tags: GetTagArray(),
            IsNSFW: IsNsfw,
            Colors: ToColorsDto(),
            Housing: ProfileDtoMapper.ToDto(Location.Housing),
            World: ProfileDtoMapper.ToDto(Location.World),
            Time: ProfileDtoMapper.ToDto(Location.Time));

    private ProfileColorsDto ToColorsDto()
        => new(
            Colors.BackgroundEnabled ? UIColors.RgbaToHex(Colors.BackgroundColor) : string.Empty,
            Colors.AccentEnabled ? UIColors.RgbaToHex(Colors.AccentColor) : string.Empty);

    private int[] GetTagArray()
        => Tags as int[] ?? [.. Tags];

    internal static bool TagsEqual(IReadOnlyList<int> left, IReadOnlyList<int> right)
    {
        if (left.Count != right.Count)
            return false;

        for (int index = 0; index < left.Count; index++)
        {
            if (left[index] != right[index])
                return false;
        }

        return true;
    }
}
