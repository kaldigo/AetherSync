using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;

namespace LightlessSync.PlayerData.Pairs;

internal enum PairOutboundDispatchRoute
{
    None = 0,
    Full = 1,
    VisualSingle = 2,
    VisualBatch = 3,
    Mods = 4,
}

/// <summary> summarizes which outbound payload routes are valid for current pending state </summary>
internal readonly record struct PairOutboundDispatchPlan(
    bool HasVisualChanges,
    bool HasManipulationChanges,
    bool HasNonManipulationVisualChanges,
    bool HasModChanges,
    bool RequiresFullRefresh,
    bool UseSingleVisualRoute);

/// <summary> holds recipients grouped by outbound route for one dispatch step </summary>
internal readonly record struct PairOutboundRecipientGroups(
    List<UserData> FullRecipients,
    List<UserData> VisualSingleRecipients,
    List<UserData> VisualBatchRecipients,
    List<UserData> ModRecipients)
{
    public bool HasDispatchRoutes
        => FullRecipients.Count > 0
            || VisualSingleRecipients.Count > 0
            || VisualBatchRecipients.Count > 0
            || ModRecipients.Count > 0;
}

/// <summary> describes which payload fragments need to be prepared for one dispatch step </summary>
internal readonly record struct PairOutboundPayloadPlan(
    bool HasDispatchRoutes,
    bool IncludeFullData,
    bool IncludeVisualDelta,
    bool IncludeSingleVisual,
    bool IncludeModDelta);

/// <summary> shared outbound pair route and delay rules </summary>
internal static class PairOutboundDispatchRules
{
    public static bool HasModChanges(PairOutboundPendingStateSnapshot pendingState)
        => pendingState.Types.HasFlag(PairChangeType.ModdedPaths);

    public static bool HasManipulationChanges(PairOutboundPendingStateSnapshot pendingState)
        => pendingState.Types.HasFlag(PairChangeType.Manipulation);

    public static bool HasNonManipulationVisualChanges(PairOutboundPendingStateSnapshot pendingState)
        => (pendingState.Types & ~(PairChangeType.ModdedPaths | PairChangeType.Manipulation)) != PairChangeType.None;

    public static bool HasVisualChanges(PairOutboundPendingStateSnapshot pendingState)
        => HasManipulationChanges(pendingState) || HasNonManipulationVisualChanges(pendingState);

    public static bool CanUseSingleVisualRoute(PairOutboundPendingStateSnapshot pendingState)
    {
        if (pendingState.RequiresFullRefresh || pendingState.PendingUpdates.Count != 1)
        {
            return false;
        }

        var pendingUpdate = pendingState.PendingUpdates[0];
        if (pendingUpdate.RequiresFullRefresh || pendingUpdate.Type == PairChangeType.None)
        {
            return false;
        }

        return pendingUpdate.Type != PairChangeType.Glamourer;
    }

    public static PairOutboundDispatchPlan ResolveDispatchPlan(PairOutboundPendingStateSnapshot pendingState)
    {
        var hasManipulationChanges = HasManipulationChanges(pendingState);
        var hasNonManipulationVisualChanges = HasNonManipulationVisualChanges(pendingState);
        var hasVisualChanges = hasManipulationChanges || hasNonManipulationVisualChanges;

        return new PairOutboundDispatchPlan(
            hasVisualChanges,
            hasManipulationChanges,
            hasNonManipulationVisualChanges,
            HasModChanges(pendingState),
            pendingState.RequiresFullRefresh,
            CanUseSingleVisualRoute(pendingState));
    }

    public static PairOutboundPayloadPlan ResolvePayloadPlan(PairOutboundRecipientGroups recipientGroups)
    {
        var hasDispatchRoutes = recipientGroups.HasDispatchRoutes;

        return new PairOutboundPayloadPlan(
            hasDispatchRoutes,
            recipientGroups.FullRecipients.Count > 0,
            recipientGroups.VisualBatchRecipients.Count > 0,
            recipientGroups.VisualSingleRecipients.Count > 0,
            recipientGroups.ModRecipients.Count > 0);
    }

    public static PairOutboundDispatchRoute ResolveRecipientRoute(
        bool hasPreviousData,
        bool forced,
        bool hasFullBaseline,
        bool pairSupportsDeltaUpdates,
        PairOutboundDispatchPlan dispatchPlan)
    {
        if (!hasPreviousData || forced || dispatchPlan.RequiresFullRefresh || !hasFullBaseline)
        {
            return PairOutboundDispatchRoute.Full;
        }

        if (!dispatchPlan.HasVisualChanges && !dispatchPlan.HasModChanges)
        {
            return PairOutboundDispatchRoute.None;
        }

        if (!pairSupportsDeltaUpdates)
        {
            return PairOutboundDispatchRoute.Full;
        }

        if (dispatchPlan.HasModChanges && dispatchPlan.HasNonManipulationVisualChanges)
        {
            return PairOutboundDispatchRoute.Full;
        }

        if (dispatchPlan.HasModChanges)
        {
            return PairOutboundDispatchRoute.Mods;
        }

        if (dispatchPlan.HasManipulationChanges && dispatchPlan.HasVisualChanges)
        {
            return dispatchPlan.UseSingleVisualRoute ? PairOutboundDispatchRoute.VisualSingle : PairOutboundDispatchRoute.VisualBatch;
        }

        return dispatchPlan.UseSingleVisualRoute ? PairOutboundDispatchRoute.VisualSingle : PairOutboundDispatchRoute.VisualBatch;
    }

}
