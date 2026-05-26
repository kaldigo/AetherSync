using LightlessSync.Objects.Filesystem.Configuration;
using System.Diagnostics;

namespace LightlessSync.Objects.Rendering.Primitives;

internal sealed class PrimitiveCommandStore(TimeSpan commandLifetime)
{
    private readonly Lock                 _lock      = new();
    private readonly PrimitiveCommandList _committed = new();

    private long _lastCommitTimestamp;
    private DrawDepthMode _committedDepthMode;
    private bool _committedDrawOverGameUi;

    public bool Commit(PrimitiveCommandList commands, DrawDepthMode depthMode, bool drawOverGameUi)
    {
        lock (_lock)
        {
            _committed.CopyFrom(commands);
            _committedDepthMode      = depthMode;
            _committedDrawOverGameUi = drawOverGameUi;
            _lastCommitTimestamp     = Stopwatch.GetTimestamp();
            return !_committed.IsEmpty;
        }
    }

    public bool TryGetLiveDrawOverGameUi(out bool drawOverGameUi)
    {
        lock (_lock)
        {
            if (!HasLiveCommandsLocked())
            {
                drawOverGameUi = false;
                return false;
            }

            drawOverGameUi = _committedDrawOverGameUi;
            return true;
        }
    }

    public bool TryCopyLiveTo(PrimitiveCommandList target, out DrawDepthMode depthMode)
    {
        lock (_lock)
        {
            if (!HasLiveCommandsLocked())
            {
                target.Clear();
                depthMode = default;
                return false;
            }

            target.CopyFrom(_committed);
            depthMode = _committedDepthMode;
            return true;
        }
    }

    public bool HasLiveCommands()
    {
        lock (_lock)
        {
            return HasLiveCommandsLocked();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _committed.Clear();
            _lastCommitTimestamp = 0;
            _committedDepthMode = default;
            _committedDrawOverGameUi = false;
        }
    }

    private bool HasLiveCommandsLocked()
    {
        if (_committed.IsEmpty)
        {
            return false;
        }

        if (Stopwatch.GetElapsedTime(_lastCommitTimestamp) <= commandLifetime)
        {
            return true;
        }

        _committed.Clear();
        return false;
    }
}
