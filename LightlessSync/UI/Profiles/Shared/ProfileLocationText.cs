using LightlessSync.Services.Profiles;
using System.Globalization;

namespace LightlessSync.UI;

internal static class ProfileLocationText
{
    public const int WorldIconId = 88;
    public const int TimeIconId = 104;
    public static readonly string WorldIconPayload = $"<icon({WorldIconId})>";
    public static readonly string TimeIconPayload = $"<icon({TimeIconId})>";

    public static string FormatProfileWorld(this UiSharedService uiSharedService, ProfileWorldInfo info)
    {
        if (!info.IsValid)
            return string.Empty;

        uiSharedService.DataCenterData.TryGetValue(info.DataCenterId, out string? dataCenter);
        uiSharedService.WorldData.TryGetValue(info.WorldId, out string? world);
        if (string.IsNullOrWhiteSpace(dataCenter))
            return string.IsNullOrWhiteSpace(world) ? string.Empty : world;

        return string.IsNullOrWhiteSpace(world) ? dataCenter : $"{dataCenter} @ {world}";
    }

    public static string FormatTime(ProfileTimeInfo info)
    {
        if (!info.IsValid)
            return string.Empty;

        string utcLabel = FormatUtcOffset(info.UtcOffsetMinutes);
        if (!info.HasValidPlayWindow)
            return utcLabel;

        string start = FormatTimeLabel(info.PlayWindowStartMinutes, info.Use24Hour);
        string end = FormatTimeLabel(info.PlayWindowEndMinutes, info.Use24Hour);
        return $"{utcLabel} \u00B7 {start}\u2013{end}";
    }

    public static string FormatTimeTooltip(ProfileTimeInfo info, bool isGroup)
    {
        if (!info.HasValidPlayWindow)
            return "Timezone";

        string label = isGroup ? "Opening time" : "Play time";
        string? localLine = FormatLocalPlayWindowTooltip(info);
        return string.IsNullOrWhiteSpace(localLine)
            ? $"Timezone \u00B7 {label}"
            : $"Timezone \u00B7 {label}\n{localLine}";
    }

    public static string FormatHousing(ProfileHousingAddress address)
        => address.IsValid
            ? $"{GetDistrictName(address.District)} - Ward {address.Ward}, Plot {address.Plot}"
            : string.Empty;

    public static string FormatCompactHousing(ProfileHousingAddress address)
        => address.IsValid
            ? $"{GetDistrictName(address.District)} W{address.Ward} P{address.Plot}"
            : string.Empty;

    public static string FormatHousingTooltip(ProfileHousingAddress address)
        => $"{address.Size}\n{(address.IsLocked ? "Locked" : "Unlocked")}";

    private static string? FormatLocalPlayWindowTooltip(ProfileTimeInfo info)
    {
        if (!info.HasValidPlayWindow || !info.IsValid)
            return null;

        int localOffsetMinutes = (int)Math.Round(TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalMinutes);
        int deltaMinutes = localOffsetMinutes - info.UtcOffsetMinutes;
        int localStart = NormalizeTimeMinutes(info.PlayWindowStartMinutes + deltaMinutes);
        int localEnd = NormalizeTimeMinutes(info.PlayWindowEndMinutes + deltaMinutes);
        var formatInfo = DateTimeFormatInfo.CurrentInfo ?? CultureInfo.CurrentCulture.DateTimeFormat;
        bool use24Hour = formatInfo.ShortTimePattern.Contains('H');

        string start = FormatTimeLabel(localStart, use24Hour);
        string end = FormatTimeLabel(localEnd, use24Hour);
        string offsetLabel = FormatUtcOffset(localOffsetMinutes);
        return $"Your time ({offsetLabel}): {start}\u2013{end}";
    }

    private static int NormalizeTimeMinutes(int minutes)
    {
        int maxMinutes = ProfileTimeInfo.MaxTimeMinutes + 1;
        int wrapped = minutes % maxMinutes;
        return wrapped < 0 ? wrapped + maxMinutes : wrapped;
    }

    private static string FormatUtcOffset(int offsetMinutes)
    {
        string sign = offsetMinutes >= 0 ? "+" : "-";
        int totalMinutes = Math.Abs(offsetMinutes);
        int hours = totalMinutes / 60;
        int minutes = totalMinutes % 60;
        return minutes == 0 ? $"UTC{sign}{hours}" : $"UTC{sign}{hours}:{minutes:00}";
    }

    private static string FormatTimeLabel(int totalMinutes, bool use24Hour)
    {
        totalMinutes = Math.Clamp(totalMinutes, 0, ProfileTimeInfo.MaxTimeMinutes);
        int hours = totalMinutes / 60;
        int minutes = totalMinutes % 60;
        if (use24Hour)
            return $"{hours:00}:{minutes:00}";

        string period = hours >= 12 ? "PM" : "AM";
        int hour12 = hours % 12;
        return $"{(hour12 == 0 ? 12 : hour12)}:{minutes:00} {period}";
    }

    private static string GetDistrictName(ProfileHousingDistrict district)
        => district switch
        {
            ProfileHousingDistrict.Empyreum => "Empyreum",
            ProfileHousingDistrict.Shirogane => "Shirogane",
            ProfileHousingDistrict.LavenderBeds => "Lavender Beds",
            ProfileHousingDistrict.Goblet => "The Goblet",
            _ => "Mist",
        };
}
