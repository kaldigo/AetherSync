using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using Microsoft.Extensions.DependencyInjection;

namespace LightlessSync.Tests
{
    public sealed class InboundDesiredStateReducerScenarioTests
    {
        [Fact]
        public void Mixed_prebaseline_patch_is_buffered_without_exposing_partial_state()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var reducer = new InboundDesiredStateReducer(engine);
            var patch = Patch(engine, (PairChangeType.Honorific, "safe-before-baseline"),
                (PairChangeType.Glamourer, "requires-baseline"));

            var transition = reducer.Patch(InboundDesiredState.Initial(), patch);

            Assert.Equal(InboundDesiredMutationDisposition.BufferedUntilBaseline, transition.Disposition);
            Assert.False(transition.State.HasState);
            Assert.False(transition.State.HasBaseline);
            Assert.True(transition.State.Authority.IsEmpty);
            Assert.True(transition.State.PendingBeforeBaseline.TryGetString(PairChangeType.Honorific, ObjectKind.Player,
                out _));
            Assert.True(transition.State.PendingBeforeBaseline.TryGetString(PairChangeType.Glamourer, ObjectKind.Player,
                out _));
        }

        [Fact]
        public void Buffered_explicit_clear_overlays_the_first_baseline()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var reducer = new InboundDesiredStateReducer(engine);
            var state = InboundDesiredState.Initial();

            state = reducer.Patch(state, Patch(engine, (PairChangeType.Glamourer, "pending"))).State;
            state = reducer.Patch(state, Patch(engine, (PairChangeType.Glamourer, string.Empty))).State;
            var transition = reducer.Replace(state,
                engine.ImportFull(new CharacterData
                {
                    GlamourerData = new Dictionary<ObjectKind, string> { [ObjectKind.Player] = "baseline" }
                }));

            Assert.Equal(InboundDesiredMutationDisposition.Changed, transition.Disposition);
            Assert.True(transition.State.HasState);
            Assert.True(transition.State.HasBaseline);
            Assert.Equal(engine.Fields.Length, transition.State.Authority.Count);
            Assert.True(transition.State.PendingBeforeBaseline.IsEmpty);
            Assert.False(engine.ExportFull(Snapshot(engine, transition.State)).GlamourerData.ContainsKey(ObjectKind.Player));
            Assert.Equal(InboundDesiredMutationDisposition.NoChange,
                reducer.Replace(transition.State, Snapshot(engine, transition.State)).Disposition);
        }

        [Fact]
        public void Eligible_prebaseline_patch_changes_state_without_establishing_a_baseline()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var reducer = new InboundDesiredStateReducer(engine);
            var patch = Patch(engine, (PairChangeType.Honorific, "prebaseline title"));

            var changed = reducer.Patch(InboundDesiredState.Initial(), patch);
            var duplicate = reducer.Patch(changed.State, patch);

            Assert.Equal(InboundDesiredMutationDisposition.Changed, changed.Disposition);
            Assert.True(changed.State.HasState);
            Assert.False(changed.State.HasBaseline);
            Assert.False(changed.State.PendingBeforeBaseline.IsEmpty);
            Assert.True(changed.State.Authority.TryGetString(PairChangeType.Honorific, ObjectKind.Player, out var title));
            Assert.Equal("prebaseline title", title);
            Assert.Equal(InboundDesiredMutationDisposition.NoChange, duplicate.Disposition);
        }

        [Fact]
        public void Eligible_prebaseline_value_remains_newer_than_the_first_baseline()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var reducer = new InboundDesiredStateReducer(engine);
            var state = reducer.Patch(InboundDesiredState.Initial(),
                    Patch(engine, (PairChangeType.Honorific, "newer delta")))
                .State;

            var baseline = engine.ImportFull(new CharacterData { HonorificData = "older baseline" });
            var applied = reducer.Replace(state, baseline);

            Assert.Equal("newer delta",
                Snapshot(engine, applied.State).GetString(PairChangeType.Honorific, ObjectKind.Player));
            Assert.True(applied.State.HasBaseline);
            Assert.True(applied.State.PendingBeforeBaseline.IsEmpty);
        }

        [Fact]
        public void Prebaseline_explicit_clear_is_authoritative_knowledge()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var reducer = new InboundDesiredStateReducer(engine);

            var transition = reducer.Patch(InboundDesiredState.Initial(),
                Patch(engine, (PairChangeType.Honorific, string.Empty)));

            Assert.Equal(InboundDesiredMutationDisposition.Changed, transition.Disposition);
            Assert.True(transition.State.HasState);
            Assert.True(transition.State.Authority.TryGetString(PairChangeType.Honorific, ObjectKind.Player, out var title));
            Assert.Equal(string.Empty, title);
        }

        [Fact]
        public void Postbaseline_explicit_clear_changes_once_and_remains_authoritative()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var reducer = new InboundDesiredStateReducer(engine);
            var baseline = reducer.Replace(InboundDesiredState.Initial(),
                    engine.ImportFull(new CharacterData { HonorificData = "baseline title" }))
                .State;
            var clear = Patch(engine, (PairChangeType.Honorific, string.Empty));

            var changed = reducer.Patch(baseline, clear);
            var duplicate = reducer.Patch(changed.State, clear);

            Assert.Equal(InboundDesiredMutationDisposition.Changed, changed.Disposition);
            Assert.Equal(string.Empty,
                Snapshot(engine, changed.State).GetString(PairChangeType.Honorific, ObjectKind.Player));
            Assert.True(changed.State.Authority.TryGetString(PairChangeType.Honorific, ObjectKind.Player, out _));
            Assert.Equal(InboundDesiredMutationDisposition.NoChange, duplicate.Disposition);
        }

        [Fact]
        public void Buffered_overlay_has_no_size_cap_and_keeps_first_only_fields()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var reducer = new InboundDesiredStateReducer(engine);
            var state = InboundDesiredState.Initial();
            state = reducer.Patch(state,
                    Patch(engine, (PairChangeType.Honorific, "first only"), (PairChangeType.Glamourer, "glamour 0")))
                .State;

            for (var index = 1; index <= 40; index++)
            {
                state = reducer.Patch(state, Patch(engine, (PairChangeType.Glamourer, $"glamour {index}"))).State;
            }

            var applied = reducer.Replace(state, CharacterSyncAlgebra.Empty);

            var snapshot = Snapshot(engine, applied.State);
            Assert.Equal("first only", snapshot.GetString(PairChangeType.Honorific, ObjectKind.Player));
            Assert.Equal("glamour 40", snapshot.GetString(PairChangeType.Glamourer, ObjectKind.Player));
        }

        private static CharacterSyncSnapshot Snapshot(CharacterSyncAlgebra algebra, InboundDesiredState state)
        {
            return algebra.ApplyPatch(CharacterSyncAlgebra.Empty, state.Authority).Snapshot;
        }

        private static CharacterSyncPatch Patch(CharacterSyncAlgebra algebra,
            params (PairChangeType Type, string Value)[] fields)
        {
            return algebra.ImportVisualPatch(new PairVisualDeltaDto([
                .. fields.Select(static field => new PairVisualDeltaEntryDto(ObjectKind.Player, field.Type, field.Value))
            ]));
        }

        private static ServiceProvider BuildMetadataComposition()
        {
            var services = new ServiceCollection();
            services.AddTestSyncIntegrations();
            return services.BuildServiceProvider(true);
        }
    }
}