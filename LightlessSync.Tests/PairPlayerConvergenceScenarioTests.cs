using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using Microsoft.Extensions.DependencyInjection;

namespace LightlessSync.Tests
{
    public sealed class PairPlayerConvergenceScenarioTests
    {
        [Fact]
        public void Post_zone_runtime_block_has_a_retry_deadline_without_another_wake()
        {
            var observedAt = new DateTimeOffset(2026, 8, 17, 10, 39, 44, TimeSpan.Zero);

            Assert.Null(PlayerReconciliationSchedule.RetryAtForRuntimeBlock(TimeSpan.Zero, observedAt));
            Assert.Equal(observedAt + TimeSpan.FromSeconds(2.5),
                PlayerReconciliationSchedule.RetryAtForRuntimeBlock(TimeSpan.FromSeconds(2.5), observedAt));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Zoning_without_a_wake_keeps_rechecking_until_the_live_block_clears(bool hasPostZoneCooldown)
        {
            var now = new DateTimeOffset(2026, 9, 7, 6, 59, 40, TimeSpan.Zero);

            // Advance only by scheduled deadlines: no zone-end or incoming-data signal arrives.
            for (var recheck = 0; recheck < 4; recheck++)
            {
                var retryAt = Assert.IsType<DateTimeOffset>(
                    PlayerReconciliationSchedule.RetryAtForRuntimeBlock(null, now));
                Assert.InRange(retryAt - now, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(1));
                now = retryAt;
            }

            if (hasPostZoneCooldown)
            {
                var cooldown = TimeSpan.FromSeconds(2.5);
                var retryAt = Assert.IsType<DateTimeOffset>(
                    PlayerReconciliationSchedule.RetryAtForRuntimeBlock(cooldown, now));
                Assert.Equal(now + cooldown, retryAt);
                now = retryAt;
            }

            Assert.Null(PlayerReconciliationSchedule.RetryAtForRuntimeBlock(TimeSpan.Zero, now));
        }

        [Fact]
        public void Invalidating_deferred_fields_makes_the_same_desired_values_retryable()
        {
            using var services = new ServiceCollection().AddTestSyncIntegrations().BuildServiceProvider();
            var engine = services.GetRequiredService<CharacterSyncAlgebra>();
            var state = new PairPlayerApplyState(engine);
            var desired = engine.ImportFull(new CharacterData { HonorificData = "title", HeelsData = "heels" });
            state.Defer(PairChangeType.Honorific, desired);
            state.Defer(PairChangeType.Heels, desired);

            Assert.False(state.ShouldAttempt(PairChangeType.Honorific, desired, false));
            Assert.False(state.ShouldAttempt(PairChangeType.Heels, desired, false));

            Assert.Equal(PairChangeType.Honorific | PairChangeType.Heels,
                state.Invalidate(PairChangeType.Honorific | PairChangeType.Heels));
            Assert.True(state.ShouldAttempt(PairChangeType.Honorific, desired, false));
            Assert.True(state.ShouldAttempt(PairChangeType.Heels, desired, false));
        }

        [Fact]
        public void Deferred_value_waits_for_a_change_plugin_wake_or_forced_replay()
        {
            using var services = new ServiceCollection().AddTestSyncIntegrations().BuildServiceProvider();
            var engine = services.GetRequiredService<CharacterSyncAlgebra>();
            var state = new PairPlayerApplyState(engine);
            var first = engine.ImportFull(new CharacterData
            {
                GlamourerData = new Dictionary<ObjectKind, string> { [ObjectKind.Player] = "glamour:a" }
            });
            var second = engine.ImportFull(new CharacterData
            {
                GlamourerData = new Dictionary<ObjectKind, string> { [ObjectKind.Player] = "glamour:b" }
            });
            var equivalentFirst = engine.ImportFull(engine.ExportFull(first));
            state.Defer(PairChangeType.Glamourer, first);

            Assert.False(state.ShouldAttempt(PairChangeType.Glamourer, first, false));
            Assert.False(state.ShouldAttempt(PairChangeType.Glamourer, equivalentFirst, false));
            Assert.True(state.ShouldAttempt(PairChangeType.Glamourer, second, false));
            Assert.True(state.ShouldAttempt(PairChangeType.Glamourer, first, true));
        }

        [Fact]
        public void Deferred_file_state_ignores_unrelated_changes_and_retries_for_a_file_change()
        {
            using var services = new ServiceCollection().AddTestSyncIntegrations().BuildServiceProvider();
            var engine = services.GetRequiredService<CharacterSyncAlgebra>();
            var state = new PairPlayerApplyState(engine);
            var first = engine.ImportFull(new CharacterData
            {
                HonorificData = "title:a",
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [Replacement('a', "chara/player.tex")],
                    [ObjectKind.Pet] = [Replacement('p', "chara/pet.tex")]
                }
            });
            var titleChanged = engine.ImportFull(new CharacterData
            {
                HonorificData = "title:b",
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [Replacement('a', "chara/player.tex")],
                    [ObjectKind.Pet] = [Replacement('p', "chara/pet.tex")]
                }
            });
            var fileChanged = engine.ImportFull(new CharacterData
            {
                HonorificData = "title:b",
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [Replacement('a', "chara/player.tex")],
                    [ObjectKind.Pet] = [Replacement('q', "chara/pet.tex")]
                }
            });
            state.Defer(PairChangeType.ModdedPaths, first);

