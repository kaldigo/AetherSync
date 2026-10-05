using Dalamud.Utility;
using LightlessSync.API.Dto.CharaData;
using Lumina.Excel.Sheets;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace LightlessSync.Services.CharaData.Models;

/// <summary> owns received world data and its asynchronously resolved display state </summary>
internal sealed class GposeUserWorldState
{
    private readonly Lock _lock = new();
    private WorldData? _data;
    private string _descriptor = string.Empty;
    private long _descriptorRevision = -1;
    private Map _map;
    private bool _pending;
    private long _revision;

    internal WorldData? Data
    {
        get
        {
            lock (_lock)
            {
                return _data;
            }
        }
        set
        {
            lock (_lock)
            {
                _data = value;
                _pending = true;
                _revision++;
            }
        }
    }

    internal string Descriptor
    {
        get
        {
            lock (_lock)
            {
                return _descriptor;
            }
        }
    }

    internal void RequestApply()
    {
        lock (_lock)
        {
            _pending = _data != null;
        }
    }

    internal WorldData? TakePending()
    {
        lock (_lock)
        {
            if (!_pending)
                return null;

            _pending = false;
            return _data;
        }
    }

    internal void RestorePending(WorldData? data)
    {
        if (data == null)
            return;

        lock (_lock)
        {
            _pending = true;
        }
    }

    internal bool TryGetPending(out WorldData data)
    {
        lock (_lock)
        {
            if (_pending && _data is { } current)
            {
                data = current;
                return true;
            }

            data = default;
            return false;
        }
    }

    internal bool TryGetMapMarker(out Vector3 position, out Map map)
    {
        lock (_lock)
        {
            if (_data is not { } data || _descriptorRevision != _revision || _map.RowId == 0)
            {
                position = default;
                map = default;
                return false;
            }

            position = new Vector3(data.PositionX, data.PositionY, data.PositionZ);
            map = _map;
            return true;
        }
    }

    internal async Task ResolveDescriptorAsync(DalamudUtilService dalamud)
    {
        WorldData data;
        long revision;
        lock (_lock)
        {
            if (_data is not { } current)
            {
                _descriptor = "No world data found";
                _descriptorRevision = _revision;
                return;
            }

            data = current;
            revision = _revision;
        }

        if (!dalamud.MapData.Value.TryGetValue(data.LocationInfo.MapId, out var mapData))
        {
            CommitDescriptor(revision, $"Unknown map: {data.LocationInfo.MapId}", default);
            return;
        }

        var coordinates = await dalamud.RunOnFrameworkThread(() =>
            MapUtil.WorldToMap(new Vector2(data.PositionX, data.PositionZ), mapData.Map)).ConfigureAwait(false);

        var descriptor = BuildDescriptor(dalamud, data, mapData.MapName, coordinates);
        CommitDescriptor(revision, descriptor, mapData.Map);
    }

    private void CommitDescriptor(long revision, string descriptor, Map map)
    {
        lock (_lock)
        {
            if (_revision != revision)
                return;

            _descriptor = descriptor;
            _descriptorRevision = revision;
            _map = map;
        }
    }

    private static string BuildDescriptor(DalamudUtilService dalamud, WorldData data,
        string mapName, Vector2 coordinates)
    {
        var location = data.LocationInfo;
        var output = new StringBuilder()
            .AppendLine("Server: " + GetName(dalamud.WorldData.Value, (ushort)location.ServerId))
            .AppendLine("Territory: " + GetName(dalamud.TerritoryData.Value, location.TerritoryId))
            .AppendLine("Map: " + mapName);

        if (location.WardId != 0)
            output.AppendLine("Ward #: " + location.WardId);
        if (location.DivisionId != 0)
            output.AppendLine("Subdivision: " + (location.DivisionId == 1 ? "No" : location.DivisionId == 2 ? "Yes" : "-"));
        if (location.HouseId != 0)
            output.AppendLine("House #: " + (location.HouseId == 100 ? "Apartments" : location.HouseId));
        if (location.RoomId != 0)
            output.AppendLine("Apartment #: " + location.RoomId);

        return output.Append("Coordinates: X: ")
            .Append(coordinates.X.ToString("0.0", CultureInfo.InvariantCulture))
            .Append(", Y: ")
            .AppendLine(coordinates.Y.ToString("0.0", CultureInfo.InvariantCulture))
            .ToString();
    }

    private static string GetName<TKey>(IReadOnlyDictionary<TKey, string> names, TKey key) where TKey : notnull
        => names.TryGetValue(key, out var name) ? name : key.ToString() ?? "Unknown";
}
