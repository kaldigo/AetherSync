using LightlessSync.API.Dto.Profile;

namespace LightlessSync.Services.Profiles;

public readonly record struct ProfilePresentation(
    ProfileLayoutMode Layout = ProfileLayoutMode.Standard,
    ProfileOpenMode OpenMode = ProfileOpenMode.FullProfile,
    ProfileSide ProfileSide = default,
    ProfileSide QuickProfileSide = default,
    int QuickProfileContentOffset = 0)
{
    internal ProfilePresentation WithoutPortrait()
        => this with
        {
            Layout = ProfileLayoutMode.Standard,
            OpenMode = ProfileOpenMode.FullProfile
        };
}
