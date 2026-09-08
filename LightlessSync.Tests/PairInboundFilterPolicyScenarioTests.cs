using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

namespace LightlessSync.Tests
{
    public sealed class PairInboundFilterPolicyScenarioTests
    {
        public static TheoryData<UserPermissions, UserPermissions, GlobalModFilter, bool> SoundPolicyCases =>
            new()
            {
                { UserPermissions.NoneSet, UserPermissions.NoneSet, GlobalModFilter.None, true },
                { UserPermissions.DisableSounds, UserPermissions.NoneSet, GlobalModFilter.None, false },
                { UserPermissions.NoneSet, UserPermissions.DisableSounds, GlobalModFilter.None, false },
                { UserPermissions.NoneSet, UserPermissions.NoneSet, GlobalModFilter.Sound, false }
            };

        [Theory]
        [MemberData(nameof(SoundPolicyCases))]
        public void Integration_policy_projects_selected_state_to_the_effective_sound_decision(
            UserPermissions ownPermissions, UserPermissions otherPermissions, GlobalModFilter globalFilters,
            bool expectedEnabled)
        {
            using var config = CreateConfig();
            config.Current.GlobalModFilter = globalFilters;
            using var provider = CreateProductionServices();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var policy = new PairInboundFilterPolicy(config, null!);
            var patch = engine.ImportVisualPatch(new PairVisualDeltaDto([
                new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.Pulsar,
                    PulsarIntegration.Encode(CreatePulsarData()))
            ]));

            patch = policy.Project(patch, ownPermissions | otherPermissions, 0);

            Assert.True(patch.TryGetString(PairChangeType.Pulsar, ObjectKind.Player, out var deltaValue));
            Assert.Equal(expectedEnabled ? PulsarIntegration.Encode(CreatePulsarData()) : string.Empty, deltaValue);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Filtering_is_idempotent(bool fileFiltersComeFromPairPermissions)
        {
            using var config = new LightlessConfigService(
                Path.Combine(Path.GetTempPath(), $"lightless-filter-policy-{Guid.NewGuid():N}"));
            const GlobalModFilter objectFilters = GlobalModFilter.Pets |
                                                  GlobalModFilter.FashionAccessories |
                                                  GlobalModFilter.Mounts |
                                                  GlobalModFilter.Minions;
            const GlobalModFilter fileFilters = GlobalModFilter.Sound | GlobalModFilter.Animations | GlobalModFilter.Vfx;
            const UserPermissions permissionFilters = UserPermissions.DisableSounds |
                                                      UserPermissions.DisableAnimations |
                                                      UserPermissions.DisableVFX;
            config.Current.GlobalModFilter =
                objectFilters | (fileFiltersComeFromPairPermissions ? GlobalModFilter.None : fileFilters);
            var permissions = fileFiltersComeFromPairPermissions ? permissionFilters : UserPermissions.NoneSet;
            using var provider = CreateProductionServices();

            // Filtering both mounts and minions does not require inspecting the actor,
            // so this test does not need ActorObjectService.
            var policy = new PairInboundFilterPolicy(config, null!);
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var patch = CreateInboundPatch(CreateInboundCharacter(), engine);

            patch = policy.Project(patch, permissions, 0);
            var afterFirstPass = Reconstruct(patch, engine);
            patch = policy.Project(patch, permissions, 0);
            var afterSecondPass = Reconstruct(patch, engine);

            Assert.True(afterFirstPass.SemanticallyEquals(afterSecondPass));

            var filtered = afterSecondPass.Export();
            Assert.Equal([ObjectKind.Player], filtered.GlamourerData.Keys);
            Assert.Equal([ObjectKind.Player], filtered.CustomizePlusData.Keys);
            Assert.Equal([ObjectKind.Player], filtered.FileReplacements.Keys);
            var retainedReplacement = Assert.Single(filtered.FileReplacements[ObjectKind.Player]);
            Assert.Equal(Hash('a'), retainedReplacement.Hash);
            Assert.Equal(["chara/player/model.mdl"], retainedReplacement.GamePaths);
            Assert.Equal("heels", filtered.HeelsData);
            Assert.Equal("honorific", filtered.HonorificData);
            Assert.Equal("moodles", filtered.MoodlesData);
            Assert.Equal("pet-names", filtered.PetNamesData);
            Assert.Equal("manipulation", filtered.ManipulationData);
        }

