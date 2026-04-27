using System.Collections.ObjectModel;
using LightlessSync.API.Dto.Group;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> readonly view of the current pair and group collection state </summary>
public sealed record PairCollectionView(
    IReadOnlyDictionary<string, Pair> PairsByUid,
    IReadOnlyList<Pair> DirectPairs,
    IReadOnlyDictionary<GroupFullInfoDto, IReadOnlyList<Pair>> GroupPairs,
    IReadOnlyDictionary<Pair, IReadOnlyList<GroupFullInfoDto>> PairsWithGroups,
    IReadOnlyDictionary<string, GroupFullInfoDto> GroupsByGid,
    IReadOnlyList<GroupFullInfoDto> Groups)
{
    public static PairCollectionView Empty { get; } = new(
        new ReadOnlyDictionary<string, Pair>(new Dictionary<string, Pair>()),
        Array.Empty<Pair>(),
        new ReadOnlyDictionary<GroupFullInfoDto, IReadOnlyList<Pair>>(new Dictionary<GroupFullInfoDto, IReadOnlyList<Pair>>()),
        new ReadOnlyDictionary<Pair, IReadOnlyList<GroupFullInfoDto>>(new Dictionary<Pair, IReadOnlyList<GroupFullInfoDto>>()),
        new ReadOnlyDictionary<string, GroupFullInfoDto>(new Dictionary<string, GroupFullInfoDto>()),
        Array.Empty<GroupFullInfoDto>());
}
