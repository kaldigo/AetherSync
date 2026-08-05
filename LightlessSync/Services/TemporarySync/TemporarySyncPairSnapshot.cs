using LightlessSync.API.Dto.User;

namespace LightlessSync.Services.TemporarySync;

internal readonly record struct TemporarySyncPairSnapshot(
    IReadOnlyList<TemporarySyncPairDto> Pairs,
    IReadOnlySet<string> MissingUids)
{
    public static TemporarySyncPairSnapshot Create(
        IReadOnlyList<TemporarySyncPairDto> pairs,
        IEnumerable<string> currentTemporaryPairUids)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        ArgumentNullException.ThrowIfNull(currentTemporaryPairUids);

        var pairsByUid = new Dictionary<string, TemporarySyncPairDto>(StringComparer.Ordinal);
        foreach (TemporarySyncPairDto pair in pairs)
        {
            string uid = pair.User.User.UID;
            if (!string.IsNullOrWhiteSpace(uid))
            {
                pairsByUid[uid] = pair;
            }
        }

        var missingUids = currentTemporaryPairUids
            .Where(uid => !pairsByUid.ContainsKey(uid))
            .ToHashSet(StringComparer.Ordinal);
        return new TemporarySyncPairSnapshot(pairsByUid.Values.ToArray(), missingUids);
    }
}
