using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Immutable;

namespace LightlessSync.Tests
{
    public sealed class PlayerDataFactoryCharaDataScenarioTests
    {
        private static readonly nint PlayerAddress = (nint)0x1234;
        private static readonly string PlayerModelPath = PhysicalPath("player-model.mdl");

        [Fact]
        public async Task CharaData_player_export_projects_every_integration_and_physical_mod_replacement()
        {
            var scenario = CreateScenario();

            var capture = await CapturePlayerAsync(scenario);
            var data = CharaDataFileHandler.ProjectPlayerData(scenario.Algebra, capture);

            Assert.Equal("customize-data", data.CustomizePlusData[ObjectKind.Player]);
            Assert.Equal("glamourer-data", data.GlamourerData[ObjectKind.Player]);
            Assert.Equal("heels-data", data.HeelsData);
            Assert.Equal("honorific-data", data.HonorificData);
            Assert.Equal("manipulation-data", data.ManipulationData);
            Assert.Equal("moodles-data", data.MoodlesData);
            Assert.Equal("pet-names-data", data.PetNamesData);
            Assert.Null(data.PulsarData);

            var replacement = Assert.Single(data.FileReplacements[ObjectKind.Player]);
            Assert.Equal("PLAYER-HASH", replacement.Hash);
            Assert.Equal(["chara/equipment/e0001/model/c0101e0001_top.mdl"], replacement.GamePaths);

            var physicalReplacement = Assert.Single(capture.ModSidecars[ObjectKind.Player].PhysicalReplacements);
            Assert.Equal("PLAYER-HASH", physicalReplacement.Hash);
            Assert.Equal(PlayerModelPath, physicalReplacement.ResolvedPath);
            Assert.Equal(["chara/equipment/e0001/model/c0101e0001_top.mdl"], physicalReplacement.GamePaths);
        }

        [Fact]
        public async Task Optional_pulsar_failure_still_exports_the_other_authoritative_data()
        {
            var scenario = CreateScenario(true);

            var capture = await CapturePlayerAsync(scenario);
            var data = CharaDataFileHandler.ProjectPlayerData(scenario.Algebra, capture);

            Assert.Equal("honorific-data", data.HonorificData);
            Assert.Equal("manipulation-data", data.ManipulationData);
            Assert.Null(data.PulsarData);
            Assert.Single(data.FileReplacements[ObjectKind.Player]);
        }

        [Fact]
        public void CharaData_projection_applies_its_explicit_transport_policy()
        {
            var scenario = CreateScenario();
            var snapshot = scenario.Algebra.ImportFull(new CharacterData
            {
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] =
                    [
                        new FileReplacementData
                        {
                            Hash = "PLAYER-HASH",
                            GamePaths =
                            [
                                "chara/equipment/e0001/model/c0101e0001_top.mdl",
                                "chara/action/test.pap",
                                "chara/action/test.tmb",
                                "sound/test.scd",
                                "vfx/character/test.avfx",
                                "vfx/character/test.atex",
                                "vfx/weapon/test.avfx",
                                "vfx/equipment/test.atex"
                            ]
                        }
                    ]
                },
                PulsarData = new PulsarData { CurrentHash = "PULSAR-HASH", Cursor = "cursor" }
            });

            var projected = CharaDataFileHandler.ProjectPlayerData(scenario.Algebra,
                new LocalFullCaptureResult(snapshot, ImmutableDictionary<ObjectKind, LocalModCaptureSidecar>.Empty));

