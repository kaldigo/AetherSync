using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> typed player apply state with lazy compatibility export </summary>
internal sealed class PairPlayerApplyState
{
    private readonly Lock _stateLock = new();
    private readonly PairLiveState _liveState = new();

    private CharacterData? _compatibilitySnapshot;
    private bool _hasState;

    public bool HasState
    {
        get
        {
            lock (_stateLock)
            {
                return _hasState;
            }
        }
    }

    public string? CurrentDataHash
    {
        get
        {
            lock (_stateLock)
            {
                return _hasState ? _liveState.ComputeCompatibilityDataHash() : null;
            }
        }
    }

    public void Clear()
    {
        lock (_stateLock)
        {
            _liveState.Clear();
            _compatibilitySnapshot = null;
            _hasState = false;
        }
    }

    public void ReplaceWith(CharacterData data)
    {
        lock (_stateLock)
        {
            ReplaceWithUnsafe(data);
        }
    }

    public CharacterData CreateCompatibilitySnapshot(bool clone = true)
    {
        lock (_stateLock)
        {
            if (!_hasState)
            {
                return new CharacterData();
            }

            _compatibilitySnapshot ??= _liveState.CreateCharacterDataSnapshot();
            return clone ? _liveState.CreateCharacterDataSnapshot() : _compatibilitySnapshot;
        }
    }

    public CharacterData CreateComparableSnapshot(Action<CharacterData> normalizeComparableData)
    {
        var snapshot = CreateCompatibilitySnapshot(clone: true);
        normalizeComparableData(snapshot);
        return snapshot;
    }

    public string? ComputeProjectedDataHash(PairInboundUpdate inboundUpdate)
    {
        lock (_stateLock)
        {
            if (!CanProjectUnsafe(inboundUpdate))
            {
                return null;
            }

            var projectedState = CreateProjectedStateUnsafe(inboundUpdate);
            return projectedState.ComputeCompatibilityDataHash();
        }
    }

    public IReadOnlyList<ObjectKind> GetFileReplacementKinds()
    {
        lock (_stateLock)
        {
            return _hasState ? _liveState.GetFileReplacementKinds() : Array.Empty<ObjectKind>();
        }
    }

    private bool CanProjectUnsafe(PairInboundUpdate inboundUpdate)
        => _hasState
            || inboundUpdate.CharacterData is not null
            || inboundUpdate.DeltaState is { IsEmpty: false };

    private void ReplaceWithUnsafe(CharacterData data)
    {
        _liveState.ReplaceWith(data);
        _compatibilitySnapshot = _liveState.CreateCharacterDataSnapshot();
        _hasState = true;
    }

    private PairLiveState CreateProjectedStateUnsafe(PairInboundUpdate inboundUpdate)
    {
        var projected = _hasState ? _liveState.CreateClone() : new PairLiveState();

        if (inboundUpdate.CharacterData is not null)
        {
            projected.ReplaceWith(inboundUpdate.CharacterData);
        }
        else if (inboundUpdate.DeltaState is { IsEmpty: false } deltaState)
        {
            projected.ApplyInboundDelta(deltaState);
        }

        return projected;
    }
}
