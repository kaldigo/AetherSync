using LightlessSync.Services.Profiles;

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
