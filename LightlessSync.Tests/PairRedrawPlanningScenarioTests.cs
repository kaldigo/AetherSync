using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using Microsoft.Extensions.DependencyInjection;

namespace LightlessSync.Tests
{
    public sealed class PairRedrawPlanningScenarioTests
    {
        [Theory]
        [InlineData("chara/equipment/e0001/texture/v0001_c0101e0001_top_d.tex", (int)PairRedrawDecision.DeferredSoftReapply)]
        [InlineData("chara/human/c0101/obj/hair/h0001/model/c0101h0001_hir.mdl", (int)PairRedrawDecision.HardRedraw)]
        [InlineData("chara/action/monster/battle.pap", (int)PairRedrawDecision.SoftReapply)]
        public void Player_mod_redraw_is_derived_from_the_acknowledged_to_desired_file_change(string gamePath,
            int expectedDecision)
        {
            using var runtime = CreateRuntime();
            var engine = runtime.GetRequiredService<CharacterSyncAlgebra>();
            var acknowledged = engine.ImportFull(new CharacterData());
            var desired = engine.ImportFull(new CharacterData
            {
                FileReplacements =
                    new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Player] = [Replacement('a', gamePath)]
                    }
            });
            var changes = new PairApplyChangeSet(new Dictionary<ObjectKind, PairChangeType>
            {
                [ObjectKind.Player] = PairChangeType.ModdedPaths
            });

            var redraw = Assert.Single(PairRedrawPlan.Create(acknowledged, desired, changes).Entries);

            Assert.Equal(ObjectKind.Player, redraw.ObjectKind);
            Assert.Equal(PairChangeType.ModdedPaths, redraw.Changes);
            Assert.Equal((PairRedrawDecision)expectedDecision, redraw.Decision);
        }

        [Fact]
        public void Player_manipulation_always_plans_a_hard_redraw()
        {
            using var runtime = CreateRuntime();
            var engine = runtime.GetRequiredService<CharacterSyncAlgebra>();
            var snapshot = engine.ImportFull(new CharacterData());
            var changes = new PairApplyChangeSet(new Dictionary<ObjectKind, PairChangeType>
            {
                [ObjectKind.Player] = PairChangeType.Manipulation
            });

            var redraw = Assert.Single(PairRedrawPlan.Create(snapshot, snapshot, changes).Entries);

            Assert.Equal(ObjectKind.Player, redraw.ObjectKind);
            Assert.Equal(PairRedrawDecision.HardRedraw, redraw.Decision);
        }

        [Fact]
        public void Back_to_back_file_deltas_recompute_redraw_from_each_acknowledged_transition()
        {
            using var runtime = CreateRuntime();
            var engine = runtime.GetRequiredService<CharacterSyncAlgebra>();
            var changes = new PairApplyChangeSet(new Dictionary<ObjectKind, PairChangeType>
            {
                [ObjectKind.Player] = PairChangeType.ModdedPaths
            });
            var states = new[]
            {
                engine.ImportFull(new CharacterData()), Snapshot(engine, Replacement('a', "chara/player/first.tex")),
                Snapshot(engine, Replacement('b', "chara/player/second.tex")),
                Snapshot(engine, Replacement('c', "chara/player/model.mdl")), engine.ImportFull(new CharacterData())
            };
            var expected = new[]
            {
                PairRedrawDecision.DeferredSoftReapply, PairRedrawDecision.DeferredSoftReapply,
                PairRedrawDecision.HardRedraw, PairRedrawDecision.HardRedraw
            };

            for (var index = 1; index < states.Length; index++)
            {
                var redraw = Assert.Single(PairRedrawPlan.Create(states[index - 1], states[index], changes).Entries);
                Assert.Equal(expected[index - 1], redraw.Decision);
            }
        }

        [Fact]
        public void Planned_redraw_settlement_is_gated_only_for_the_fields_that_caused_it()
        {
            using var runtime = CreateRuntime();
            var engine = runtime.GetRequiredService<CharacterSyncAlgebra>();
            var acknowledged = engine.ImportFull(new CharacterData());
            var desired = engine.ImportFull(new CharacterData
            {
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [Replacement('a', "chara/equipment/e0001/model/top.mdl")]
                },
                HonorificData = "The Tested"
            });
            var changes = new PairApplyChangeSet(new Dictionary<ObjectKind, PairChangeType>
            {
                [ObjectKind.Player] = PairChangeType.ModdedPaths | PairChangeType.Honorific
            });

            var plan = PairRedrawPlan.Create(acknowledged, desired, changes);

            Assert.Equal(PairChangeType.ModdedPaths, plan.GetChangesRequiringRedraw(ObjectKind.Player));
        }

        [Fact]
        public void Texture_optimization_replay_preserves_the_deferred_soft_reapply_decision()
        {
            using var runtime = CreateRuntime();
            var engine = runtime.GetRequiredService<CharacterSyncAlgebra>();
            var snapshot = engine.ImportFull(new CharacterData
            {
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [Replacement('a', "chara/player.tex")]
                }
            });
            var changes = new PairApplyChangeSet(new Dictionary<ObjectKind, PairChangeType>
            {
                [ObjectKind.Player] = PairChangeType.ModdedPaths
            });
            var planned = PairRedrawPlan.Create(snapshot, snapshot, changes);
            var redrawState = new PairPlayerRedrawState();
            redrawState.QueueNextApply(PairPostApplyOptimization.GetReplayRedrawDecision(1, 0));

            redrawState.BeginScope();
            Assert.Equal(PairRedrawDecision.DeferredSoftReapply, redrawState.QueuePending(PairChangeType.ModdedPaths));
            foreach (var redraw in planned.Entries)
            {
                redrawState.QueueModChange(redraw.Decision, redraw.Changes);
            }

            Assert.True(redrawState.TryPrepareCompletion(true, out var decision));
            Assert.Equal(PairRedrawDecision.DeferredSoftReapply, decision);
        }

        [Fact]
        public void Failed_optimization_replay_does_not_consume_its_redraw_intent()
        {
            var redrawState = new PairPlayerRedrawState();
            redrawState.QueueNextApply(PairRedrawDecision.DeferredSoftReapply);
            redrawState.BeginScope();
            Assert.Equal(PairRedrawDecision.DeferredSoftReapply, redrawState.QueuePending(PairChangeType.ModdedPaths));
            Assert.True(redrawState.TryPrepareCompletion(false, out _));

            redrawState.BeginScope();
            Assert.Equal(PairRedrawDecision.DeferredSoftReapply, redrawState.QueuePending(PairChangeType.ModdedPaths));
        }

        private static ServiceProvider CreateRuntime()
        {
            var services = new ServiceCollection();
            services.AddTestSyncIntegrations();
            return services.BuildServiceProvider(true);
        }

        private static FileReplacementData Replacement(char value, string gamePath)
        {
            return new FileReplacementData { Hash = new string(char.ToUpperInvariant(value), 64), GamePaths = [gamePath] };
        }

        private static CharacterSyncSnapshot Snapshot(CharacterSyncAlgebra algebra, FileReplacementData replacement)
        {
            return algebra.ImportFull(new CharacterData
            {
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [replacement]
                }
            });
        }
    }
}