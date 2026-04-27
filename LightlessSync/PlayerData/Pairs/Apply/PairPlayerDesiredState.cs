using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
namespace LightlessSync.PlayerData.Pairs;

/// <summary> desired player state built from retained inbound pair data </summary>
internal sealed class PairPlayerDesiredState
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
            _liveState.ReplaceWith(data);
            _compatibilitySnapshot = _liveState.CreateCharacterDataSnapshot();
            _hasState = true;
        }
    }

    public void ApplyInboundUpdate(PairInboundUpdate inboundUpdate)
    {
        lock (_stateLock)
        {
            if (inboundUpdate.CharacterData is not null)
            {
                _liveState.ReplaceWith(inboundUpdate.CharacterData);
                _compatibilitySnapshot = _liveState.CreateCharacterDataSnapshot();
                _hasState = true;
                return;
            }

            if (inboundUpdate.DeltaState is not { IsEmpty: false } deltaState)
            {
                return;
            }

            _liveState.ApplyInboundDelta(deltaState);
            _compatibilitySnapshot = null;
            _hasState = true;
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

    public bool TryGetSharedValue(PairChangeType type, out string data)
    {
        lock (_stateLock)
        {
            if (!_hasState)
            {
                data = string.Empty;
                return false;
            }

            data = _liveState.GetSharedValue(type);
            return !string.IsNullOrEmpty(data);
        }
    }

    public IReadOnlyList<ObjectKind> GetFileReplacementKinds()
    {
        lock (_stateLock)
        {
            return _hasState ? _liveState.GetFileReplacementKinds() : Array.Empty<ObjectKind>();
        }
    }
}
