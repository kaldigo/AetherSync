using LightlessSync.API.Data;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.Profile;
using LightlessSync.API.Dto.User;

namespace LightlessSync.Services.Profiles;

/// <summary> describes a partial profile metadata update where null fields remain unchanged </summary>
internal readonly record struct ProfileUpdate(
    string? Description = null,
    int[]? Tags = null,
    ProfileLayoutMode? Layout = null,
    ProfileOpenMode? OpenMode = null,
    bool? IsNSFW = null,
    bool? IsDisabled = null,
    ProfileColorsDto? Colors = null,
    ProfileHousingDto? Housing = null,
    ProfileWorldDto? World = null,
    ProfileTimeDto? Time = null)
{
    public UserProfileDto ToUserDto(UserData user)
    {
        if (IsDisabled.HasValue)
            throw new InvalidOperationException("User profile updates do not support disabled state");

        return new(
            user,
            Disabled: false,
            IsNSFW: IsNSFW,
            Description: Description,
            Tags: Tags,
            Colors: Colors,
            Housing: Housing,
            World: World,
            Time: Time,
            Layout: Layout,
            OpenMode: OpenMode);
    }

    public GroupProfileDto ToGroupDto(GroupData group)
    {
        if (Layout.HasValue || OpenMode.HasValue)
            throw new InvalidOperationException("Group profile updates do not support portrait presentation");

        return new(
            group,
            Description: Description,
            Tags: Tags,
            IsNsfw: IsNSFW,
            IsDisabled: IsDisabled,
            Colors: Colors,
            Housing: Housing,
            World: World,
            Time: Time);
    }
}
