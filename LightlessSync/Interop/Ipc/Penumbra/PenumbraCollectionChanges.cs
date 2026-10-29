using LightlessSync.Interop.Ipc.Framework;
using Penumbra.Api.Enums;
using Penumbra.Api.Wrappers;

namespace LightlessSync.Interop.Ipc.Penumbra;

/// <summary> merges external assignment notifications for processing after Penumbra finishes its mutation </summary>
internal sealed class PenumbraCollectionChanges
{
    private readonly Lock _lock = new();
    private PenumbraRuntimeSession? _session;
    private (Guid Collection, bool Removal)? _ownChange;
    private bool _pending;

    public void Reset(PenumbraRuntimeSession? session)
    {
        lock (_lock)
        {
            _session = session;
            _pending = false;
        }
    }

    public OwnChange ExpectOwnChange(Guid collection, bool removal = false)
    {
        lock (_lock)
        {
            var previous = _ownChange;
            _ownChange = (collection, removal);
            return new OwnChange(this, previous);
        }
    }

    public void Observe(PenumbraRuntimeSession session, in CollectionChangedArguments change)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(session, _session) || !session.IsActive ||
                (byte)change.Type != ApiCollectionTypeExtensions.Temporary ||
                change.OldCollection is null && string.IsNullOrEmpty(change.DisplayName))
                return;

            if (_ownChange is { } own && (own.Removal
                    ? change.OldCollection == own.Collection && change.NewCollection is null
                    : change.NewCollection == own.Collection && change.OldCollection is null))
                return;

            _pending = true;
        }
    }

    public PenumbraRuntimeSession? TakePending()
    {
        lock (_lock)
        {
            if (!_pending)
                return null;
            _pending = false;
            return _session is { IsActive: true } session ? session : null;
        }
    }

    public void RequestCheck(PenumbraRuntimeSession session)
    {
        lock (_lock)
        {
            if (ReferenceEquals(session, _session) && session.IsActive)
                _pending = true;
        }
    }

    internal readonly struct OwnChange(PenumbraCollectionChanges owner, (Guid Collection, bool Removal)? previous) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._lock)
                owner._ownChange = previous;
        }
    }
}
