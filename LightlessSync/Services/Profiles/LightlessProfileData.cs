using LightlessSync.Services.Profiles;

namespace LightlessSync.Services;

public record LightlessProfileData(
    bool IsFlagged,
    bool IsNSFW,
    string Base64ProfilePicture,
    string Base64SupporterPicture,
    string Base64BannerPicture,
    string Description,
    IReadOnlyList<int> Tags,
    ProfileColorsInfo? Colors = null,
    ProfileHousingAddress? HousingAddress = null,
    ProfileWorldInfo? WorldInfo = null,
    ProfileTimeInfo? TimeInfo = null,
    byte[]? ProfileImageBytes = null,
    byte[]? SupporterImageBytes = null,
    byte[]? BannerImageBytes = null)
{
    public Lazy<byte[]> ImageData { get; } = new(() => ProfileImageBytes ?? ConvertSafe(Base64ProfilePicture));
    public Lazy<byte[]> SupporterImageData { get; } = new(() => SupporterImageBytes ?? ConvertSafe(Base64SupporterPicture));
    public Lazy<byte[]> BannerImageData { get; } = new(() => BannerImageBytes ?? ConvertSafe(Base64BannerPicture));

    private static byte[] ConvertSafe(string value) => string.IsNullOrEmpty(value) ? Array.Empty<byte>() : Convert.FromBase64String(value);
}
