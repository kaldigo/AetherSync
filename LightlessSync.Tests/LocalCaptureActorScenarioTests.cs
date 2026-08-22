using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Services;

namespace LightlessSync.Tests
{
    public sealed class LocalCaptureActorScenarioTests
    {
        private static readonly DateTimeOffset Start = new(2026, 7, 23, 12, 0, 0, TimeSpan.Zero);

        [Fact]
        public void Each_completion_consumes_only_its_active_fact_across_consecutive_changes()
        {
            var slot = new SyntheticCaptureSlot(150);
            var actor = CreateActor(slot);
            slot.Invalidate("older", Start);

            var first = actor.TryBegin(Start.AddMilliseconds(150), true, true, true);
            Assert.Equal(LocalCaptureActorAttemptKind.Incremental, first.Kind);
            Assert.Equal("older", slot.ActivePayload);

            slot.Invalidate("newer", Start.AddMilliseconds(151));
            slot.CompleteActive(Start.AddMilliseconds(152));
            actor.CompleteIncremental();

            Assert.False(actor.TryBegin(Start.AddMilliseconds(300), true, true, true).Started);
            Assert.Equal(LocalCaptureActorAttemptKind.Incremental,
                actor.TryBegin(Start.AddMilliseconds(301), true, true, true).Kind);
            Assert.Equal("newer", slot.ActivePayload);

            slot.Invalidate("latest", Start.AddMilliseconds(302));
            slot.CompleteActive(Start.AddMilliseconds(303));
            actor.CompleteIncremental();

            Assert.False(actor.TryBegin(Start.AddMilliseconds(451), true, true, true).Started);
            Assert.Equal(LocalCaptureActorAttemptKind.Incremental,
                actor.TryBegin(Start.AddMilliseconds(452), true, true, true).Kind);
            Assert.Equal("latest", slot.ActivePayload);
            slot.CompleteActive(Start.AddMilliseconds(453));
            actor.CompleteIncremental();
            Assert.False(actor.HasWork);
        }

        [Fact]
        public void Retrying_an_active_slot_merges_it_behind_the_newer_payload()
        {
            var slot = new SyntheticCaptureSlot(150);
            var actor = CreateActor(slot);
            slot.Invalidate("older", Start);
            Assert.Equal(LocalCaptureActorAttemptKind.Incremental,
                actor.TryBegin(Start.AddMilliseconds(150), true, true, true).Kind);

            slot.Invalidate("newer", Start.AddMilliseconds(200));
            slot.RetryActive();
            slot.CompleteActive(Start.AddMilliseconds(201));
            actor.CompleteIncremental();

            Assert.False(actor.TryBegin(Start.AddMilliseconds(350), true, true, true).Started);
            Assert.Equal(LocalCaptureActorAttemptKind.Incremental,
                actor.TryBegin(Start.AddMilliseconds(351), true, true, true).Kind);
            Assert.Equal("newer", slot.ActivePayload);
        }

        [Fact]
        public void Sources_keep_independent_debounce_deadlines_but_due_sources_commit_together()
        {
            var fast = new SyntheticCaptureSlot(150);
            var slow = new SyntheticCaptureSlot(1000);
            var actor = CreateActor(fast, slow);
            fast.Invalidate("fast", Start);
            slow.Invalidate("slow", Start);

            Assert.Equal(LocalCaptureActorAttemptKind.Incremental,
                actor.TryBegin(Start.AddMilliseconds(150), true, true, true).Kind);
            Assert.True(fast.IsActive);
            Assert.False(slow.IsActive);
            fast.CompleteActive(Start.AddMilliseconds(150));
            actor.CompleteIncremental();

            Assert.Equal(LocalCaptureActorAttemptKind.Incremental,
                actor.TryBegin(Start.AddMilliseconds(1000), true, true, true).Kind);
            Assert.True(slow.IsActive);
        }

        [Fact]
        public void Next_attempt_deadline_preserves_incremental_before_full_ordering()
        {
            var slot = new SyntheticCaptureSlot(1000);
            var actor = CreateActor(slot);
            slot.Invalidate("incremental", Start);
            actor.InvalidateFull(ObjectKindSet.From(ObjectKind.Player), Start.AddMilliseconds(100));

            Assert.Equal(Start.AddMilliseconds(100), actor.GetNextAttemptAt(false));
            Assert.Equal(Start.AddMilliseconds(1000), actor.GetNextAttemptAt(true));
        }

        [Fact]
        public void Initial_full_capture_supersedes_older_incremental_facts_without_losing_newer_events()
        {
            var slot = new SyntheticCaptureSlot(150);
            var actor = CreateActor(slot);
            actor.InvalidateFull(ObjectKindSet.From(ObjectKind.Player), Start);
            slot.Invalidate("before-baseline", Start);

            var baseline = actor.TryBegin(Start, false, true, true);

            Assert.Equal(LocalCaptureActorAttemptKind.Full, baseline.Kind);
            Assert.True(baseline.CoversPendingBaselineChanges);
            Assert.Equal("before-baseline", slot.ActivePayload);

            slot.Invalidate("during-baseline", Start.AddMilliseconds(1));
            slot.MarkActiveCoveredByFull();
            actor.CompleteFull(baseline, true, Start.AddMilliseconds(2));

            Assert.False(slot.IsActive);
            Assert.True(slot.HasPending);
            Assert.False(actor.TryBegin(Start.AddMilliseconds(150), true, true, true).Started);
            Assert.Equal(LocalCaptureActorAttemptKind.Incremental,
                actor.TryBegin(Start.AddMilliseconds(151), true, true, true).Kind);
            Assert.Equal("during-baseline", slot.ActivePayload);
        }