        [Fact]
        public void Filtering_discovers_a_new_object_scoped_field_through_its_binding()
        {
            using var config = CreateConfig();
            config.Current.GlobalModFilter = GlobalModFilter.Pets |
                                             GlobalModFilter.FashionAccessories |
                                             GlobalModFilter.Mounts |
                                             GlobalModFilter.Minions;

            var engine = new CharacterSyncAlgebra([new SyntheticObjectFieldDefinition()]);
            using var provider = CreateProductionServices();
            var policy = new PairInboundFilterPolicy(config, null!);
            var values = Enum.GetValues<ObjectKind>()
                .ToDictionary(static objectKind => objectKind, static objectKind => $"{objectKind}-synthetic");
            var patch = engine.ImportVisualPatch(new PairVisualDeltaDto(values
                .Select(pair => new PairVisualDeltaEntryDto(pair.Key, PairChangeType.PetNames, pair.Value))
                .ToList()));

            patch = policy.Project(patch, UserPermissions.NoneSet, 0);

            var reconstructedDelta = engine.ApplyPatch(CharacterSyncAlgebra.Empty, patch);
            var deltaValues = DecodeSyntheticValues(engine.ExportFull(reconstructedDelta.Snapshot).PetNamesData);

            Assert.Equal([ObjectKind.Player], deltaValues.Keys);
            Assert.Equal(values[ObjectKind.Player], deltaValues[ObjectKind.Player]);
        }

        [Fact]
        public void Tightening_policy_only_removes_more_selected_state()
        {
            using var config = CreateConfig();
            using var provider = CreateProductionServices();
            var policy = new PairInboundFilterPolicy(config, null!);
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var sequentialPatch = CreateInboundPatch(CreateInboundCharacter(), engine);

            const GlobalModFilter weakerPolicy = GlobalModFilter.Pets | GlobalModFilter.Sound;
            const GlobalModFilter stricterPolicy = weakerPolicy |
                                                   GlobalModFilter.FashionAccessories |
                                                   GlobalModFilter.Mounts |
                                                   GlobalModFilter.Minions |
                                                   GlobalModFilter.Animations |
                                                   GlobalModFilter.Vfx;

            config.Current.GlobalModFilter = weakerPolicy;
            sequentialPatch = policy.Project(sequentialPatch, UserPermissions.NoneSet, 0);
            var weaker = Reconstruct(sequentialPatch, engine).Export();

            Assert.DoesNotContain(ObjectKind.Pet, weaker.GlamourerData.Keys);
            Assert.DoesNotContain(ObjectKind.Companion, weaker.GlamourerData.Keys);
            Assert.Contains(ObjectKind.FashionAccessory, weaker.GlamourerData.Keys);
            Assert.Contains(ObjectKind.MinionOrMount, weaker.GlamourerData.Keys);

            config.Current.GlobalModFilter = stricterPolicy;
            sequentialPatch = policy.Project(sequentialPatch, UserPermissions.NoneSet, 0);

            var directlyStrictPatch = CreateInboundPatch(CreateInboundCharacter(), engine);
            directlyStrictPatch = policy.Project(directlyStrictPatch, UserPermissions.NoneSet, 0);

            var sequentialState = Reconstruct(sequentialPatch, engine);
            var directState = Reconstruct(directlyStrictPatch, engine);

            Assert.True(directState.SemanticallyEquals(sequentialState));

            var strict = sequentialState.Export();
            Assert.Equal([ObjectKind.Player], strict.GlamourerData.Keys);
            Assert.Equal([ObjectKind.Player], strict.CustomizePlusData.Keys);
            Assert.Equal([ObjectKind.Player], strict.FileReplacements.Keys);
            var retainedReplacement = Assert.Single(strict.FileReplacements[ObjectKind.Player]);
            Assert.Equal(["chara/player/model.mdl"], retainedReplacement.GamePaths);
        }

        private static CharacterData CreateInboundCharacter()
        {
            var data = new CharacterData
            {
                HeelsData = "heels",
                HonorificData = "honorific",
                MoodlesData = "moodles",
                PetNamesData = "pet-names",
                ManipulationData = "manipulation"
            };

            foreach (var objectKind in Enum.GetValues<ObjectKind>())
            {
                data.GlamourerData[objectKind] = $"{objectKind}-glamourer";
                data.CustomizePlusData[objectKind] = $"{objectKind}-customize";
                data.FileReplacements[objectKind] =
                [
                    Replacement('a', "chara/player/model.MDL", "sound/voice.SCD", "animation/pose.PAP", "timeline/pose.TMB",
                        "vfx/effect.ATEX", "vfx/effect.AVFX"),
                    Replacement('b', "sound/only.SCD", "animation/only.PAP", "vfx/only.AVFX")
                ];
            }

            return data;
        }

