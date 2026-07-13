using LightlessSync.API.Dto.CharaData;
using LightlessSync.Utils;

namespace LightlessSync.Services.CharaData.Models;

/// <summary> accumulates full and delta pose data for one lobby user </summary>
internal sealed class GposeUserPoseState
{
    private readonly Lock _lock = new();
    private PoseData? _applicable;
    private PoseData? _delta;
    private PoseData? _full;
    private bool _pending;

    internal PoseData? Full
    {
        get
        {
            lock (_lock)
            {
                return _full;
            }
        }
        set
        {
            lock (_lock)
            {
                _full = value;
                UpdateApplicable();
            }
        }
    }

    internal PoseData? Delta
    {
        get
        {
            lock (_lock)
            {
                return _delta;
            }
        }
        set
        {
            lock (_lock)
            {
                _delta = value;
                UpdateApplicable();
            }
        }
    }

    internal void RequestApply()
    {
        lock (_lock)
        {
            _pending = _applicable != null;
        }
    }

    internal PoseData? TakePending()
    {
        lock (_lock)
        {
            if (!_pending)
                return null;

            _pending = false;
            return _applicable;
        }
    }

    internal void RestorePending(PoseData? data)
    {
        if (data == null)
            return;

        lock (_lock)
        {
            _pending = true;
        }
    }

    private void UpdateApplicable()
    {
        _applicable = Combine(_full, _delta);
        _pending = true;
    }

    private static PoseData? Combine(PoseData? full, PoseData? delta)
    {
        if (full == null)
            return null;
        if (delta == null)
            return full;

        var output = full.Value.DeepClone();
        ApplyDelta(output.Bones, delta.Value.Bones);
        ApplyDelta(output.MainHand, delta.Value.MainHand);
        ApplyDelta(output.OffHand, delta.Value.OffHand);
        return output;
    }

    private static void ApplyDelta(Dictionary<string, BoneData> output,
        IReadOnlyDictionary<string, BoneData> delta)
    {
        foreach (var (name, data) in delta)
        {
            if (data.Exists)
                output[name] = data;
            else
                output.Remove(name);
        }
    }
}
