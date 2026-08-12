using LightlessSync.Services.Images;

namespace LightlessSync.Services.Profiles;

public record LightlessGroupProfileData(
    bool IsDisabled,
    bool IsNSFW,
    ImageAsset AvatarImage,
    ImageAsset BannerImage,
    string Description,
    IReadOnlyList<int> Tags,
    ProfileColorsInfo? Colors = null,
    ProfileHousingAddress? HousingAddress = null,
    ProfileWorldInfo? WorldInfo = null,
    ProfileTimeInfo? TimeInfo = null,
    int? MemberCount = null,
    ProfileDataState State = ProfileDataState.Ready);
