using LightlessSync.API.Dto.Profile;

namespace LightlessSync.Services.Profiles;

/// <summary> maps client profile values to partial update payloads </summary>
internal static class ProfileDtoMapper
{
    public static ProfilePresentationDto ToDto(ProfilePresentation presentation)
        => new(
            presentation.Layout,
            presentation.OpenMode,
            presentation.ProfileSide,
            presentation.QuickProfileSide,
            presentation.QuickProfileContentOffset);

    public static ProfileWorldDto ToDto(ProfileWorldInfo? info)
        => info is { } value
            ? new ProfileWorldDto(value.DataCenterId, value.WorldId)
            : new ProfileWorldDto(null, null);

    public static ProfileTimeDto ToDto(ProfileTimeInfo? info)
        => info is { } value
            ? new ProfileTimeDto(
                value.UtcOffsetMinutes,
                value.Use24Hour,
                value.HasPlayWindow,
                value.PlayWindowStartMinutes,
                value.PlayWindowEndMinutes,
                value.HasDayAvailability,
                value.AvailableDaysMask)
            : new ProfileTimeDto();

    public static ProfileHousingDto ToDto(ProfileHousingAddress? address)
        => address is { } value
            ? new ProfileHousingDto(
                (int)value.District,
                value.Ward,
                value.Plot,
                value.IsLocked)
            : new ProfileHousingDto();

    public static ProfileColorsInfo? FromDto(ProfileColorsDto? colors)
        => colors is null
            ? null
            : new ProfileColorsInfo(colors.BackgroundColorHex, colors.AccentColorHex);

    public static ProfilePresentation FromDto(ProfilePresentationDto? presentation, bool hasPortrait)
    {
        ProfileLayoutMode layout = GetDefinedOrDefault(
            presentation?.Layout,
            ProfileLayoutMode.Standard);
        ProfileOpenMode openMode = GetDefinedOrDefault(
            presentation?.OpenMode,
            ProfileOpenMode.FullProfile);
        if (!hasPortrait)
        {
            layout = ProfileLayoutMode.Standard;
            openMode = ProfileOpenMode.FullProfile;
        }

        return new ProfilePresentation(
            layout,
            openMode,
            GetDefinedOrDefault(presentation?.ProfileSide, ProfileSide.Left),
            GetDefinedOrDefault(presentation?.QuickProfileSide, ProfileSide.Left),
            Math.Clamp(
                presentation?.QuickProfileContentOffset ?? 0,
                ProfilePresentationDto.MinimumQuickProfileContentOffset,
                ProfilePresentationDto.MaximumQuickProfileContentOffset));
    }

    public static ProfileLocationInfo FromDto(
        ProfileHousingDto? housing,
        ProfileWorldDto? world,
        ProfileTimeDto? time)
        => new(FromDto(housing), FromDto(world), FromDto(time));

    public static ProfileHousingAddress? FromDto(ProfileHousingDto? dto)
    {
        if (dto?.District is not { } districtValue
            || dto.Ward is not { } ward
            || dto.Plot is not { } plot
            || !Enum.IsDefined(typeof(ProfileHousingDistrict), districtValue))
        {
            return null;
        }

        var district = (ProfileHousingDistrict)districtValue;
        ward = Math.Clamp(ward, 1, 30);
        plot = Math.Clamp(plot, 1, 60);
        return new ProfileHousingAddress(
            district,
            ward,
            plot,
            ProfileHousingAddress.GetSize(district, plot),
            dto.IsLocked ?? false);
    }

    public static ProfileWorldInfo? FromDto(ProfileWorldDto? dto)
    {
        if (dto?.DataCenterId is not { } dataCenterId
            || dto.WorldId is not { } worldId
            || dataCenterId == 0
            || worldId == 0)
        {
            return null;
        }

        return new ProfileWorldInfo(dataCenterId, worldId);
    }

    public static ProfileTimeInfo? FromDto(ProfileTimeDto? dto)
    {
        if (dto?.UtcOffsetMinutes is not { } utcOffset
            || utcOffset < ProfileTimeInfo.MinUtcOffsetMinutes
            || utcOffset > ProfileTimeInfo.MaxUtcOffsetMinutes)
        {
            return null;
        }

        bool hasPlayWindow = dto.HasPlayWindow ?? false;
        int playStart = dto.PlayWindowStartMinutes ?? 0;
        int playEnd = dto.PlayWindowEndMinutes ?? 0;
        if (hasPlayWindow && (!ProfileTimeInfo.IsValidTime(playStart) || !ProfileTimeInfo.IsValidTime(playEnd)))
            return null;

        bool hasDays = dto.HasDayAvailability ?? false;
        byte daysMask = ProfileTimeInfo.NormalizeDaysMask(dto.DaysMask ?? ProfileTimeInfo.AllDaysMask);
        if (hasDays && daysMask == 0)
            return null;

        return new ProfileTimeInfo(
            utcOffset,
            dto.Use24Hour ?? true,
            hasPlayWindow,
            playStart,
            playEnd,
            hasDays,
            daysMask);
    }

    private static TEnum GetDefinedOrDefault<TEnum>(TEnum? value, TEnum fallback)
        where TEnum : struct, Enum
        => value is { } candidate && Enum.IsDefined(candidate) ? candidate : fallback;
}
