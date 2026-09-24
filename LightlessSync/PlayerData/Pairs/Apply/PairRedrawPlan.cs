using System.Collections.Immutable;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Utils;

namespace LightlessSync.PlayerData.Pairs
{
    internal readonly record struct PairPlannedRedraw(
        ObjectKind ObjectKind,
        PairChangeType Changes,
        PairChangeType Causes,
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
                    changes |= entry.Causes;
                }
            }

            return changes;
        }

        public static PairRedrawPlan Create(CharacterSyncSnapshot acknowledged, CharacterSyncSnapshot desired,
            PairApplyChangeSet changeSet, PairChangeType unsettledTypes)
        {
            List<PairPlannedRedraw> entries = [];
            foreach (var (objectKind, changes) in changeSet)
            {
                if (changes.Has(PairChangeType.ModdedPaths))
                {
                    var decision = unsettledTypes.Has(PairChangeType.ModdedPaths)
                        ? PairRedrawDecision.HardRedraw
                        : ResolveModRedrawDecision(acknowledged, desired, objectKind);
                    if (decision != PairRedrawDecision.None)
                    {
                        entries.Add(new PairPlannedRedraw(objectKind, changes, PairChangeType.ModdedPaths, decision));
                    }
                }

                if (objectKind == ObjectKind.Player && changes.Has(PairChangeType.Manipulation))
                {
                    entries.Add(new PairPlannedRedraw(objectKind, changes, PairChangeType.Manipulation,
                        PairRedrawDecision.HardRedraw));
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