        [Fact]
        public void Initial_full_capture_preserves_pending_work_for_an_unavailable_source()
        {
            var slot = new SyntheticCaptureSlot(150);
            var actor = CreateActor(slot);
            actor.InvalidateFull(ObjectKindSet.From(ObjectKind.Player), Start);
            slot.Invalidate("known-from-event", Start);

            var baseline = actor.TryBegin(Start, false, true, true);
            Assert.Equal(LocalCaptureActorAttemptKind.Full, baseline.Kind);

            // Omitting a captured-source result represents an optional integration
            // that failed while the rest of the full capture succeeded.
            actor.CompleteFull(baseline, true, Start.AddMilliseconds(1));

            Assert.True(slot.HasPending);
            Assert.Equal(LocalCaptureActorAttemptKind.Incremental,
                actor.TryBegin(Start.AddMilliseconds(150), true, true, true).Kind);
            Assert.Equal("known-from-event", slot.ActivePayload);
        }

        [Fact]
        public void Full_capture_failures_retry_with_capped_backoff()
        {
            var actor = CreateActor();
            actor.InvalidateFull(ObjectKindSet.From(ObjectKind.Player), Start);
            var attempt = BeginFull(actor, Start);

            var now = Start;
            var expectedDelays = new[] { 150, 300, 600, 1200, 2400, 4800, 5000 };
            foreach (var expectedDelay in expectedDelays)
            {
                var delay = actor.CompleteFull(attempt, false, now);
                Assert.Equal(TimeSpan.FromMilliseconds(expectedDelay), delay);
                Assert.False(actor.TryBegin(now.Add(delay).AddTicks(-1), true, true, true).Started);
                now = now.Add(delay);
                attempt = BeginFull(actor, now);
            }

            actor.CompleteFull(attempt, true, now);
            Assert.False(actor.HasWork);
        }

        [Fact]
        public void Full_capture_work_arriving_during_an_active_attempt_waits_and_is_not_lost()
        {
            var actor = CreateActor();
            actor.InvalidateFull(ObjectKindSet.From(ObjectKind.Player), Start);
            var playerAttempt = BeginFull(actor, Start);

            actor.InvalidateFull(ObjectKindSet.From(ObjectKind.Pet), Start.AddMilliseconds(50));
            Assert.False(actor.TryBegin(Start.AddSeconds(1), true, true, true).Started);

            actor.CompleteFull(playerAttempt, true, Start.AddMilliseconds(50));
            var petAttempt = BeginFull(actor, Start.AddSeconds(1));
            Assert.True(petAttempt.FullCaptureKinds.SetEquals(ObjectKindSet.From(ObjectKind.Pet)));
            actor.CompleteFull(petAttempt, true, Start.AddSeconds(1));
            Assert.False(actor.HasWork);
        }

        [Fact]
        public void Newly_queued_full_capture_can_start_at_its_deadline()
        {
            var actor = CreateActor();
            actor.InvalidateFull(ObjectKindSet.From(ObjectKind.Player), Start.AddMilliseconds(100));

            var attempt = BeginFull(actor, Start.AddMilliseconds(100));
            Assert.True(attempt.FullCaptureKinds.SetEquals(ObjectKindSet.From(ObjectKind.Player)));
            actor.CompleteFull(attempt, true, Start.AddMilliseconds(100));
            Assert.False(actor.HasWork);
        }

        private static LocalCaptureActorAttempt BeginFull(LocalCaptureActorState actor, DateTimeOffset now)
        {
            var attempt = actor.TryBegin(now, true, true, true);
            Assert.Equal(LocalCaptureActorAttemptKind.Full, attempt.Kind);
            return attempt;
        }

        private static LocalCaptureActorState CreateActor(params LocalCaptureSlot[] slots)
        {
            return new LocalCaptureActorState(slots, TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(5));
        }

        private sealed class SyntheticCaptureSlot(int debounceMilliseconds) : LocalCaptureSlot(debounceMilliseconds)
        {
            private string? _active;
            private string? _pending;

            public string? ActivePayload => _active;

            public void Invalidate(string payload, DateTimeOffset now)
            {
                lock (Gate)
                {
                    _pending = payload;
                    MarkPendingUnderLock(now);
                }

                NotifyPending();
            }

            protected override void MovePendingToActiveUnderLock()
            {
                _active = _pending;
                _pending = null;
            }

            protected override void MergeActiveIntoPendingUnderLock()
            {
                _pending ??= _active;
            }

            protected override void ClearActiveUnderLock()
            {
                _active = null;
            }

            protected override ValueTask<LocalCaptureResult> CaptureActiveCoreAsync(LocalCaptureContext context,
                CancellationToken cancellationToken)
            {
                return ValueTask.FromResult(LocalCaptureResult.Empty);
            }

            public override ValueTask<LocalCaptureResult> CaptureFullAsync(ObjectKindSet capturableObjectKinds,
                LocalCaptureContext context, CancellationToken cancellationToken)
            {
                return ValueTask.FromResult(LocalCaptureResult.Empty);
            }
        }
    }
}