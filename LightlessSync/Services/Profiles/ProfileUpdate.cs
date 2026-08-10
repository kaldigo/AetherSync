using LightlessSync.API.Data;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.Profile;
using LightlessSync.API.Dto.User;

namespace LightlessSync.Services.Profiles;

/// <summary> describes a partial profile update where null fields remain unchanged and empty media fields clear the image </summary>
internal readonly record struct ProfileUpdate(
    string? Description = null,
    int[]? Tags = null,
    string? AvatarBase64 = null,
    string? BannerBase64 = null,
    bool? IsNSFW = null,
    bool? IsDisabled = null,
    ProfileColorsDto? Colors = null,
    ProfileHousingDto? Housing = null,
    ProfileWorldDto? World = null,
    ProfileTimeDto? Time = null)
{
    public static ProfileUpdate ReplaceAvatar(byte[] bytes)
        => new(AvatarBase64: EncodeImage(bytes));

    public static ProfileUpdate ClearAvatar()
        => new(AvatarBase64: string.Empty);

    public static ProfileUpdate ReplaceBanner(byte[] bytes)
        => new(BannerBase64: EncodeImage(bytes));

    public static ProfileUpdate ClearBanner()
        => new(BannerBase64: string.Empty);

    public UserProfileDto ToUserDto(UserData user)
        => new(
            user,
            Disabled: false,
            IsNSFW: IsNSFW,
            ProfilePictureBase64: AvatarBase64,
            BannerPictureBase64: BannerBase64,
            Description: Description,
            Tags: Tags,
            Colors: Colors,
            Housing: Housing,
            World: World,
            Time: Time);

    public GroupProfileDto ToGroupDto(GroupData group)
        => new(
            group,
            Description: Description,
            Tags: Tags,
            PictureBase64: AvatarBase64,
            BannerBase64: BannerBase64,
            IsNsfw: IsNSFW,
            IsDisabled: IsDisabled,
            Colors: Colors,
            Housing: Housing,
            World: World,
            Time: Time);

    private static string EncodeImage(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0)
            throw new ArgumentException("Replacement image data must not be empty", nameof(bytes));

        return Convert.ToBase64String(bytes);
    }
}
