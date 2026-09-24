using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> acknowledged fields and unsettled live changes used for comparison and redraw planning </summary>
internal readonly record struct PairPlayerAcknowledgedState(
    CharacterSyncPatch Patch, CharacterSyncSnapshot Snapshot, PairChangeType UnsettledTypes);

internal sealed class PairPlayerApplyState(CharacterSyncAlgebra algebra)
{
    private CharacterSyncPatch _acknowledged = CharacterSyncPatch.Empty;
    private PairChangeType _unsettledTypes;
    private readonly Dictionary<PairChangeType, CharacterSyncSnapshot> _deferredDesiredSnapshots = [];

    public PairChangeType InvalidatedTypes { get; private set; }

    public bool HasState => !_acknowledged.IsEmpty;

    public PairPlayerAcknowledgedState CaptureAcknowledged()
    {
        return new PairPlayerAcknowledgedState(_acknowledged,
            algebra.ApplyPatch(CharacterSyncAlgebra.Empty, _acknowledged).Snapshot, _unsettledTypes);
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
        _unsettledTypes = PairChangeType.None;
        _deferredDesiredSnapshots.Clear();
    }

    /// <summary> starts tracking external invalidations for the next realization </summary>
    public void BeginAttempt()
    {
        InvalidatedTypes = PairChangeType.None;
    }

    /// <summary> invalidates selected fields before live effects can change them </summary>
    public void BeginApply(PairChangeType types)
    {
        ForgetFields(types);
        _unsettledTypes |= types;
    }

    public PairChangeType Invalidate(PairChangeType types)
    {
        InvalidatedTypes |= types;
        ForgetFields(types);
        return types;
    }

    private void ForgetFields(PairChangeType types)
    {
        _acknowledged = _acknowledged.Remove(_acknowledged.Fields.Where(field => types.Has(field.Type)));
        foreach (var type in types.EnumerateInOrder())
        {
            _deferredDesiredSnapshots.Remove(type);
        }
    }

    public void ApplySuccessfulFields(CharacterSyncSnapshot desired, PairChangeType types)
    {
        types &= ~InvalidatedTypes;
        var selected = algebra.EnumerateBindings(types)
            .SelectMany(field =>
                field.ObjectKinds
                    .Where(objectKind => objectKind == ObjectKind.Player || field.Type == PairChangeType.ModdedPaths)
                    .Select(objectKind => new CharacterFieldKey(field.Type, objectKind)));
        var patch = algebra.CreatePatch(desired, selected);
        _acknowledged = _acknowledged.Overlay(patch);
        _unsettledTypes &= ~types;
        ForgetDeferred(types);
    }

    public void Defer(PairChangeType type, CharacterSyncSnapshot desiredSnapshot)
    {
        if (InvalidatedTypes.Has(type))
            return;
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
