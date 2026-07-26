using System.Numerics;

namespace LightlessSync.Services.CharaData.Models;

/// <summary> owns one lobby user's overworld marker generation and interpolation </summary>
internal sealed class GposeMarkerState
{
    private readonly Lock _lock = new();
    private Vector3? _lastPosition;
    private Guid? _markerId;
    private long _revision;
    private Vector3? _targetPosition;
    private DateTime? _updateStart;

    internal bool TryBeginSpawn(out long revision)
    {
        lock (_lock)
        {
            revision = _revision;
            return _markerId == null;
        }
    }

    internal bool TryCommit(Guid? markerId, Vector3 position, long expectedRevision)
    {
        lock (_lock)
        {
            if (markerId == null || _revision != expectedRevision || _markerId != null)
                return false;

            _markerId = markerId;
            _lastPosition = position;
            _targetPosition = null;
            _updateStart = null;
            return true;
        }
    }

    internal void SetTarget(Vector3 position, DateTime now)
    {
        lock (_lock)
        {
            if (_markerId == null || position == (_targetPosition ?? _lastPosition))
                return;

            _lastPosition = GetPosition(now);
            _targetPosition = position;
            _updateStart = now;
        }
    }

    internal bool TryGetPosition(DateTime now, out Guid markerId, out Vector3 position)
    {
        lock (_lock)
        {
            if (_markerId is not { } id || _targetPosition == null || _updateStart == null)
            {
                markerId = Guid.Empty;
                position = default;
                return false;
            }

            position = GetPosition(now);
            markerId = id;
            if (now - _updateStart.Value >= TimeSpan.FromSeconds(1))
            {
                _lastPosition = _targetPosition;
                _targetPosition = null;
                _updateStart = null;
            }

            return true;
        }
    }

    internal Guid? Take()
    {
        lock (_lock)
        {
            var markerId = _markerId;
            _markerId = null;
            _lastPosition = null;
            _targetPosition = null;
            _updateStart = null;
            _revision++;
            return markerId;
        }
    }

    private Vector3 GetPosition(DateTime now)
    {
        if (_targetPosition is not { } target || _updateStart is not { } started)
            return _lastPosition ?? Vector3.Zero;

        var elapsed = Math.Clamp((now - started).TotalSeconds, 0, 1);
        return Vector3.Lerp(_lastPosition ?? target, target, (float)elapsed);
    }
}
