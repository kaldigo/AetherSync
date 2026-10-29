using LightlessSync.API.Dto.CharaData;
using LightlessSync.Utils;

namespace LightlessSync.Services.CharaData.Models;

internal readonly record struct GposeApplyRequest(CharaDataDownloadDto Data, ActorIdentity Actor, long Revision);
internal readonly record struct GposeSpawnRequest(CharaDataDownloadDto Data, long Revision);

/// <summary> owns one lobby user's actor assignment and applied appearance </summary>
internal sealed class GposeUserAppearanceState
{
    private readonly Lock _lock = new();
    private CancellationTokenSource _actorUpdateCancellation = new();
    private ActorIdentity? _actor;
    private GposeAppearanceLease? _appearance;
    private CharaDataDownloadDto? _data;
    private long _revision;
    private DateTime _lastApplied = DateTime.MinValue;
    private DateTime _lastUpdated = DateTime.MaxValue;

    internal ActorIdentity? Actor
    {
        get
        {
            lock (_lock)
            {
                return _actor;
            }
        }
    }

    internal CancellationToken ActorUpdateToken
    {
        get
        {
            lock (_lock)
            {
                return _actorUpdateCancellation.Token;
            }
        }
    }

    internal CharaDataDownloadDto? Data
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
                _lastUpdated = value?.UpdatedDate ?? DateTime.MaxValue;
                _revision++;
            }
        }
    }

    internal DateTime LastApplied
    {
        get
        {
            lock (_lock)
            {
                return _lastApplied;
            }
        }
    }

    internal DateTime LastUpdated
    {
        get
        {
            lock (_lock)
            {
                return _lastUpdated;
            }
        }
    }

    internal GposeAppearanceLease? Reset()
    {
        lock (_lock)
        {
            RenewActorUpdates();
            var appearance = _appearance;
            _appearance = null;
            _actor = null;
            _lastApplied = DateTime.MinValue;
            _revision++;
            return appearance;
        }
    }

    internal GposeAppearanceLease? Assign(ActorIdentity? actor)
    {
        lock (_lock)
        {
            if (_actor == actor)
                return null;

            RenewActorUpdates();
            var appearance = _appearance;
            _appearance = null;
            _actor = actor;
            _revision++;
            return appearance;
        }
    }

    internal bool TryCreateApplyRequest(out GposeApplyRequest request)
    {
        lock (_lock)
        {
            if (_data is not { } data || _actor is not { } actor)
            {
                request = default;
                return false;
            }

            request = new GposeApplyRequest(data, actor, _revision);
            return true;
        }
    }

    internal bool TryCreateSpawnRequest(out GposeSpawnRequest request)
    {
        lock (_lock)
        {
            if (_data is not { } data)
            {
                request = default;
                return false;
            }

            request = new GposeSpawnRequest(data, _revision);
            return true;
        }
    }

    internal bool TryCommit(GposeAppearanceLease appearance, in GposeApplyRequest request,
        out GposeAppearanceLease? replaced)
    {
        lock (_lock)
        {
            if (_revision != request.Revision
                || _actor != request.Actor
                || !ReferenceEquals(_data, request.Data))
            {
                replaced = null;
                return false;
            }

            RenewActorUpdates();
            replaced = _appearance;
            _appearance = appearance;
            _lastApplied = request.Data.UpdatedDate;
            return true;
        }
    }

    internal bool TryCommit(GposeAppearanceLease appearance, in GposeSpawnRequest request,
        out GposeAppearanceLease? replaced)
    {
        lock (_lock)
        {
            if (_revision != request.Revision || !ReferenceEquals(_data, request.Data))
            {
                replaced = null;
                return false;
            }

            RenewActorUpdates();
            replaced = _appearance;
            _appearance = appearance;
            _actor = appearance.Entry.Actor;
            _revision++;
            _lastApplied = request.Data.UpdatedDate;
            return true;
        }
    }

    internal bool TryGetAssignment(out ActorIdentity actor, out long revision)
    {
        lock (_lock)
        {
            if (_actor is not { } current)
            {
                actor = default;
                revision = 0;
                return false;
            }

            actor = current;
            revision = _revision;
            return true;
        }
    }

    internal bool IsAssignment(ActorIdentity actor, long revision)
    {
        lock (_lock)
        {
            return _actor == actor && _revision == revision;
        }
    }

    private void RenewActorUpdates()
        => _actorUpdateCancellation = _actorUpdateCancellation.CancelRecreate();
}
