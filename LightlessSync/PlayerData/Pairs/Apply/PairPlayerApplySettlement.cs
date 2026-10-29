using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.PlayerData.Pairs
{
    /// <summary> player fields acknowledged, deferred, or awaiting retry after apply </summary>
    internal readonly record struct PairPlayerApplySettlement(
        PairChangeType AppliedTypes,
        PairChangeType DeferredTypes,
        PairChangeType RetryTypes)
    {
        /// <summary> returns successful effects for redraw without acknowledging blocked fields </summary>
        public static PairChangeType GetAppliedRedrawTypes(PlayerRealizationPlan plan,
            IReadOnlyList<PairIntegrationApplyStepReport> steps)
        {
            var appliedTypes = PairChangeType.None;
            var invalidatedTypes = PairChangeType.None;
            foreach (var step in steps)
            {
                invalidatedTypes |= step.Result.InvalidatedTypes;
                if (step.Result.Disposition == IntegrationApplyDisposition.Applied)
                {
                    appliedTypes |= step.Types;
                }
            }

            // a mod state apply publishes player manipulation together with all object paths
            if (appliedTypes.Has(PairChangeType.ModdedPaths))
            {
                appliedTypes |= PairChangeType.Manipulation;
            }

            return appliedTypes & plan.ChangeSet.Get(ObjectKind.Player) & ~invalidatedTypes;
        }

        /// <summary> classifies player fields using the actual redraw outcome </summary>
        public static PairPlayerApplySettlement Classify(PlayerRealizationPlan plan,
            IReadOnlyList<PairIntegrationApplyStepReport> steps, bool redrawSucceeded)
        {
            var selectedPlayerTypes = plan.ChangeSet.Get(ObjectKind.Player);
            var plannedRedrawTypes = plan.RedrawPlan.GetChangesRequiringRedraw(ObjectKind.Player);
            var appliedTypes = PairChangeType.None;
            var deferredTypes = PairChangeType.None;
            var retryTypes = PairChangeType.None;

            foreach (var step in steps)
            {
                retryTypes |= step.Result.InvalidatedTypes;
                var playerTypes = step.Types & selectedPlayerTypes;
                if (playerTypes == PairChangeType.None)
                {
                    continue;
                }

                if (step.Result.Disposition == IntegrationApplyDisposition.DeferredOptional)
                {
                    deferredTypes |= playerTypes;
                    continue;
                }

                if (step.Result.Disposition == IntegrationApplyDisposition.Applied &&
                    (!step.RequiresSuccessfulRedraw(plannedRedrawTypes) || redrawSucceeded))
                {
                    appliedTypes |= playerTypes;
                }
                else
                {
                    retryTypes |= playerTypes;
                }
            }

            deferredTypes &= ~retryTypes;
            appliedTypes &= ~(retryTypes | deferredTypes);
            return new PairPlayerApplySettlement(appliedTypes, deferredTypes, retryTypes);
        }
    }
}
