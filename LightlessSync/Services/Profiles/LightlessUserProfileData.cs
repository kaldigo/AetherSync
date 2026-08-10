using LightlessSync.Services.Images;

namespace LightlessSync.Services.Profiles;

public record LightlessUserProfileData(
    bool IsFlagged,
    bool IsNSFW,
    ImageAsset AvatarImage,
    ImageAsset SupporterImage,
    ImageAsset BannerImage,
    string Description,
    IReadOnlyList<int> Tags,
    ProfileColorsInfo? Colors = null,
    ProfileHousingAddress? HousingAddress = null,
    ProfileWorldInfo? WorldInfo = null,
    ProfileTimeInfo? TimeInfo = null,
    ProfileDataState State = ProfileDataState.Ready);
