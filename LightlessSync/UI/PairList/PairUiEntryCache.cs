using LightlessSync.API.Dto.Group;
using LightlessSync.PlayerData.Pairs;

namespace LightlessSync.UI.PairList;

internal sealed class PairUiEntryCache
{
    private readonly Lock _pendingLock = new();
    private HashSet<string> _pending = new(StringComparer.Ordinal);
    private HashSet<string> _dirty = new(StringComparer.Ordinal);
    private IReadOnlyList<PairUiEntry> _entries = [];
    private PairUiEntryBuildOptions _options;
    private IReadOnlyDictionary<string, string>? _notes;
    private bool _clearPending;
    private bool _refreshAll = true;
    private DateTimeOffset _now;

    internal void Invalidate(string? uid = null)
    {
        lock (_pendingLock)
        {
            if (uid is null)
            {
                _clearPending = true;
                _pending.Clear();
            }
            else if (!_clearPending)
                _pending.Add(uid);
        }
    }

    internal void BeginRefresh(int count, PairUiEntryBuildOptions options, IReadOnlyDictionary<string, string>? notes = null)
    {
        lock (_pendingLock)
        {
            _refreshAll |= _clearPending || _options != options || !ReferenceEquals(_notes, notes);
            if (_refreshAll)
                _dirty.Clear();
            else if (_dirty.Count == 0)
                (_dirty, _pending) = (_pending, _dirty);
            else
            {
                foreach (string uid in _pending)
                    _dirty.Add(uid);
            }
            _pending.Clear();
            _clearPending = false;
        }
        _options = options;
        _notes = notes;
        _now = DateTimeOffset.UtcNow;
        if (_refreshAll || count == 0)
            _entries = [];
    }

    internal bool TryGet(int index, Pair pair, IReadOnlyList<GroupFullInfoDto> groups, out PairUiEntry entry)
    {
        entry = index < _entries.Count ? _entries[index] : null!;
        return !_refreshAll && entry is not null
            && ReferenceEquals(entry.DisplayEntry.Pair, pair) && ReferenceEquals(entry.Groups, groups)
            && (_dirty.Count == 0 || !_dirty.Contains(pair.UserData.UID))
            && IsLocationCurrent(entry.Location);
    }

    private bool IsLocationCurrent(PairUiLocation? location)
        => location is not { } value
            || ((!value.ReceivedLocation.HasValue || value.ReceivedUntil > _now)
                && (value.SharedUntil == DateTimeOffset.MinValue || value.SharedUntil > _now));

    internal bool NeedsFullRefresh(IReadOnlyDictionary<string, Pair> pairs)
    {
        if (_refreshAll)
            return true;
        if (_dirty.Count == 0 || _dirty.Count != pairs.Count)
            return false;
        foreach (string uid in _dirty)
        {
            if (!pairs.ContainsKey(uid))
                return false;
        }
        _entries = [];
        return true;
    }

    internal void CompleteRefresh(IReadOnlyList<PairUiEntry> entries)
    {
        _entries = entries;
        _dirty.Clear();
        _refreshAll = false;
    }
}
