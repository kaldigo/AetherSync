using LightlessSync.Services.Images;
using LightlessSync.Services.Profiles;

namespace LightlessSync.Services;

public record LightlessProfileData(
    bool IsFlagged,
    bool IsNSFW,
    ImageAsset ProfileImage,
    ImageAsset SupporterImage,
    ImageAsset BannerImage,
    string Description,
    IReadOnlyList<int> Tags,
    ProfileColorsInfo? Colors = null,
    ProfileHousingAddress? HousingAddress = null,
    ProfileWorldInfo? WorldInfo = null,
    ProfileTimeInfo? TimeInfo = null);
