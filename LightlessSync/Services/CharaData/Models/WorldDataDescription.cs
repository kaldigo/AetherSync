using Dalamud.Utility;
using LightlessSync.API.Dto.CharaData;
using Lumina.Excel.Sheets;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace LightlessSync.Services.CharaData.Models
{
    internal static class WorldDataDescription
    {
        internal static (Map Map, Vector2 Coordinates, string Description) Resolve(DalamudUtilService dalamud, WorldData data)
        {
            if (!dalamud.MapData.Value.TryGetValue(data.LocationInfo.MapId, out var mapData))
                return (default, default, $"Unknown map: {data.LocationInfo.MapId}");

            Vector2 coordinates = MapUtil.WorldToMap(new Vector2(data.PositionX, data.PositionZ), mapData.Map);
            var location = data.LocationInfo;
            var output = new StringBuilder()
                .AppendLine("Server: " + GetName(dalamud.WorldData.Value, (ushort)location.ServerId))
                .AppendLine("Territory: " + GetName(dalamud.TerritoryData.Value, location.TerritoryId))
                .AppendLine("Map: " + mapData.MapName);

            if (location.WardId != 0)
                output.AppendLine("Ward #: " + location.WardId);
            if (location.DivisionId != 0)
                output.AppendLine("Subdivision: " + (location.DivisionId == 1 ? "No" : location.DivisionId == 2 ? "Yes" : "-"));
            if (location.HouseId != 0)
                output.AppendLine("House #: " + (location.HouseId == 100 ? "Apartments" : location.HouseId));
            if (location.RoomId != 0)
                output.AppendLine("Apartment #: " + location.RoomId);

            string description = output.Append("Coordinates: X: ")
                .Append(coordinates.X.ToString("0.0", CultureInfo.InvariantCulture))
                .Append(", Y: ")
                .AppendLine(coordinates.Y.ToString("0.0", CultureInfo.InvariantCulture))
                .ToString();
            return (mapData.Map, coordinates, description);
        }

        private static string GetName<TKey>(IReadOnlyDictionary<TKey, string> names, TKey key) where TKey : notnull
            => names.TryGetValue(key, out var name) ? name : key.ToString() ?? "Unknown";
    }
}
