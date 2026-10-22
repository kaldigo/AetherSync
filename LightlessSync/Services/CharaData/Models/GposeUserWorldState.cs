using LightlessSync.API.Dto.CharaData;
using Lumina.Excel.Sheets;
using System.Numerics;

namespace LightlessSync.Services.CharaData.Models;

/// <summary> owns received world data and its resolved display state </summary>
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

    internal void ResolveDescriptor(DalamudUtilService dalamud)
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

        var resolved = WorldDataDescription.Resolve(dalamud, data);
        CommitDescriptor(revision, resolved.Description, resolved.Map);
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
}
