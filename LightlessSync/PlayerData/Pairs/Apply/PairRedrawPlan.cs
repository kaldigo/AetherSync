using System.Collections.Immutable;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Utils;

namespace LightlessSync.PlayerData.Pairs
{
    internal readonly record struct PairPlannedRedraw(
        ObjectKind ObjectKind,
        PairChangeType Changes,
        PairRedrawDecision Decision);

    /// <summary>Redraws required by one player apply plan.</summary>
    internal sealed record PairRedrawPlan(ImmutableArray<PairPlannedRedraw> Entries)
    {
        public PairChangeType GetChangesRequiringRedraw(ObjectKind objectKind)
        {
            var changes = PairChangeType.None;
            foreach (var entry in Entries)
            {
                if (entry.ObjectKind == objectKind && entry.Decision != PairRedrawDecision.None)
                {
                    changes |= entry.Changes & (PairChangeType.ModdedPaths | PairChangeType.Manipulation);
                }
            }

            return changes;
        }

        public static PairRedrawPlan Create(CharacterSyncSnapshot acknowledged, CharacterSyncSnapshot desired,
            PairApplyChangeSet changeSet)
        {
            List<PairPlannedRedraw> entries = [];
            foreach (var (objectKind, changes) in changeSet)
            {
                var decision = changes.Has(PairChangeType.ModdedPaths)
                    ? ResolveModRedrawDecision(acknowledged, desired, objectKind)
                    : PairRedrawDecision.None;
                if (objectKind == ObjectKind.Player &&
                    decision != PairRedrawDecision.HardRedraw &&
                    changes.Has(PairChangeType.Manipulation))
                {
                    decision = PairRedrawDecision.HardRedraw;
                }

                if (decision != PairRedrawDecision.None)
                {
                    entries.Add(new PairPlannedRedraw(objectKind, changes, decision));
                }
            }

            return new PairRedrawPlan([.. entries]);
        }

        private static PairRedrawDecision ResolveModRedrawDecision(CharacterSyncSnapshot acknowledged,
            CharacterSyncSnapshot desired, ObjectKind objectKind)
        {
            var previousReplacements = acknowledged.GetFiles(PairChangeType.ModdedPaths, objectKind);
            var desiredReplacements = desired.GetFiles(PairChangeType.ModdedPaths, objectKind);
            var changedEntries = previousReplacements
                .Where(previous => !desiredReplacements.Any(previous.SemanticallyEquals))
                .Concat(desiredReplacements.Where(current => !previousReplacements.Any(current.SemanticallyEquals)))
                .ToArray();

            if (PairRedrawPathRules.HasFullRedrawPath(changedEntries))
            {
                return PairRedrawDecision.HardRedraw;
            }

            if (objectKind == ObjectKind.Player && PairRedrawPathRules.HasTextureOrMaterialOnlyPath(changedEntries))
            {
                return PairRedrawDecision.DeferredSoftReapply;
            }

            return PairRedrawDecision.SoftReapply;
        }
    }
}
