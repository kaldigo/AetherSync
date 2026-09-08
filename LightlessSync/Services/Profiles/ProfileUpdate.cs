using LightlessSync.API.Data;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.Profile;
using LightlessSync.API.Dto.User;

namespace LightlessSync.Services.Profiles;

/// <summary> describes a partial profile metadata update where null fields remain unchanged </summary>
internal readonly record struct ProfileUpdate(
    string? Description = null,
    int[]? Tags = null,
    bool? IsNSFW = null,
    ProfileColorsDto? Colors = null,
    ProfileHousingDto? Housing = null,
    ProfileWorldDto? World = null,
    ProfileTimeDto? Time = null)
{
    public UserProfileDto ToUserDto(UserData user, ProfilePresentation presentation)
        => new(
            user,
            IsModerationDisabled: false,
            IsNSFW: IsNSFW,
            Description: Description,
            Tags: Tags,
            Colors: Colors,
            Housing: Housing,
            World: World,
            Time: Time,
            Presentation: ProfileDtoMapper.ToDto(presentation));

    public GroupProfileDto ToGroupDto(GroupData group, bool isHidden)
        => new(
            group,
            Description: Description,
            Tags: Tags,
            IsNsfw: IsNSFW,
            IsHidden: isHidden,
            Colors: Colors,
            Housing: Housing,
            World: World,
            Time: Time);
}