            Assert.Null(projected.PulsarData);
            var replacement = Assert.Single(projected.FileReplacements[ObjectKind.Player]);
            Assert.Equal([
                "chara/equipment/e0001/model/c0101e0001_top.mdl",
                "vfx/equipment/test.atex",
                "vfx/weapon/test.avfx"
            ], replacement.GamePaths);
        }

        private static CaptureScenario CreateScenario(bool failPulsarCapture = false)
        {
            var failingIntegration = failPulsarCapture ? typeof(PulsarIntegration) : null;

            void Observe(Type integrationType)
            {
                if (integrationType == failingIntegration)
                {
                    throw new InvalidOperationException("late capture failure");
                }
            }

            CharacterFieldIntegration[] integrations =
            [
                new GlamourerIntegration(new TestGlamourerCharacterIpc
                {
                    CaptureCustomization = (address, _) =>
                    {
                        Assert.Equal(PlayerAddress, address);
                        Observe(typeof(GlamourerIntegration));
                        return ValueTask.FromResult("glamourer-data");
                    }
                }),
                new CustomizePlusIntegration(new TestCustomizePlusCharacterIpc
                {
                    CaptureScale = (address, _) =>
                    {
                        Assert.Equal(PlayerAddress, address);
                        Observe(typeof(CustomizePlusIntegration));
                        return ValueTask.FromResult("customize-data");
                    }
                }),
                new SimpleHeelsIntegration(new TestSimpleHeelsCharacterIpc
                {
                    CaptureOffset = _ =>
                    {
                        Observe(typeof(SimpleHeelsIntegration));
                        return ValueTask.FromResult("heels-data");
                    }
                }),
                new HonorificIntegration(new TestHonorificCharacterIpc
                {
                    CaptureTitle = _ =>
                    {
                        Observe(typeof(HonorificIntegration));
                        return ValueTask.FromResult("honorific-data");
                    }
                }),
                new MoodlesIntegration(new TestMoodlesCharacterIpc
                {
                    CaptureStatus = (address, _) =>
                    {
                        Assert.Equal(PlayerAddress, address);
                        Observe(typeof(MoodlesIntegration));
                        return ValueTask.FromResult("moodles-data");
                    }
                }),
                new PetNamesIntegration(new TestPetNamesCharacterIpc
                {
                    Capture = () =>
                    {
                        Observe(typeof(PetNamesIntegration));
                        return "pet-names-data";
                    }
                }),
                new PenumbraIntegration(new TestPenumbraCapture
                {
                    Capture = (_, objectKinds, _, includeManipulation, _) =>
                    {
                        Observe(typeof(PenumbraIntegration));
                        Assert.True(objectKinds.SetEquals(ObjectKindSet.From(ObjectKind.Player)));
                        Assert.True(includeManipulation);
                        return Task.FromResult(CreatePenumbraCapture());
                    }
                }, new TestPenumbraRealization(), new CacheLeaseRegistry()),
                PulsarScenarioFixture.CreateStoppedIntegration(() => Observe(typeof(PulsarIntegration)))
            ];
            var captureSources = TestCharacterIntegrationComposition.CreateCaptureSources(integrations);
            var engine = TestCharacterIntegrationComposition.CreateEngine(integrations);
            return new CaptureScenario(captureSources, engine);
        }

        private static Task<LocalFullCaptureResult> CapturePlayerAsync(CaptureScenario scenario)
        {
            var factory = new PlayerDataFactory(NullLogger<PlayerDataFactory>.Instance, scenario.CaptureSources,
                scenario.Algebra);
            var environment = new TestLocalCaptureEnvironment(static (_, _) => ValueTask.FromResult(true),
                CreatePlayerContext);
            return factory.CaptureFullDetachedAsync(CharacterSyncAlgebra.Empty,
                ImmutableDictionary<ObjectKind, LocalModCaptureSidecar>.Empty, ObjectKindSet.From(ObjectKind.Player),
                environment, CancellationToken.None);
        }

        private static LocalCaptureContext CreatePlayerContext(CharacterSyncSnapshot snapshot,
            IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> sidecars)
        {
            return new LocalCaptureContext(snapshot,
                new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = PlayerAddress }, currentModSidecars: sidecars);
        }

        private static PenumbraCaptureResult CreatePenumbraCapture()
        {
            var replacement =
                new FileReplacement(["chara/equipment/e0001/model/c0101e0001_top.mdl"], PlayerModelPath)
                {
                    Hash = "PLAYER-HASH"
                };
            return new PenumbraCaptureResult(
                new Dictionary<ObjectKind, LocalModCaptureSidecar>
                {
                    [ObjectKind.Player] = new(
                        new HashSet<FileReplacement>([replacement], FileReplacementComparer.Instance),
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase))
                }, "manipulation-data");
        }

        private static string PhysicalPath(string fileName)
        {
            return Path.GetFullPath(Path.Combine("Mods", fileName)).Replace('\\', '/');
        }

        private sealed record CaptureScenario(
            IReadOnlyList<CharacterFieldIntegration> CaptureSources,
            CharacterSyncAlgebra Algebra);
    }
}