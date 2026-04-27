namespace LightlessSync.Services.Profiles;

public record LightlessGroupProfileData(
    bool IsDisabled,
    bool IsNsfw,
    string Base64ProfilePicture,
    string Base64BannerPicture,
    string Description,
    IReadOnlyList<int> Tags,
    ProfileColorsInfo? Colors = null,
    ProfileHousingAddress? HousingAddress = null,
    ProfileWorldInfo? WorldInfo = null,
    ProfileTimeInfo? TimeInfo = null,
    byte[]? ProfileImageBytes = null,
    byte[]? BannerImageBytes = null)
{
    public Lazy<byte[]> ProfileImageData { get; } = new(() => ProfileImageBytes ?? ConvertSafe(Base64ProfilePicture));
    public Lazy<byte[]> BannerImageData { get; } = new(() => BannerImageBytes ?? ConvertSafe(Base64BannerPicture));

    private static byte[] ConvertSafe(string value) => string.IsNullOrEmpty(value)
        ? Array.Empty<byte>()
        : Convert.FromBase64String(value);
}
