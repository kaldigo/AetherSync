using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace LightlessSync.Objects.Utils;

internal static class ObjectHousingTerritoryUtility
{
    public static string NormalizeHouseSize(string? houseSize)
        => string.IsNullOrWhiteSpace(houseSize)
            ? string.Empty
            : houseSize.Trim() switch
            {
                "Small" => "Small",
                "Medium" => "Medium",
                "Large" => "Large",
                "Apartment" => "Apartment",
                _ => string.Empty,
            };

    public static bool TryResolveIndoorHouseSize(IDataManager gameData, uint territoryId, out string houseSize)
    {
        houseSize = string.Empty;
        if (territoryId == 0)
        {
            return false;
        }

        var sheet = gameData.GetExcelSheet<TerritoryType>(gameData.Language);
        if (sheet == null || !sheet.TryGetRow(territoryId, out var row))
        {
            return false;
        }

        var placeName = row.Name.ToString();
        if (string.IsNullOrWhiteSpace(placeName) || placeName.Length < 4)
        {
            return false;
        }

        var sizeToken = placeName.Substring(1, 3);
        houseSize = NormalizeHouseSize(sizeToken switch
        {
            "1i1" => "Small",
            "1i2" => "Medium",
            "1i3" => "Large",
            "1i4" => "Apartment",
            _ => string.Empty,
        });

        return !string.IsNullOrWhiteSpace(houseSize);
    }
}
