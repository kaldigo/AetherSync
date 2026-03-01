using System.Collections.ObjectModel;
using LightlessSync.API.Dto.Group;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.UI.Models;

namespace LightlessSync.UI.Services;

public sealed class PairUiService
{
    private readonly PairManager _pairManager;

    public PairUiService(PairManager pairManager)
    {
        _pairManager = pairManager;
    }

    public PairUiSnapshot GetSnapshot()
    {
        return BuildSnapshot();
    }

    public Pair? GetLastAddedPair()
    {
        return _pairManager.GetLastAddedUser();
    }

    public void ClearLastAddedPair()
    {
        _pairManager.ClearLastAddedUser();
    }

    private PairUiSnapshot BuildSnapshot()
    {
        var pairsByUser = _pairManager.GetAllPairObjects();
        var groupsByData = _pairManager.Groups;

        var pairsByUid = pairsByUser.Values.ToDictionary(p => p.UserData.UID, p => p, StringComparer.Ordinal);
        var directPairs = _pairManager.DirectPairs;
        var groupPairs = _pairManager.GroupPairs.ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyList<Pair>)new ReadOnlyCollection<Pair>(kvp.Value));
        var pairsWithGroups = _pairManager.PairsWithGroups.ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyList<GroupFullInfoDto>)new ReadOnlyCollection<GroupFullInfoDto>(kvp.Value));

        var groups = groupsByData.Values.ToList();
        var groupsByGid = groups.ToDictionary(g => g.Group.GID, g => g, StringComparer.Ordinal);

        return new PairUiSnapshot(
            new ReadOnlyDictionary<string, Pair>(pairsByUid),
            new ReadOnlyCollection<Pair>(directPairs),
            new ReadOnlyDictionary<GroupFullInfoDto, IReadOnlyList<Pair>>(groupPairs),
            new ReadOnlyDictionary<Pair, IReadOnlyList<GroupFullInfoDto>>(pairsWithGroups),
            new ReadOnlyDictionary<string, GroupFullInfoDto>(groupsByGid),
            new ReadOnlyCollection<GroupFullInfoDto>(groups));
    }
}
