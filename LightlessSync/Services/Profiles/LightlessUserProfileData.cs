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
    ProfileHousingAddress? HousingAddress = null,
    ProfileWorldInfo? WorldInfo = null,
    ProfileTimeInfo? TimeInfo = null,
    ProfileLayoutMode Layout = ProfileLayoutMode.Standard,
    ProfileOpenMode OpenMode = ProfileOpenMode.FullProfile,
    ProfileDataState State = ProfileDataState.Ready);
