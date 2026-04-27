using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> resolves apply change sets from full, delta, and hint inputs </summary>
internal sealed class PairApplyChangeSetResolver(
    ILogger logger,
    IPairPerformanceSubject performanceSubject,
    Func<CharacterData, CharacterData> createComparableInboundData,
    Func<CharacterData> getComparableCurrentData)
{
    public PairApplyChangeSet Resolve(
        Guid applicationBase,
        PairInboundUpdate inboundUpdate,
        IReadOnlyList<PairInboundDeltaHint>? deltaHints,
        bool forceApplyCustomization,
        bool forceApplyMods)
    {
        var typedChangeSet = ResolveTyped(inboundUpdate.DeltaState, deltaHints);
        if (inboundUpdate.CharacterData is null)
        {
            return typedChangeSet;
        }

        if (!forceApplyCustomization
            && !forceApplyMods
            && inboundUpdate.Type != PairInboundUpdateType.Full
            && typedChangeSet.HasChanges)
        {
            return typedChangeSet;
        }

        var inboundData = createComparableInboundData(inboundUpdate.CharacterData);
        return inboundData.CheckUpdatedData(
            applicationBase,
            getComparableCurrentData(),
            logger,
            performanceSubject,
            forceApplyCustomization,
            forceApplyMods);
    }

    private static PairApplyChangeSet ResolveTyped(PairInboundDeltaState? deltaState, IReadOnlyList<PairInboundDeltaHint>? deltaHints)
    {
        var updatedData = new PairApplyObjectChangeMap();
        var changeKinds = PairApplyChangeKinds.None;
        var hasTypedDeltaState = deltaState is { IsEmpty: false };

        if (hasTypedDeltaState)
        {
            AddFromDeltaState(updatedData, ref changeKinds, deltaState!);
        }

        if (!hasTypedDeltaState && deltaHints is { Count: > 0 })
        {
            AddFromHints(updatedData, ref changeKinds, deltaHints);
        }

        return updatedData.HasChanges
            ? new PairApplyChangeSet(updatedData, changeKinds)
            : PairApplyChangeSet.Empty;
    }

    private static void AddFromDeltaState(PairApplyObjectChangeMap updatedData, ref PairApplyChangeKinds changeKinds, PairInboundDeltaState deltaState)
    {
        foreach (var (objectKind, _) in deltaState.GlamourerData)
        {
            AddChange(updatedData, ref changeKinds, objectKind, PlayerChanges.Glamourer);
        }

        foreach (var (objectKind, _) in deltaState.CustomizePlusData)
        {
            AddChange(updatedData, ref changeKinds, objectKind, PlayerChanges.Customize);
        }

        foreach (var (objectKind, _) in deltaState.FileReplacements)
        {
            AddChange(updatedData, ref changeKinds, objectKind, PlayerChanges.ModFiles);
        }

        if (deltaState.IncludesManipulationData)
        {
            AddChange(updatedData, ref changeKinds, ObjectKind.Player, PlayerChanges.ModManip);
        }

        if (deltaState.IncludesHeelsData)
        {
            AddChange(updatedData, ref changeKinds, ObjectKind.Player, PlayerChanges.Heels);
        }

        if (deltaState.IncludesHonorificData)
        {
            AddChange(updatedData, ref changeKinds, ObjectKind.Player, PlayerChanges.Honorific);
        }

        if (deltaState.IncludesMoodlesData)
        {
            AddChange(updatedData, ref changeKinds, ObjectKind.Player, PlayerChanges.Moodles);
        }

        if (deltaState.IncludesPetNamesData)
        {
            AddChange(updatedData, ref changeKinds, ObjectKind.Player, PlayerChanges.PetNames);
        }
    }

    private static void AddFromHints(
        PairApplyObjectChangeMap updatedData,
        ref PairApplyChangeKinds changeKinds,
        IReadOnlyList<PairInboundDeltaHint> deltaHints)
    {
        foreach (var hint in deltaHints)
        {
            if (!TryMapChangeFromHint(hint, out var mappedChange))
            {
                continue;
            }

            AddChange(updatedData, ref changeKinds, ResolveHintObjectKind(hint), mappedChange);
        }
    }

    private static void AddChange(
        PairApplyObjectChangeMap updatedData,
        ref PairApplyChangeKinds changeKinds,
        ObjectKind objectKind,
        PlayerChanges mappedChange)
    {
        updatedData.Add(objectKind, mappedChange);
        PairApplyChangeSet.AccumulateChangeKinds(ref changeKinds, mappedChange);
    }

    private static ObjectKind ResolveHintObjectKind(PairInboundDeltaHint hint)
        => PairChangeTypeRules.ResolveTargetObjectKind(hint.Type, hint.ObjectKind);

    private static bool TryMapChangeFromHint(PairInboundDeltaHint hint, out PlayerChanges mappedChange)
        => PairChangeTypeRules.TryMapToPlayerChanges(hint.Type, out mappedChange);
}
