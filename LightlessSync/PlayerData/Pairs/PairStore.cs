using System.Collections.Concurrent;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Comparer;
using LightlessSync.API.Dto.Group;

namespace LightlessSync.PlayerData.Pairs;

internal sealed class PairStore
{
    private readonly ConcurrentDictionary<UserData, Pair> _pairs = new(UserDataComparer.Instance);
    private readonly ConcurrentDictionary<GroupData, GroupFullInfoDto> _groups = new(GroupDataComparer.Instance);

    public IReadOnlyDictionary<GroupData, GroupFullInfoDto> SnapshotGroups()
        => _groups.ToDictionary(k => k.Key, k => k.Value, GroupDataComparer.Instance);

    public IReadOnlyDictionary<UserData, Pair> SnapshotPairs()
        => _pairs.ToDictionary(k => k.Key, k => k.Value, UserDataComparer.Instance);

    public IEnumerable<KeyValuePair<UserData, Pair>> PairEntries()
        => _pairs;

    public IEnumerable<KeyValuePair<GroupData, GroupFullInfoDto>> GroupEntries()
        => _groups;

    public IEnumerable<Pair> PairValues()
        => _pairs.Values;

    public IEnumerable<GroupFullInfoDto> GroupValues()
        => _groups.Values;

    public List<KeyValuePair<UserData, Pair>> SnapshotPairEntries()
        => _pairs.ToList();

    public bool ContainsPair(UserData user)
        => _pairs.ContainsKey(user);

    public bool TryGetPair(UserData user, out Pair pair)
        => _pairs.TryGetValue(user, out pair!);

    public Pair GetPair(UserData user)
        => _pairs[user];

    public void UpsertPair(UserData user, Pair pair)
        => _pairs[user] = pair;

    public bool TryRemovePair(UserData user, out Pair pair)
        => _pairs.TryRemove(user, out pair!);

    public bool TryGetPairByUid(string uid, out KeyValuePair<UserData, Pair> pair)
    {
        pair = _pairs.FirstOrDefault(f => string.Equals(f.Key.UID, uid, StringComparison.Ordinal));
        return !pair.Equals(default(KeyValuePair<UserData, Pair>));
    }

    public void UpsertGroup(GroupData group, GroupFullInfoDto dto)
        => _groups[group] = dto;

    public bool TryGetGroup(GroupData group, out GroupFullInfoDto dto)
        => _groups.TryGetValue(group, out dto!);

    public bool TryRemoveGroup(GroupData group, out GroupFullInfoDto dto)
        => _groups.TryRemove(group, out dto!);

    public void ClearPairs()
        => _pairs.Clear();

    public void ClearGroups()
        => _groups.Clear();
}
