namespace LightlessSync.PlayerData.Pairs
{
    internal enum DormantRuntimeRetirementReason
    {
        LeaseExpired,
        CapacityExceeded
    }

    internal readonly record struct DormantRuntimeRetentionCandidate<T>(
        T Runtime,
        DateTime VisibilityLostAt,
        bool RetirementBlocked) where T : notnull;

    internal readonly record struct DormantRuntimeRetirement<T>(
        DormantRuntimeRetentionCandidate<T> Candidate,
        DormantRuntimeRetirementReason Reason) where T : notnull;

    /// <summary>
    /// Chooses dormant runtimes for <see cref="PairManager"/> to retire. It
    /// selects runtimes unseen for two minutes and, when more than 300 are
    /// retained, selects the oldest additional runtimes. Candidates with
    /// blocked retirement are skipped.
    /// </summary>
    internal static class DormantRuntimeRetentionPolicy
    {
        internal static readonly TimeSpan RetentionPeriod = TimeSpan.FromSeconds(120);
        internal const int MaximumRetainedRuntimes = 300;

        public static IReadOnlyList<DormantRuntimeRetirement<T>> SelectRetirements<T>(
            IEnumerable<DormantRuntimeRetentionCandidate<T>> source, DateTime now) where T : notnull
        {
            var candidates = source.OrderBy(static candidate => candidate.VisibilityLostAt).ToArray();
            if (candidates.Length == 0)
            {
                return [];
            }

            List<DormantRuntimeRetirement<T>> retirements = [];
            HashSet<T> selected = [];
            foreach (var candidate in candidates)
            {
                if (candidate.RetirementBlocked || now - candidate.VisibilityLostAt < RetentionPeriod)
                {
                    continue;
                }

                retirements.Add(new DormantRuntimeRetirement<T>(candidate, DormantRuntimeRetirementReason.LeaseExpired));
                selected.Add(candidate.Runtime);
            }

            var retainedAfterExpiry = candidates.Length - retirements.Count;
            var excess = Math.Max(0, retainedAfterExpiry - MaximumRetainedRuntimes);
            if (excess == 0)
            {
                return retirements;
            }

            foreach (var candidate in candidates)
            {
                if (excess == 0 || candidate.RetirementBlocked || selected.Contains(candidate.Runtime))
                {
                    continue;
                }

                retirements.Add(new DormantRuntimeRetirement<T>(candidate, DormantRuntimeRetirementReason.CapacityExceeded));
                selected.Add(candidate.Runtime);
                excess--;
            }

            return retirements;
        }
    }
}