            Assert.False(state.ShouldAttempt(PairChangeType.ModdedPaths, titleChanged, false));
            Assert.True(state.ShouldAttempt(PairChangeType.ModdedPaths, fileChanged, false));
        }

        [Fact]
        public void Back_to_back_partial_successes_advance_only_the_exact_values_that_were_applied()
        {
            using var services = new ServiceCollection().AddTestSyncIntegrations().BuildServiceProvider();
            var engine = services.GetRequiredService<CharacterSyncAlgebra>();
            var applied = new PairPlayerApplyState(engine);
            var firstDesired = engine.ImportFull(new CharacterData
            {
                GlamourerData = new Dictionary<ObjectKind, string> { [ObjectKind.Player] = "glamour-a" },
                HonorificData = "title-a"
            });
            applied.ApplySuccessfulFields(firstDesired, PairChangeType.Glamourer);

            var secondDesired = engine.ImportFull(new CharacterData
            {
                GlamourerData = new Dictionary<ObjectKind, string> { [ObjectKind.Player] = "glamour-b" },
                HonorificData = "title-b"
            });
            applied.ApplySuccessfulFields(secondDesired, PairChangeType.Honorific);

            var afterIndependentSuccesses = engine.ExportFull(applied.CaptureAcknowledged().Snapshot);
            Assert.Equal("glamour-a", afterIndependentSuccesses.GlamourerData[ObjectKind.Player]);
            Assert.Equal("title-b", afterIndependentSuccesses.HonorificData);
            Assert.False(applied.IsFieldCurrent(secondDesired, PairChangeType.Glamourer));
            Assert.True(applied.IsFieldCurrent(secondDesired, PairChangeType.Honorific));

            var clearDesired = engine.ImportFull(new CharacterData { HonorificData = "title-c" });
            applied.ApplySuccessfulFields(clearDesired, PairChangeType.Glamourer);

            var afterClear = engine.ExportFull(applied.CaptureAcknowledged().Snapshot);
            Assert.False(afterClear.GlamourerData.ContainsKey(ObjectKind.Player));
            Assert.Equal("title-b", afterClear.HonorificData);
            Assert.True(applied.IsFieldCurrent(clearDesired, PairChangeType.Glamourer));
            Assert.False(applied.IsFieldCurrent(clearDesired, PairChangeType.Honorific));
        }

        [Fact]
        public void Back_to_back_shared_penumbra_successes_replace_every_object_kind_as_one_acknowledged_field()
        {
            using var services = new ServiceCollection().AddTestSyncIntegrations().BuildServiceProvider();
            var engine = services.GetRequiredService<CharacterSyncAlgebra>();
            var applied = new PairPlayerApplyState(engine);
            var desired = engine.ImportFull(new CharacterData
            {
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [Replacement('a', "chara/player.tex")],
                    [ObjectKind.Pet] = [Replacement('b', "chara/pet.tex")],
                    [ObjectKind.Companion] = [Replacement('c', "chara/companion.tex")]
                }
            });

            applied.ApplySuccessfulFields(desired, PairChangeType.ModdedPaths);

            var replacement = engine.ImportFull(new CharacterData
            {
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [Replacement('d', "chara/player.tex")],
                    [ObjectKind.Companion] = [Replacement('c', "chara/companion.tex")],
                    [ObjectKind.FashionAccessory] = [Replacement('e', "chara/accessory.tex")]
                }
            });
            applied.ApplySuccessfulFields(replacement, PairChangeType.ModdedPaths);

            var acknowledged = engine.ExportFull(applied.CaptureAcknowledged().Snapshot);
            Assert.Equal(new string('D', 64), Assert.Single(acknowledged.FileReplacements[ObjectKind.Player]).Hash);
            Assert.False(acknowledged.FileReplacements.ContainsKey(ObjectKind.Pet));
            Assert.Equal(new string('C', 64), Assert.Single(acknowledged.FileReplacements[ObjectKind.Companion]).Hash);
            Assert.Equal(new string('E', 64),
                Assert.Single(acknowledged.FileReplacements[ObjectKind.FashionAccessory]).Hash);
            Assert.True(applied.IsFieldCurrent(replacement, PairChangeType.ModdedPaths));
            Assert.False(applied.IsFieldCurrent(desired, PairChangeType.ModdedPaths));
        }

        [Fact]
        public void Acknowledged_empty_field_is_current_until_explicitly_invalidated()
        {
            using var services = new ServiceCollection().AddTestSyncIntegrations().BuildServiceProvider();
            var engine = services.GetRequiredService<CharacterSyncAlgebra>();
            var applied = new PairPlayerApplyState(engine);
            var resolver = new PairApplyChangeSetResolver(engine);
            var desired = CharacterSyncAlgebra.Empty;

            applied.ApplySuccessfulFields(desired, PairChangeType.Honorific);
            var acknowledged = applied.CaptureAcknowledged();

            Assert.True(acknowledged.Patch.TryGetString(PairChangeType.Honorific, ObjectKind.Player, out var title));
            Assert.Equal(string.Empty, title);
            Assert.False(resolver.Resolve(acknowledged.Patch, desired, PairChangeType.Honorific, false).HasChanges);

            applied.Invalidate(PairChangeType.Honorific);
            acknowledged = applied.CaptureAcknowledged();
            Assert.True(resolver.Resolve(acknowledged.Patch, desired, PairChangeType.Honorific, false).HasChanges);
        }

        [Fact]
        public void Optimization_replay_fence_tracks_mod_state_not_unrelated_character_fields()
        {
            using var services = new ServiceCollection().AddTestSyncIntegrations().BuildServiceProvider();
            var engine = services.GetRequiredService<CharacterSyncAlgebra>();
            var state = new PairPlayerApplyState(engine);
            var optimizedState = engine.ImportFull(new CharacterData
            {
                HonorificData = "title:a",
                FileReplacements =
                    new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Player] = [Replacement('a', "chara/player.tex")]
                    }
            });
            state.ApplySuccessfulFields(optimizedState, PairChangeType.ModdedPaths | PairChangeType.Honorific);

            var titleChanged = engine.ImportFull(new CharacterData
            {
                HonorificData = "title:b",
                FileReplacements =
                    new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Player] = [Replacement('a', "chara/player.tex")]
                    }
            });
            state.ApplySuccessfulFields(titleChanged, PairChangeType.Honorific);

            Assert.True(state.IsFieldCurrent(optimizedState, PairChangeType.ModdedPaths));
            Assert.False(state.IsFieldCurrent(optimizedState, PairChangeType.Honorific));

            var modsChanged = engine.ImportFull(new CharacterData
            {
                HonorificData = "title:b",
                FileReplacements =
                    new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Player] = [Replacement('b', "chara/player.tex")]
                    }
            });
            state.ApplySuccessfulFields(modsChanged, PairChangeType.ModdedPaths);

            Assert.False(state.IsFieldCurrent(optimizedState, PairChangeType.ModdedPaths));
        }

        [Fact]
        public void Optimization_completion_forces_only_the_shared_modded_path_field()
        {
            using var services = new ServiceCollection().AddTestSyncIntegrations().BuildServiceProvider();
            var engine = services.GetRequiredService<CharacterSyncAlgebra>();
            var state = new PairPlayerApplyState(engine);
            var resolver = new PairApplyChangeSetResolver(engine);
            var desired = engine.ImportFull(new CharacterData
            {
                HonorificData = "title",
                ManipulationData = "manipulation",
                FileReplacements =
                    new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Player] = [Replacement('a', "chara/player.tex")]
                    }
            });
            state.ApplySuccessfulFields(desired,
                PairChangeType.ModdedPaths | PairChangeType.Manipulation | PairChangeType.Honorific);

            state.Invalidate(PairChangeType.ModdedPaths);
            var acknowledged = state.CaptureAcknowledged();
            var replay = resolver.Resolve(acknowledged.Patch, desired, PairChangeType.ModdedPaths, true);

            Assert.Equal(PairChangeType.ModdedPaths, replay.Get(ObjectKind.Player));
            Assert.DoesNotContain(replay, entry => entry.Value.Has(PairChangeType.Manipulation | PairChangeType.Honorific));
        }

        [Fact]
        public void Invalidating_structural_fields_replans_shared_player_and_owned_object_state()
        {
            using var services = new ServiceCollection().AddTestSyncIntegrations().BuildServiceProvider();
            var engine = services.GetRequiredService<CharacterSyncAlgebra>();
            var state = new PairPlayerApplyState(engine);
            var resolver = new PairApplyChangeSetResolver(engine);
            var desired = engine.ImportFull(new CharacterData
            {
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [Replacement('a', "chara/player/model.mdl")],
                    [ObjectKind.Pet] = [Replacement('b', "chara/pet/model.mdl")]
                },
                ManipulationData = "manipulation"
            });
            var structuralTypes = PairChangeType.ModdedPaths | PairChangeType.Manipulation;
            state.ApplySuccessfulFields(desired, structuralTypes);
            var acknowledged = state.CaptureAcknowledged();

            Assert.False(resolver.Resolve(acknowledged.Patch, desired, structuralTypes, false).HasChanges);

            state.Invalidate(structuralTypes);
            acknowledged = state.CaptureAcknowledged();
            var replay = resolver.Resolve(acknowledged.Patch, desired, structuralTypes, false);
            var redraw = PairRedrawPlan.Create(acknowledged.Snapshot, desired, replay);

            Assert.Equal(structuralTypes, replay.Get(ObjectKind.Player));
            Assert.Equal(PairChangeType.ModdedPaths, replay.Get(ObjectKind.Pet));
            Assert.Contains(redraw.Entries, entry => entry.ObjectKind == ObjectKind.Pet);
        }

        private static FileReplacementData Replacement(char hash, params string[] gamePaths)
        {
            return new FileReplacementData { Hash = new string(char.ToUpperInvariant(hash), 64), GamePaths = gamePaths };
        }
    }
}
