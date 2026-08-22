using LightlessSync.API.Data.Enum;
using System.Collections;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Stores changed fields by object kind and enumerates them in tracked-object order.</summary>
internal sealed class PairApplyChangeSet : IEnumerable<KeyValuePair<ObjectKind, PairChangeType>>
{
    private readonly IReadOnlyDictionary<ObjectKind, PairChangeType> _changes;

    public PairApplyChangeSet(IReadOnlyDictionary<ObjectKind, PairChangeType> changes)
    {
        var normalized = changes
            .Where(static entry => entry.Value != PairChangeType.None && PairTrackedObjectKinds.All.Contains(entry.Key))
            .ToDictionary(static entry => entry.Key, static entry => entry.Value);
        _changes = normalized;
        RequiresModdedPathUpdate = normalized.Values.Any(static changes => changes.Has(PairChangeType.ModdedPaths));
    }

    public bool HasChanges => _changes.Count > 0;
    public bool RequiresModdedPathUpdate { get; }

    public PairChangeType Get(ObjectKind objectKind)
    {
        return _changes.GetValueOrDefault(objectKind);
    }

    public bool TryGetValue(ObjectKind objectKind, out PairChangeType changes)
    {
        return _changes.TryGetValue(objectKind, out changes);
    }

    public IEnumerator<KeyValuePair<ObjectKind, PairChangeType>> GetEnumerator()
    {
        foreach (var objectKind in PairTrackedObjectKinds.All)
        {
            if (_changes.TryGetValue(objectKind, out var changes))
            {
                yield return new KeyValuePair<ObjectKind, PairChangeType>(objectKind, changes);
            }
        }
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public override string ToString()
    {
        return HasChanges
            ? string.Join(';', this.Select(entry => $"{entry.Key}={string.Join("|", entry.Value.EnumerateInOrder())}"))
            : "none";
    }
}

internal static class PairApplyChangeTypeExtensions
{
    private static readonly PairChangeType[] OrderedChangeTypes = Enum.GetValues<PairChangeType>()
        .Where(static type => type != PairChangeType.None && ((ulong)type & ((ulong)type - 1)) == 0)
        .OrderBy(static type => (ulong)type)
        .ToArray();

    public static bool Has(this PairChangeType changes, PairChangeType change)
    {
        return change != PairChangeType.None && (changes & change) != PairChangeType.None;
    }

    public static bool RequiresCustomizationStage(this PairChangeType changes)
    {
        return (changes & ~PairChangeType.ModdedPaths) != PairChangeType.None;
    }

    public static IEnumerable<PairChangeType> EnumerateInOrder(this PairChangeType changes)
    {
        return OrderedChangeTypes.Where(change => changes.Has(change));
    }
}
