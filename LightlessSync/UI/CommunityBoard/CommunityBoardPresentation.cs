using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.Services.Profiles;
using LightlessSync.UI.Tags;
using System.Globalization;

namespace LightlessSync.UI.CommunityBoard;

internal static class CommunityBoardPresentation
{
    public static string FormatTimeRange(PostingDto posting)
    {
        DateTimeOffset start = posting.StartTime.ToLocalTime();
        DateTimeOffset end = posting.EndTime.ToLocalTime();
        CultureInfo culture = CultureInfo.CurrentCulture;
        return start.Date == end.Date
            ? $"{start.ToString("ddd MMM d, h:mm tt", culture)} - {end.ToString("h:mm tt", culture)}"
            : $"{start.ToString("ddd MMM d, h:mm tt", culture)} - {end.ToString("ddd MMM d, h:mm tt", culture)}";
    }

    public static string FormatLocation(PostingLocationDto location)
    {
        switch (location.Type)
        {
            case 0:
                ProfileHousingDistrict district = ProfileHousingAddress.GetDistrict(location.TerritoryId);
                string districtName = district == ProfileHousingDistrict.LavenderBeds ? "Lavender Beds" : district.ToString();
                uint ward = location.WardId == 0 ? 1u : location.WardId;
                string subdivision = location.IsSubDivision || location.Division == 2 ? " (subdivision)" : string.Empty;
                string locked = location.IsHouseLocked ? " - locked" : string.Empty;
                return location.HouseId == 100
                    ? $"{districtName} Ward {ward} apartment, room {location.RoomId}{subdivision}{locked}"
                    : $"{districtName} Ward {ward} plot {location.PlotId}{subdivision}{locked}";
            case 1:
                if (location.AetheryteId == 0)
                    return string.Empty;

                string display = PostingAetheryteCatalog.DisplayFor(location.AetheryteId) ?? $"Aetheryte #{location.AetheryteId}";
                return location.InstanceId > 1 ? $"{display} (Instance {location.InstanceId})" : display;
            case 2:
                return location.CustomString ?? string.Empty;
            default:
                return string.Empty;
        }
    }

    public static string BuildTagSummary(IReadOnlyList<int> tags)
        => ProfileTagService.BuildSummary(ProfileTagService.ResolveTags(tags));

    public static uint? GetLocationIcon(PostingLocationDto? location)
    {
        if (location is not { Type: 0 })
            return null;

        ProfileHousingDistrict district = ProfileHousingAddress.GetDistrict(location.TerritoryId);
        ProfileHousingSize size = location.HouseId == 100
            ? ProfileHousingSize.Small
            : ProfileHousingAddress.GetSize(district, (int)location.PlotId);
        return ProfileHousingAddress.GetIconId(size, location.IsHouseLocked);
    }
}
