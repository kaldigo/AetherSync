using LightlessSync.Services.Images;

namespace LightlessSync.Services.Profiles;

public record LightlessGroupProfileData(
    bool IsHidden,
    bool IsModerationDisabled,
    bool IsNSFW,
    ImageAsset AvatarImage,
    ImageAsset BannerImage,
    string Description,
    IReadOnlyList<int> Tags,
    ProfileColorsInfo? Colors = null,
    ProfileLocationInfo Location = default,
    int? MemberCount = null,
    ProfileDataState State = ProfileDataState.Ready)
{
    public ProfileHousingAddress? HousingAddress => Location.Housing;
    public ProfileWorldInfo? WorldInfo => Location.World;
    public ProfileTimeInfo? TimeInfo => Location.Time;
}
