using LightlessSync.Services.Images;

namespace LightlessSync.Services.Profiles;

public record LightlessUserProfileData(
    bool IsModerationDisabled,
    bool IsNSFW,
    ImageAsset AvatarImage,
    ImageAsset BannerImage,
    ImageAsset PortraitImage,
    ImageAsset PortraitFrameImage,
    ImageAsset QuickProfileFrameImage,
    string Description,
    IReadOnlyList<int> Tags,
    ProfileColorsInfo? Colors = null,
    ProfileLocationInfo Location = default,
    ProfilePresentation Presentation = default,
    ProfileDataState State = ProfileDataState.Ready)
{
    public bool HasCustomAvatar { get; init; }

    public ProfileHousingAddress? HousingAddress => Location.Housing;
    public ProfileWorldInfo? WorldInfo => Location.World;
    public ProfileTimeInfo? TimeInfo => Location.Time;
}
