namespace LightlessSync.Services.TemporarySync;

internal sealed class PartyRosterTransitionPolicy
{
    private Snapshot? _beforeDuty;
    private Snapshot? _current;
    private Snapshot? _outgoingDuty;
    private bool _isInDuty;
    private bool _isLeavingDuty;

    public PartyRosterTransitionPolicy(bool isInDuty)
    {
        _isInDuty = isInDuty;
    }

    public bool Accept(PartyRosterIdentity identity, ReadOnlySpan<ulong> contentIds)
    {
        Snapshot? current = _current;
        Snapshot snapshot = current != null && current.HasExactRoster(identity, contentIds)
            ? current
            : new Snapshot(identity, contentIds);

        if (_isInDuty || !_isLeavingDuty)
        {
            _current = snapshot;
            return true;
        }

        bool isAuthoritative = identity.Source == PartyRosterSource.Solo
            || _beforeDuty?.HasSameMembers(snapshot) == true
            || _outgoingDuty?.HasExactRoster(snapshot) != true;
        if (!isAuthoritative)
        {
            return false;
        }

        _current = snapshot;
        _isLeavingDuty = false;
        _beforeDuty = null;
        _outgoingDuty = null;
        return true;
    }

    public void OnZoneChanged(bool isInDuty)
    {
        if (isInDuty == _isInDuty)
        {
            return;
        }

        if (isInDuty)
        {
            _beforeDuty = _current;
            _outgoingDuty = null;
            _isLeavingDuty = false;
        }
        else
        {
            _outgoingDuty = _current;
            _isLeavingDuty = _outgoingDuty != null;
        }

        _isInDuty = isInDuty;
    }

    public void Reset()
    {
        _beforeDuty = null;
        _current = null;
        _outgoingDuty = null;
        _isInDuty = false;
        _isLeavingDuty = false;
    }

    private sealed class Snapshot
    {
        private readonly PartyRosterIdentity _identity;
        private readonly ulong[] _contentIds;

        public Snapshot(PartyRosterIdentity identity, ReadOnlySpan<ulong> contentIds)
        {
            _identity = identity;
            _contentIds = contentIds.ToArray();
        }

        public bool HasSameMembers(Snapshot other)
            => _contentIds.AsSpan().SequenceEqual(other._contentIds);

        public bool HasExactRoster(Snapshot other)
            => _identity == other._identity && HasSameMembers(other);

        public bool HasExactRoster(PartyRosterIdentity identity, ReadOnlySpan<ulong> contentIds)
            => _identity == identity && contentIds.SequenceEqual(_contentIds);
    }
}
