using LightlessSync.PlayerData.Pairs;

namespace LightlessSync.Tests
{
    public sealed class DormantRuntimeRetentionPolicyScenarioTests
    {
        [Fact]
        public void Lease_expires_at_120_seconds_but_not_before()
        {
            var now = new DateTime(2026, 8, 16, 12, 0, 0, DateTimeKind.Utc);
            var retained = Candidate("retained",
                now - DormantRuntimeRetentionPolicy.RetentionPeriod + TimeSpan.FromTicks(1));
            var expired = Candidate("expired", now - DormantRuntimeRetentionPolicy.RetentionPeriod);

            var retirements = DormantRuntimeRetentionPolicy.SelectRetirements([retained, expired], now);

            var retirement = Assert.Single(retirements);
            Assert.Equal("expired", retirement.Candidate.Runtime);
            Assert.Equal(DormantRuntimeRetirementReason.LeaseExpired, retirement.Reason);
            Assert.Equal(TimeSpan.FromSeconds(120), DormantRuntimeRetentionPolicy.RetentionPeriod);
        }

        [Fact]
        public void Capacity_evicts_the_oldest_runtimes_and_keeps_the_newest_300()
        {
            var now = new DateTime(2026, 8, 16, 12, 0, 0, DateTimeKind.Utc);
            var candidates = Enumerable.Range(0, DormantRuntimeRetentionPolicy.MaximumRetainedRuntimes + 2)
                .Select(index => Candidate($"runtime-{index:D3}", now.AddMilliseconds(index)))
                .ToArray();

            var retirements = DormantRuntimeRetentionPolicy.SelectRetirements(candidates, now.AddSeconds(1));

            Assert.Equal(2, retirements.Count);
            Assert.Equal(["runtime-000", "runtime-001"],
                retirements.Select(static retirement => retirement.Candidate.Runtime));
            Assert.All(retirements,
                static retirement => Assert.Equal(DormantRuntimeRetirementReason.CapacityExceeded, retirement.Reason));
            Assert.Equal(300, DormantRuntimeRetentionPolicy.MaximumRetainedRuntimes);
        }

        [Fact]
        public void Busy_runtimes_count_toward_capacity_but_are_not_selected()
        {
            var now = new DateTime(2026, 8, 16, 12, 0, 0, DateTimeKind.Utc);
            var candidates = Enumerable.Range(0, DormantRuntimeRetentionPolicy.MaximumRetainedRuntimes + 2)
                .Select(index => Candidate($"runtime-{index:D3}", now.AddMilliseconds(index), index == 0))
                .ToArray();

            var retirements = DormantRuntimeRetentionPolicy.SelectRetirements(candidates, now.AddSeconds(1));

            Assert.Equal(2, retirements.Count);
            Assert.Equal(["runtime-001", "runtime-002"],
                retirements.Select(static retirement => retirement.Candidate.Runtime));
        }

        [Fact]
        public void Expired_retirements_are_removed_before_capacity_is_evaluated()
        {
            var now = new DateTime(2026, 8, 16, 12, 0, 0, DateTimeKind.Utc);
            var candidates = Enumerable.Range(0, DormantRuntimeRetentionPolicy.MaximumRetainedRuntimes + 1)
                .Select(index => Candidate($"runtime-{index:D3}",
                    index == 0 ? now - DormantRuntimeRetentionPolicy.RetentionPeriod : now.AddMilliseconds(index)))
                .ToArray();

            var retirements = DormantRuntimeRetentionPolicy.SelectRetirements(candidates, now);

            var retirement = Assert.Single(retirements);
            Assert.Equal("runtime-000", retirement.Candidate.Runtime);
            Assert.Equal(DormantRuntimeRetirementReason.LeaseExpired, retirement.Reason);
        }

        private static DormantRuntimeRetentionCandidate<string> Candidate(string runtime, DateTime visibilityLostAt,
            bool retirementBlocked = false)
        {
            return new DormantRuntimeRetentionCandidate<string>(runtime, visibilityLostAt, retirementBlocked);
        }
    }
}