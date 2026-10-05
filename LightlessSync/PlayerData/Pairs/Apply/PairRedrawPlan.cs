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
        private const int SmallReplacementComparisonLimit = 64;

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
            if (CharacterFieldValue.From(previousReplacements)
                .SemanticallyEquals(CharacterFieldValue.From(desiredReplacements)))
            {
                return PairRedrawDecision.SoftReapply;
            }

            bool onlyTextureOrMaterialPaths = objectKind == ObjectKind.Player;
            bool hasChangedPath = false;
            if (previousReplacements.IsEmpty || desiredReplacements.IsEmpty)
            {
                foreach (NormalizedFileReplacement changed in previousReplacements.IsEmpty
                    ? desiredReplacements : previousReplacements)
                {
                    if (InspectChangedPaths(changed, ref onlyTextureOrMaterialPaths, ref hasChangedPath))
                    {
                        return PairRedrawDecision.HardRedraw;
                    }
                }
            }
            else
            {
                HashSet<NormalizedFileReplacement>? matches = previousReplacements.Length + (long)desiredReplacements.Length
                    <= SmallReplacementComparisonLimit ? null : new(
                        Math.Max(previousReplacements.Length, desiredReplacements.Length),
                        FileReplacementSemanticComparer.Instance);
                if (InspectUnmatchedPaths(previousReplacements, desiredReplacements, matches,
                        ref onlyTextureOrMaterialPaths, ref hasChangedPath) ||
                    InspectUnmatchedPaths(desiredReplacements, previousReplacements, matches,
                        ref onlyTextureOrMaterialPaths, ref hasChangedPath))
                {
                    return PairRedrawDecision.HardRedraw;
                }
            }

            return onlyTextureOrMaterialPaths && hasChangedPath
                ? PairRedrawDecision.DeferredSoftReapply
                : PairRedrawDecision.SoftReapply;
        }

        private static bool InspectUnmatchedPaths(ImmutableArray<NormalizedFileReplacement> candidates,
            ImmutableArray<NormalizedFileReplacement> other, HashSet<NormalizedFileReplacement>? matches,
            ref bool onlyTextureOrMaterialPaths, ref bool hasChangedPath)
        {
            if (matches is not null)
            {
                matches.Clear();
                foreach (NormalizedFileReplacement replacement in other)
                {
                    matches.Add(replacement);
                }
            }

            foreach (NormalizedFileReplacement candidate in candidates)
            {
                bool matched = matches is not null ? matches.Contains(candidate) : HasMatchingReplacement(candidate, other);
                if (!matched && InspectChangedPaths(candidate, ref onlyTextureOrMaterialPaths, ref hasChangedPath))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasMatchingReplacement(NormalizedFileReplacement candidate,
            ImmutableArray<NormalizedFileReplacement> replacements)
        {
            foreach (NormalizedFileReplacement replacement in replacements)
            {
                if (candidate.SemanticallyEquals(replacement))
                    return true;
            }

            return false;
        }

        private static bool InspectChangedPaths(NormalizedFileReplacement changed,
            ref bool onlyTextureOrMaterialPaths, ref bool hasChangedPath)
        {
            foreach (string path in changed.GamePaths)
            {
                if (PairRedrawPathRules.IsFullRedrawPath(path))
                {
                    return true;
                }

                hasChangedPath = true;
                if (onlyTextureOrMaterialPaths && !PairRedrawPathRules.IsTextureOrMaterialPath(path))
                {
                    onlyTextureOrMaterialPaths = false;
                }
            }

            return false;
        }

        private sealed class FileReplacementSemanticComparer : IEqualityComparer<NormalizedFileReplacement>
        {
            public static readonly FileReplacementSemanticComparer Instance = new();

            public bool Equals(NormalizedFileReplacement? left, NormalizedFileReplacement? right)
            {
                return ReferenceEquals(left, right) || left is not null && right is not null && left.SemanticallyEquals(right);
            }

            public int GetHashCode(NormalizedFileReplacement replacement)
            {
                HashCode hash = new();
                hash.Add(replacement.Hash, StringComparer.Ordinal);
                hash.Add(replacement.FileSwapPath, StringComparer.Ordinal);
                foreach (string gamePath in replacement.GamePaths.AsSpan())
                {
                    hash.Add(gamePath, StringComparer.Ordinal);
                }

                return hash.ToHashCode();
            }
        }
    }
}
