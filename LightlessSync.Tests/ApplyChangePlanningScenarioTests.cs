using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using Microsoft.Extensions.DependencyInjection;

namespace LightlessSync.Tests
{
    public sealed class ApplyChangePlanningScenarioTests
    {
        [Fact]
        public void A_full_snapshot_plans_player_fields_but_not_owned_object_visuals()
        {
            using var runtime = CreateRuntime();
            var current = new CharacterData
            {
                GlamourerData = new Dictionary<ObjectKind, string> { [ObjectKind.Player] = "glam-old" },
                CustomizePlusData = new Dictionary<ObjectKind, string> { [ObjectKind.Pet] = "scale-old" },
                HeelsData = "heels-old",
                FileReplacements =
                    new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Player] = [Replacement('a', "chara/a.tex")]
                    }
            };
            var target = new CharacterData
            {
                CustomizePlusData = new Dictionary<ObjectKind, string> { [ObjectKind.Pet] = "scale-new" }
            };
            var resolver = CreateResolver(runtime);

            var result = Resolve(runtime, resolver, current, target, false);

            Assert.Equal(PairChangeType.Glamourer | PairChangeType.Heels | PairChangeType.ModdedPaths,
                result.Get(ObjectKind.Player));
            Assert.Equal(PairChangeType.None, result.Get(ObjectKind.Pet));
            Assert.True(result.RequiresModdedPathUpdate);
        }

        [Fact]
        public void Forced_replay_includes_structural_state_and_its_manipulation_clear()
        {
            using var runtime = CreateRuntime();
            var state = new CharacterData
            {
                ManipulationData = string.Empty,
                FileReplacements =
                    new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Player] = [Replacement('a', "chara/a.tex")]
                    }
            };
            var resolver = CreateResolver(runtime);

            var result = Resolve(runtime, resolver, state, state, true,
                selectedTypes: PairChangeType.ModdedPaths | PairChangeType.Manipulation);

            Assert.Equal(PairChangeType.ModdedPaths | PairChangeType.Manipulation, result.Get(ObjectKind.Player));
            Assert.True(result.RequiresModdedPathUpdate);
        }

        [Fact]
        public void Forced_replay_includes_authoritative_empty_clears()
        {
            using var runtime = CreateRuntime();
            var resolver = CreateResolver(runtime);

            var result = Resolve(runtime, resolver, new CharacterData(), new CharacterData(), true,
                selectedTypes: PairChangeType.ModdedPaths | PairChangeType.Glamourer | PairChangeType.Honorific);

            Assert.True(result.Get(ObjectKind.Player).Has(PairChangeType.ModdedPaths));
            Assert.True(result.Get(ObjectKind.Player).Has(PairChangeType.Glamourer));
            Assert.True(result.Get(ObjectKind.Player).Has(PairChangeType.Honorific));
        }

        [Fact]
        public void Unknown_mod_state_plans_authoritative_clears_for_the_shared_collection()
        {
            using var runtime = CreateRuntime();
            var resolver = CreateResolver(runtime);

            var result = Resolve(runtime, resolver, new CharacterData(), new CharacterData(), false,
                AllTypes(runtime) & ~PairChangeType.ModdedPaths, PairChangeType.ModdedPaths);

            Assert.Equal(PairChangeType.ModdedPaths, result.Get(ObjectKind.Pet));
            Assert.Equal(PairChangeType.ModdedPaths, result.Get(ObjectKind.Player));
        }

        [Fact]
        public void Identical_full_snapshot_plans_no_work_for_any_schema_field()
        {
            using var runtime = CreateRuntime();
            var engine = runtime.GetRequiredService<CharacterSyncAlgebra>();
            var builder = new CharacterSyncBuilder();
            foreach (var binding in engine.Bindings)
            {
                foreach (var objectKind in binding.ObjectKinds)
                {
                    if (!binding.IsFile)
                    {
                        binding.SetEncoded(builder, objectKind,
                            PulsarScenarioFixture.EncodeFieldValue(binding.Type, $"{binding.Type}:{objectKind}"));
                        continue;
                    }

                    builder.SetFiles(binding.Type, objectKind, [Replacement('a', $"chara/{binding.Type}/{objectKind}.tex")]);
                }
            }

            var identical = engine.ExportFull(builder.Build());
            var resolver = CreateResolver(runtime);

            var result = Resolve(runtime, resolver, identical, identical, false);

            Assert.False(result.HasChanges);
            Assert.False(result.RequiresModdedPathUpdate);
        }

        [Fact]
        public void Partial_authority_plans_an_explicit_clear_without_touching_unknown_fields()
        {
            using var runtime = CreateRuntime();
            var resolver = CreateResolver(runtime);

            var result = Resolve(runtime, resolver, new CharacterData(), new CharacterData(), false, PairChangeType.None,
                PairChangeType.Honorific);

            var change = Assert.Single(result);
            Assert.Equal(ObjectKind.Player, change.Key);
            Assert.Equal(PairChangeType.Honorific, change.Value);
        }

        [Fact]
        public void Forced_reapply_cannot_expand_partial_authority()
        {
            using var runtime = CreateRuntime();
            var resolver = CreateResolver(runtime);
            var desired = new CharacterData
            {
                PulsarData = new PulsarData { CurrentHash = new string('A', 64), Cursor = "song" },
                ManipulationData = "sender-unknown-penumbra-state"
            };

            var result = Resolve(runtime, resolver, new CharacterData(), desired, true, PairChangeType.None,
                PairChangeType.Pulsar);

            var change = Assert.Single(result);
            Assert.Equal(ObjectKind.Player, change.Key);
            Assert.Equal(PairChangeType.Pulsar, change.Value);
        }

        private static ServiceProvider CreateRuntime()
        {
            var services = new ServiceCollection();
            services.AddTestSyncIntegrations();
            return services.BuildServiceProvider(true);
        }

        private static PairApplyChangeSetResolver CreateResolver(IServiceProvider runtime)
        {
            return new PairApplyChangeSetResolver(runtime.GetRequiredService<CharacterSyncAlgebra>());
        }

        private static PairApplyChangeSet Resolve(IServiceProvider runtime, PairApplyChangeSetResolver resolver,
            CharacterData acknowledged, CharacterData desired, bool forceReplay, PairChangeType? acknowledgedTypes = null,
            PairChangeType? selectedTypes = null)
        {
            var engine = runtime.GetRequiredService<CharacterSyncAlgebra>();
            var allTypes = AllTypes(runtime);
            var knownTypes = acknowledgedTypes ?? allTypes;
            var acknowledgedFields = engine.EnumerateBindings(knownTypes)
                .SelectMany(static field => field.ObjectKinds.Select(objectKind =>
                    new CharacterFieldKey(field.Type, objectKind)));
            var acknowledgedPatch = engine.CreatePatch(engine.ImportFull(acknowledged), acknowledgedFields);
            return resolver.Resolve(acknowledgedPatch, engine.ImportFull(desired), selectedTypes ?? allTypes, forceReplay);
        }

        private static PairChangeType AllTypes(IServiceProvider runtime)
        {
            return runtime.GetRequiredService<CharacterSyncAlgebra>()
                .Bindings.Aggregate(PairChangeType.None, static (types, field) => types | field.Type);
        }

        private static FileReplacementData Replacement(char value, params string[] gamePaths)
        {
            return new FileReplacementData { Hash = new string(char.ToUpperInvariant(value), 64), GamePaths = gamePaths };
        }
    }
}