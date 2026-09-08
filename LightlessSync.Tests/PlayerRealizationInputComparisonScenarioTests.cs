using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using Microsoft.Extensions.DependencyInjection;

namespace LightlessSync.Tests
{
    public sealed class PlayerRealizationInputComparisonScenarioTests
    {
        [Fact]
        public void Only_requested_player_fields_can_supersede_a_realization()
        {
            using var runtime = CreateRuntime();
            var engine = runtime.GetRequiredService<CharacterSyncAlgebra>();
            var original = engine.ImportFull(new CharacterData { HonorificData = "title-a", HeelsData = "heels-a" });
            var changed = engine.ImportFull(new CharacterData { HonorificData = "title-b", HeelsData = "heels-a" });

            Assert.True(engine.HasPlayerRealizationDifference(original, changed, PairChangeType.Honorific));
            Assert.False(engine.HasPlayerRealizationDifference(original, changed, PairChangeType.Heels));
        }

        [Fact]
        public void Owned_object_mod_changes_supersede_the_shared_player_collection()
        {
            using var runtime = CreateRuntime();
            var engine = runtime.GetRequiredService<CharacterSyncAlgebra>();
            var original = engine.ImportFull(new CharacterData
            {
                FileReplacements =
                    new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Pet] = [Replacement('a', "chara/pet.tex")]
                    }
            });
            var changed = engine.ImportFull(new CharacterData
            {
                FileReplacements =
                    new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Pet] = [Replacement('b', "chara/pet.tex")]
                    }
            });

            Assert.True(engine.HasPlayerRealizationDifference(original, changed, PairChangeType.ModdedPaths));
            Assert.False(engine.HasPlayerRealizationDifference(original, changed, PairChangeType.Honorific));
        }

        [Fact]
        public void Owned_object_customization_does_not_supersede_the_player_attempt()
        {
            using var runtime = CreateRuntime();
            var engine = runtime.GetRequiredService<CharacterSyncAlgebra>();
            var original = engine.ImportFull(new CharacterData
            {
                CustomizePlusData =
                    new Dictionary<ObjectKind, string> { [ObjectKind.Player] = "player", [ObjectKind.Pet] = "pet-a" }
            });
            var changed = engine.ImportFull(new CharacterData
            {
                CustomizePlusData =
                    new Dictionary<ObjectKind, string> { [ObjectKind.Player] = "player", [ObjectKind.Pet] = "pet-b" }
            });

            Assert.False(engine.HasPlayerRealizationDifference(original, changed, PairChangeType.CustomizePlus));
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
    }
}