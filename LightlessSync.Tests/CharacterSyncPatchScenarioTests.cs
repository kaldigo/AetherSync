using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Integrations;
using Microsoft.Extensions.DependencyInjection;

namespace LightlessSync.Tests
{
    public sealed class CharacterSyncPatchScenarioTests
    {
        [Fact]
        public void Explicit_empty_fields_clear_only_the_values_present_in_the_delta()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var baseline = new CharacterData
            {
                GlamourerData =
                    new Dictionary<ObjectKind, string>
                    {
                        [ObjectKind.Player] = "player-glamour", [ObjectKind.Pet] = "pet-glamour"
                    },
                CustomizePlusData = new Dictionary<ObjectKind, string> { [ObjectKind.Pet] = "pet-customization" },
                HeelsData = "heels",
                PetNamesData = "pet names",
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [Replacement('a', "chara/player.tex")],
                    [ObjectKind.Pet] = [Replacement('b', "chara/pet.tex")]
                }
            };
            var patch = engine.ImportPatch(new PairVisualDeltaDto([
                    new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.Glamourer, string.Empty),
                    new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.Heels, string.Empty)
                ]),
                new PairModDeltaDto
                {
                    FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>> { [ObjectKind.Player] = [] }
                });

            Assert.True(patch.TryGetString(PairChangeType.Glamourer, ObjectKind.Player, out var glamourer));
            Assert.Equal(string.Empty, glamourer);

            var result = engine.ExportFull(engine.ApplyPatch(engine.ImportFull(baseline), patch).Snapshot);
            Assert.False(result.GlamourerData.ContainsKey(ObjectKind.Player));
            Assert.Equal("pet-glamour", result.GlamourerData[ObjectKind.Pet]);
            Assert.Equal("pet-customization", result.CustomizePlusData[ObjectKind.Pet]);
            Assert.Equal(string.Empty, result.HeelsData);
            Assert.Equal("pet names", result.PetNamesData);
            Assert.False(result.FileReplacements.ContainsKey(ObjectKind.Player));
            Assert.Equal(Hash('b'), Assert.Single(result.FileReplacements[ObjectKind.Pet]).Hash);
        }

        [Fact]
        public void Removing_a_filtered_object_removes_every_delta_lane_for_only_that_object()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var patch = engine.ImportPatch(new PairVisualDeltaDto([
                    new PairVisualDeltaEntryDto(ObjectKind.Pet, PairChangeType.Glamourer, "pet-glamour"),
                    new PairVisualDeltaEntryDto(ObjectKind.Pet, PairChangeType.CustomizePlus, "pet-customization"),
                    new PairVisualDeltaEntryDto(ObjectKind.Companion, PairChangeType.Glamourer, "companion-glamour"),
                    new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.PetNames, "pet names")
                ]),
                new PairModDeltaDto
                {
                    FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Pet] = [Replacement('p', "chara/pet.tex")],
                        [ObjectKind.Companion] = [Replacement('c', "chara/companion.tex")]
                    }
                });
            var filtered = CharacterSyncAlgebra.RemovePatchObjectKinds(patch, [ObjectKind.Pet]);

            Assert.DoesNotContain(filtered.EnumerateFields(), static field => field.ObjectKind == ObjectKind.Pet);
            Assert.True(filtered.TryGetString(PairChangeType.Glamourer, ObjectKind.Companion, out _));
            Assert.True(filtered.TryGetString(PairChangeType.PetNames, ObjectKind.Player, out var petNames));
            Assert.Equal("pet names", petNames);
            Assert.True(engine.ExportFull(engine.ApplyPatch(CharacterSyncAlgebra.Empty, filtered).Snapshot)
                .FileReplacements.ContainsKey(ObjectKind.Companion));
        }

        [Fact]
        public void Importing_a_patch_does_not_retain_mutable_wire_collections()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var visualEntries = new List<PairVisualDeltaEntryDto>
            {
                new(ObjectKind.Player, PairChangeType.Glamourer, "canonical-glamour")
            };
            var replacement = Replacement('a', "CHARA/PLAYER.TEX");
            var modEntries = new Dictionary<ObjectKind, List<FileReplacementData>> { [ObjectKind.Player] = [replacement] };

            var patch = engine.ImportPatch(new PairVisualDeltaDto(visualEntries),
                new PairModDeltaDto { FileReplacements = modEntries });

            visualEntries.Clear();
            replacement.Hash = Hash('b');
            replacement.GamePaths[0] = "chara/mutated.tex";
            modEntries.Clear();

            Assert.True(patch.TryGetString(PairChangeType.Glamourer, ObjectKind.Player, out var glamourer));
            Assert.Equal("canonical-glamour", glamourer);
            var retained = Assert.Single(engine.ExportFull(engine.ApplyPatch(CharacterSyncAlgebra.Empty, patch).Snapshot)
                .FileReplacements[ObjectKind.Player]);
            Assert.Equal(Hash('a'), retained.Hash);
            Assert.Equal("chara/player.tex", Assert.Single(retained.GamePaths));
        }

        [Fact]
        public void Partial_patch_cannot_be_materialized_as_a_complete_snapshot()
        {
            using var provider = BuildMetadataComposition();
            var algebra = provider.GetRequiredService<CharacterSyncAlgebra>();
            var patch = algebra.ImportVisualPatch(new PairVisualDeltaDto([
                new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.PetNames, "partial")
            ]));

            Assert.False(algebra.IsComplete(patch));
            var exception = Assert.Throws<ArgumentException>(() => algebra.MaterializeComplete(patch));
            Assert.Equal("patch", exception.ParamName);
        }

        [Fact]
        public void Complete_patch_materializes_without_changing_snapshot_semantics()
        {
            using var provider = BuildMetadataComposition();
            var algebra = provider.GetRequiredService<CharacterSyncAlgebra>();
            var expected = algebra.ImportFull(new CharacterData
            {
                PetNamesData = "complete",
                GlamourerData = new Dictionary<ObjectKind, string> { [ObjectKind.Player] = "glamour" },
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [Replacement('c', "chara/player.tex")]
                }
            });
            var authority = algebra.CreatePatch(expected, algebra.Fields);

            Assert.True(algebra.IsComplete(authority));
            var materialized = algebra.MaterializeComplete(authority);
            Assert.Empty(algebra.GetChangedFields(expected, materialized));
        }

        private static ServiceProvider BuildMetadataComposition()
        {
            var services = new ServiceCollection();
            services.AddTestSyncIntegrations();
            return services.BuildServiceProvider(true);
        }

        private static FileReplacementData Replacement(char value, params string[] gamePaths)
        {
            return new FileReplacementData { Hash = Hash(value), GamePaths = gamePaths };
        }

        private static string Hash(char value)
        {
            return new string(char.ToUpperInvariant(value), 64);
        }
    }
}