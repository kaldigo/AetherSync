using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Fields already applied to the player, plus a snapshot rebuilt for comparison and redraw planning.</summary>
internal readonly record struct PairPlayerAcknowledgedState(CharacterSyncPatch Patch, CharacterSyncSnapshot Snapshot);

internal sealed class PairPlayerApplyState(CharacterSyncAlgebra algebra)
{
    private CharacterSyncPatch _acknowledged = CharacterSyncPatch.Empty;
    private readonly Dictionary<PairChangeType, CharacterSyncSnapshot> _deferredDesiredSnapshots = [];

    public bool HasState => !_acknowledged.IsEmpty;

    public PairPlayerAcknowledgedState CaptureAcknowledged()
    {
        return new PairPlayerAcknowledgedState(_acknowledged,
            algebra.ApplyPatch(CharacterSyncAlgebra.Empty, _acknowledged).Snapshot);
    }

    public bool IsFieldCurrent(CharacterSyncSnapshot appliedSnapshot, PairChangeType type)
    {
        var acknowledged = CaptureAcknowledged();
        return acknowledged.Patch.Fields.Any(field => field.Type == type) &&
               !algebra.HasPlayerRealizationDifference(acknowledged.Snapshot, appliedSnapshot, type);
    }

    public void ClearApplied()
    {
        _acknowledged = CharacterSyncPatch.Empty;
        _deferredDesiredSnapshots.Clear();
    }

    public PairChangeType Invalidate(PairChangeType types)
    {
        _acknowledged = _acknowledged.Remove(_acknowledged.Fields.Where(field => types.Has(field.Type)));
        foreach (var type in types.EnumerateInOrder())
        {
            _deferredDesiredSnapshots.Remove(type);
        }

        return types;
    }

    public void ApplySuccessfulFields(CharacterSyncSnapshot desired, PairChangeType types)
    {
        var selected = algebra.EnumerateBindings(types)
            .SelectMany(field =>
                field.ObjectKinds
                    .Where(objectKind => objectKind == ObjectKind.Player || field.Type == PairChangeType.ModdedPaths)
                    .Select(objectKind => new CharacterFieldKey(field.Type, objectKind)));
        var patch = algebra.CreatePatch(desired, selected);
        _acknowledged = _acknowledged.Overlay(patch);
        ForgetDeferred(types);
    }

    public void Defer(PairChangeType type, CharacterSyncSnapshot desiredSnapshot)
    {
        _deferredDesiredSnapshots[type] = desiredSnapshot;
    }

    public void ForgetDeferred(PairChangeType types)
    {
        foreach (var type in types.EnumerateInOrder())
        {
            _deferredDesiredSnapshots.Remove(type);
        }
    }

    public bool ShouldAttempt(PairChangeType type, CharacterSyncSnapshot desiredSnapshot, bool forceReplay = false)
    {
        return forceReplay ||
               !_deferredDesiredSnapshots.TryGetValue(type, out var deferredDesired) ||
               algebra.HasPlayerRealizationDifference(deferredDesired, desiredSnapshot, type);
    }
}
