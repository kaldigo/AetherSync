namespace LightlessSync.PlayerData.Pairs;

/// <summary> projects change sets into the player dispatch model used by temp collections </summary>
internal sealed class PairPlayerDispatchProjection
{
    public PairApplyChangeSet ProjectForDispatch(PairApplyChangeSet changeSet)
    {
        if (!changeSet.HasChanges)
        {
            return PairApplyChangeSet.Empty;
        }

        var updatedData = new PairApplyObjectChangeMap();
        var changeKinds = PairApplyChangeKinds.None;
        foreach (var entry in changeSet.UpdatedData)
        {
            var filteredChanges = entry.ObjectKind == API.Data.Enum.ObjectKind.Player
                ? entry.Changes
                : entry.Changes & PairApplyObjectChanges.ModFiles;
            if (filteredChanges == PairApplyObjectChanges.None)
            {
                continue;
            }

            updatedData.Add(entry.ObjectKind, filteredChanges);
            changeKinds |= filteredChanges.DeriveChangeKinds();
        }

        return updatedData.HasChanges
            ? new PairApplyChangeSet(updatedData, changeKinds)
            : PairApplyChangeSet.Empty;
    }
}
