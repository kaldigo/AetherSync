using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging.Abstractions;

namespace LightlessSync.Tests
{
    public sealed class PairRedrawEventScenarioTests
    {
        [Fact]
        public void Final_admission_check_sees_a_redraw_that_arrived_after_an_earlier_observation()
        {
            var mediator = CreateMediator();
            using var tracker = new PairRedrawEventTracker(NullLogger<PairRedrawEventTracker>.Instance, mediator);
            var address = (nint)0x1234;
            const int objectIndex = 42;
            var baseline = tracker.CaptureBaseline(address, objectIndex);

            var earlyObservation = tracker.ObserveRedrawAfter(baseline, address, objectIndex);
            tracker.RecordRedraw(new PenumbraRedrawMessage(address, objectIndex, false));
            var admissionObservation = tracker.ObserveRedrawAfter(baseline, address, objectIndex);

            Assert.False(earlyObservation.HasEventAfterBaseline);
            Assert.True(admissionObservation.HasEventAfterBaseline,
                $"status={admissionObservation.Status}, baseline={admissionObservation.Baseline}, latest={admissionObservation.LatestSequence}");
            Assert.Equal(PairRedrawEventObservationStatus.ExactEventAfterBaseline, admissionObservation.Status);
        }

        [Fact]
        public void Missing_or_unrelated_redraw_events_never_authorize_a_skip()
        {
            var mediator = CreateMediator();
            using var tracker = new PairRedrawEventTracker(NullLogger<PairRedrawEventTracker>.Instance, mediator);
            var address = (nint)0x1234;
            const int objectIndex = 42;
            var baseline = tracker.CaptureBaseline(address, objectIndex);

            tracker.RecordRedraw(new PenumbraRedrawMessage((nint)0x5678, objectIndex + 1, false));

            Assert.False(tracker.ObserveRedrawAfter(baseline, address, objectIndex).HasEventAfterBaseline);
            Assert.False(tracker.ObserveRedrawAfter(baseline, (nint)0x9999, objectIndex).HasEventAfterBaseline);
            Assert.False(tracker.ObserveRedrawAfter(default, address, objectIndex).HasEventAfterBaseline);
        }

        [Fact]
        public void Redraw_for_the_previous_actor_does_not_authorize_a_replacement_actor_skip()
        {
            var mediator = CreateMediator();
            using var tracker = new PairRedrawEventTracker(NullLogger<PairRedrawEventTracker>.Instance, mediator);
            var previousAddress = (nint)0x1234;
            var replacementAddress = (nint)0x5678;
            const int objectIndex = 42;
            var baseline = tracker.CaptureBaseline(previousAddress, objectIndex);
            tracker.RecordRedraw(new PenumbraRedrawMessage(previousAddress, objectIndex, false));

            var observation = tracker.ObserveRedrawAfter(baseline, replacementAddress, objectIndex);

            Assert.Equal(PairRedrawEventObservationStatus.ActorChanged, observation.Status);
            Assert.False(observation.HasEventAfterBaseline);
        }

        [Fact]
        public void Back_to_back_redraws_advance_only_the_exact_target_baseline()
        {
            var mediator = CreateMediator();
            using var tracker = new PairRedrawEventTracker(NullLogger<PairRedrawEventTracker>.Instance, mediator);
            var firstAddress = (nint)0x1234;
            var secondAddress = (nint)0x5678;
            var firstBaseline = tracker.CaptureBaseline(firstAddress, 41);
            var secondBaseline = tracker.CaptureBaseline(secondAddress, 42);

            tracker.RecordRedraw(new PenumbraRedrawMessage(firstAddress, 41, false));

            Assert.True(tracker.ObserveRedrawAfter(firstBaseline, firstAddress, 41).HasEventAfterBaseline);
            Assert.False(tracker.ObserveRedrawAfter(secondBaseline, secondAddress, 42).HasEventAfterBaseline);
            firstBaseline = tracker.CaptureBaseline(firstAddress, 41);

            tracker.RecordRedraw(new PenumbraRedrawMessage(secondAddress, 42, false));

            Assert.False(tracker.ObserveRedrawAfter(firstBaseline, firstAddress, 41).HasEventAfterBaseline);
            Assert.True(tracker.ObserveRedrawAfter(secondBaseline, secondAddress, 42).HasEventAfterBaseline);
        }

        private static LightlessMediator CreateMediator()
        {
            return new LightlessMediator(NullLogger<LightlessMediator>.Instance, null!, null!);
        }
    }
}