        private static CharacterSyncPatch CreateInboundPatch(CharacterData source, CharacterSyncAlgebra algebra)
        {
            var entries = new List<PairVisualDeltaEntryDto>();
            foreach (var (objectKind, value) in source.GlamourerData)
            {
                entries.Add(new PairVisualDeltaEntryDto(objectKind, PairChangeType.Glamourer, value));
            }

            foreach (var (objectKind, value) in source.CustomizePlusData)
            {
                entries.Add(new PairVisualDeltaEntryDto(objectKind, PairChangeType.CustomizePlus, value));
            }

            entries.Add(new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.Heels, source.HeelsData));
            entries.Add(new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.Honorific, source.HonorificData));
            entries.Add(new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.Moodles, source.MoodlesData));
            entries.Add(new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.PetNames, source.PetNamesData));
            entries.Add(new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.Manipulation,
                source.ManipulationData));
            return algebra.ImportPatch(new PairVisualDeltaDto(entries),
                new PairModDeltaDto
                {
                    FileReplacements = source.FileReplacements.ToDictionary(static pair => pair.Key,
                        static pair => pair.Value.ToList())
                });
        }

        private static CharacterStateDriver Reconstruct(CharacterSyncPatch patch, CharacterSyncAlgebra algebra)
        {
            return CharacterStateDriver.Import(
                algebra.ExportFull(algebra.ApplyPatch(CharacterSyncAlgebra.Empty, patch).Snapshot));
        }

        private static FileReplacementData Replacement(char value, params string[] gamePaths)
        {
            return new FileReplacementData { Hash = Hash(value), GamePaths = gamePaths };
        }

        private static string Hash(char value)
        {
            return new string(char.ToUpperInvariant(value), 64);
        }

        private static LightlessConfigService CreateConfig()
        {
            return new LightlessConfigService(
                Path.Combine(Path.GetTempPath(), $"lightless-filter-policy-{Guid.NewGuid():N}"));
        }

        private static ServiceProvider CreateProductionServices()
        {
            var services = new ServiceCollection();
            services.AddTestSyncIntegrations();
            return services.BuildServiceProvider(true);
        }

        private static PulsarData CreatePulsarData()
        {
            return new PulsarData { CurrentHash = new string('A', 64), Cursor = "sound-state" };
        }

        private static string EncodeSyntheticValues(IReadOnlyDictionary<ObjectKind, string> values)
        {
            return values.Count == 0
                ? string.Empty
                : JsonSerializer.Serialize(values.OrderBy(static pair => (int)pair.Key)
                    .Select(static pair => new SyntheticObjectValue(pair.Key, pair.Value)));
        }

        private static Dictionary<ObjectKind, string> DecodeSyntheticValues(string value)
        {
            return string.IsNullOrEmpty(value)
                ? []
                : JsonSerializer.Deserialize<List<SyntheticObjectValue>>(value)!.ToDictionary(
                    static entry => entry.ObjectKind, static entry => entry.Value);
        }

        private sealed record SyntheticObjectValue(ObjectKind ObjectKind, string Value);

        private sealed class SyntheticObjectFieldDefinition : CharacterFieldDefinition
        {
            public SyntheticObjectFieldDefinition() : base(PairChangeType.PetNames, canApplyBeforeBaseline: true) { }

            public override bool IsPlayerOnly => false;
            public override bool IsFile => false;

            public override void ImportFull(CharacterData source, CharacterSyncBuilder target)
            {
                var values = DecodeSyntheticValues(source.PetNamesData);
                foreach (var objectKind in ObjectKinds)
                {
                    SetEncoded(target, objectKind, values.GetValueOrDefault(objectKind));
                }
            }

            public override void ExportFull(CharacterSyncSnapshot source, CharacterData target)
            {
                var values = ObjectKinds
                    .Select(objectKind => KeyValuePair.Create(objectKind, GetEncoded(source, objectKind)))
                    .Where(static pair => !string.IsNullOrEmpty(pair.Value))
                    .ToDictionary();
                target.PetNamesData = EncodeSyntheticValues(values);
            }
        }
    }
}