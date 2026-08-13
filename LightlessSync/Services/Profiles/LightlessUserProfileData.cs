using LightlessSync.API.Dto.Profile;
using LightlessSync.Services.Images;

namespace LightlessSync.Services.Profiles;

public record LightlessUserProfileData(
    bool IsFlagged,
    bool IsNSFW,
    ImageAsset AvatarImage,
    ImageAsset BannerImage,
    ImageAsset PortraitImage,
    ImageAsset PortraitFrameImage,
    string Description,
    IReadOnlyList<int> Tags,
    ProfileColorsInfo? Colors = null,
    ProfileLocationInfo Location = default,
    ProfileLayoutMode Layout = ProfileLayoutMode.Standard,
    ProfileOpenMode OpenMode = ProfileOpenMode.FullProfile,
    ProfileDataState State = ProfileDataState.Ready)
{
    public ProfileHousingAddress? HousingAddress => Location.Housing;
    public ProfileWorldInfo? WorldInfo => Location.World;
    public ProfileTimeInfo? TimeInfo => Location.Time;
}
