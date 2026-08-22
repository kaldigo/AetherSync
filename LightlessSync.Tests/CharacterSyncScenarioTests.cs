using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Integrations;
using Microsoft.Extensions.DependencyInjection;

namespace LightlessSync.Tests
{
    public sealed class CharacterSyncScenarioTests
    {
        [Fact]
        public void Imported_state_is_isolated_from_both_source_and_export_mutation()
        {
            var source = Character((ObjectKind.Player, "glam-a"), (ObjectKind.Pet, "scale-a"), "Alpha");
            var state = CharacterStateDriver.Import(source);
            source.GlamourerData[ObjectKind.Player] = "source-mutated";
            source.FileReplacements[ObjectKind.Player][0].GamePaths[0] = "source-mutated.tex";

            var firstExport = state.Export();
            firstExport.CustomizePlusData[ObjectKind.Pet] = "export-mutated";
            firstExport.FileReplacements[ObjectKind.Player][0].Hash = "export-mutated";

            var stableExport = state.Export();
            Assert.Equal("glam-a", stableExport.GlamourerData[ObjectKind.Player]);
            Assert.Equal("scale-a", stableExport.CustomizePlusData[ObjectKind.Pet]);
            Assert.Equal("chara/equipment/e0001/texture/a.tex",
                stableExport.FileReplacements[ObjectKind.Player][0].GamePaths[0]);
            Assert.Equal(Hash('a'), stableExport.FileReplacements[ObjectKind.Player][0].Hash);
            Assert.Equal("Alpha", stableExport.PetNamesData);
        }

        [Fact]
        public void Sparse_visual_and_mod_deltas_converge_to_the_same_state_as_a_full_snapshot()
        {
            var baselineData = Character((ObjectKind.Player, "glam-a"), (ObjectKind.Pet, "scale-a"), "Alpha");
            var targetData = Character((ObjectKind.Player, string.Empty), (ObjectKind.Pet, "scale-b"), string.Empty, 'b');

            var baseline = CharacterStateDriver.Import(baselineData);
            var target = CharacterStateDriver.Import(targetData);

            var delta = target.BuildDiffFrom(baseline);
            var reconstructed = baseline.Clone();
            reconstructed.Apply(delta.VisualDelta, delta.ModDelta);

            Assert.True(target.SemanticallyEquals(reconstructed));
            var result = reconstructed.Export();
            Assert.False(result.GlamourerData.ContainsKey(ObjectKind.Player));
            Assert.Equal("scale-b", result.CustomizePlusData[ObjectKind.Pet]);
            Assert.Equal(string.Empty, result.PetNamesData);
            Assert.Equal(Hash('b'), result.FileReplacements[ObjectKind.Player].Single().Hash);
        }

        [Fact]
        public void Back_to_back_sparse_updates_with_clears_and_owned_objects_converge_without_cross_field_loss()
        {
            var actual = CharacterStateDriver.Import(new CharacterData
            {
                GlamourerData = new Dictionary<ObjectKind, string> { [ObjectKind.Player] = "glamour-a" },
                CustomizePlusData = new Dictionary<ObjectKind, string> { [ObjectKind.Pet] = "pet-scale-a" },
                PetNamesData = "Alpha",
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [Replacement('a', "chara/player-a.tex")]
                }
            });
            CharacterData[] desiredStates =
            [
                new()
                {
                    GlamourerData =
                        new Dictionary<ObjectKind, string>
                        {
                            [ObjectKind.Player] = "glamour-b", [ObjectKind.Companion] = "companion-glamour-a"
                        },
                    CustomizePlusData = new Dictionary<ObjectKind, string> { [ObjectKind.Pet] = "pet-scale-a" },
                    PetNamesData = "Alpha",
                    FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Player] = [Replacement('b', "chara/player-b.tex")]
                    }
                },
                new()
                {
                    GlamourerData =
                        new Dictionary<ObjectKind, string> { [ObjectKind.Companion] = "companion-glamour-a" },
                    CustomizePlusData = new Dictionary<ObjectKind, string> { [ObjectKind.Pet] = "pet-scale-b" },
                    PetNamesData = "Beta",
                    FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Player] = [Replacement('b', "chara/player-b.tex")],
                        [ObjectKind.Pet] = [Replacement('c', "chara/pet-c.tex")]
                    }
                },
                new()
                {
                    GlamourerData =
                        new Dictionary<ObjectKind, string>
                        {
                            [ObjectKind.Player] = "glamour-c", [ObjectKind.Companion] = "companion-glamour-b"
                        },
                    PetNamesData = string.Empty,
                    FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Companion] = [Replacement('d', "chara/companion-d.tex")]
                    }
                }
            ];

            foreach (var desiredData in desiredStates)
            {
                var desired = CharacterStateDriver.Import(desiredData);
                var delta = desired.BuildDiffFrom(actual);
                actual.Apply(delta.VisualDelta, delta.ModDelta);
                Assert.True(desired.SemanticallyEquals(actual));
            }

            var final = actual.Export();
            Assert.Equal("glamour-c", final.GlamourerData[ObjectKind.Player]);
            Assert.Equal("companion-glamour-b", final.GlamourerData[ObjectKind.Companion]);
            Assert.False(final.CustomizePlusData.ContainsKey(ObjectKind.Pet));
            Assert.Equal(string.Empty, final.PetNamesData);
            Assert.False(final.FileReplacements.ContainsKey(ObjectKind.Player));
            Assert.False(final.FileReplacements.ContainsKey(ObjectKind.Pet));
            Assert.Equal(Hash('d'), Assert.Single(final.FileReplacements[ObjectKind.Companion]).Hash);
        }

        [Fact]
        public void Semantically_equal_state_compares_equal_regardless_of_collection_order()
        {
            var first = new CharacterData
            {
                GlamourerData =
                    new Dictionary<ObjectKind, string> { [ObjectKind.Pet] = "pet", [ObjectKind.Player] = "player" },
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Pet] =
                    [
                        Replacement('b', "vfx/b.avfx", "vfx/a.avfx"),
                        Replacement('a', "chara/b.tex", "chara/a.tex")
                    ],
                    [ObjectKind.Player] = [Replacement('c', "chara/c.tex")]
                }
            };
            var second = new CharacterData
            {
                GlamourerData =
                    new Dictionary<ObjectKind, string> { [ObjectKind.Player] = "player", [ObjectKind.Pet] = "pet" },
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [Replacement('c', "chara/c.tex")],
                    [ObjectKind.Pet] =
                    [
                        Replacement('a', "CHARA/A.TEX", "CHARA/B.TEX"),
                        Replacement('b', "VFX/A.AVFX", "VFX/B.AVFX")
                    ]
                }
            };

            var firstState = CharacterStateDriver.Import(first);
            var secondState = CharacterStateDriver.Import(second);

            Assert.True(firstState.SemanticallyEquals(secondState));
        }

        [Fact]
        public void Semantic_equality_detects_a_difference_in_the_last_file_replacement()
        {
            var source = new CharacterData
            {
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = Enumerable.Range(0, 128)
                        .Select(index => new FileReplacementData
                        {
                            Hash = index.ToString("X64"), GamePaths = [$"chara/benchmark/{index:D3}.tex"]
                        })
                        .ToList()
                }
            };
            var first = CharacterStateDriver.Import(source);
            var changedSource = first.Export();
            changedSource.FileReplacements[ObjectKind.Player][^1].GamePaths[0] = "chara/benchmark/changed.tex";
            var changed = CharacterStateDriver.Import(changedSource);

            Assert.False(first.SemanticallyEquals(changed));
        }

        [Fact]
        public void Canonically_ordered_replacements_normalize_noncanonical_paths()
        {
            var source = new CharacterData
            {
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] =
                    [
                        Replacement('a', "chara/b.tex", @"CHARA\A.TEX", "chara/a.tex"),
                        Replacement('b', "vfx/b.avfx")
                    ]
                }
            };

            var replacements = CharacterStateDriver.Import(source).Export().FileReplacements[ObjectKind.Player];

            Assert.Equal(["chara/a.tex", "chara/b.tex"], replacements[0].GamePaths);
            Assert.Equal(["vfx/b.avfx"], replacements[1].GamePaths);
        }

        [Fact]
        public void Split_and_coalesced_replacements_for_one_source_are_the_same_state()
        {
            var split = new CharacterData
            {
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [Replacement('a', "chara/a.tex"), Replacement('a', "chara/b.tex")]
                }
            };
            var coalesced = new CharacterData
            {
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [Replacement('a', "CHARA/B.TEX", "CHARA/A.TEX")]
                }
            };

            var splitState = CharacterStateDriver.Import(split);
            var coalescedState = CharacterStateDriver.Import(coalesced);

            Assert.True(splitState.SemanticallyEquals(coalescedState));
            Assert.Empty(coalescedState.BuildDiffFrom(splitState).ChangedFields);
            Assert.Equal(["chara/a.tex", "chara/b.tex"],
                Assert.Single(splitState.Export().FileReplacements[ObjectKind.Player]).GamePaths);
        }

        [Fact]
        public void File_swap_virtual_paths_are_case_and_separator_insensitive_semantic_paths()
        {
            var first = CharacterStateDriver.Import(new CharacterData
            {
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] =
                    [
                        new FileReplacementData
                        {
                            FileSwapPath = @"VFX\COMMON\SOURCE.AVFX", GamePaths = [@"VFX\COMMON\TARGET.AVFX"]
                        }
                    ]
                }
            });
            var second = CharacterStateDriver.Import(new CharacterData
            {
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] =
                    [
                        new FileReplacementData
                        {
                            FileSwapPath = "vfx/common/source.avfx", GamePaths = ["vfx/common/target.avfx"]
                        }
                    ]
                }
            });

            Assert.True(first.SemanticallyEquals(second));
            Assert.Empty(second.BuildDiffFrom(first).ChangedFields);
            var normalized = Assert.Single(first.Export().FileReplacements[ObjectKind.Player]);
            Assert.Equal("vfx/common/source.avfx", normalized.FileSwapPath);
            Assert.Equal(["vfx/common/target.avfx"], normalized.GamePaths);
        }

        [Fact]
        public void An_unknown_single_visual_field_is_rejected_without_mutating_received_state()
        {
            var services = new ServiceCollection();
            services.AddTestSyncIntegrations();
            using var provider = services.BuildServiceProvider(true);
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var state = engine.ImportFull(Character(petNames: "Alpha"));
            var unknownType = (PairChangeType)(1 << 30);

            Assert.False(engine.CanApplyBeforeBaseline(unknownType));
            var result = engine.ApplyPatch(state, engine.ImportVisualPatch(new PairVisualDeltaDto([
                new PairVisualDeltaEntryDto(ObjectKind.Player, unknownType, "payload")
            ])));
            Assert.Same(state, result.Snapshot);
        }

        private static CharacterData Character((ObjectKind Kind, string Value)? glamourer = null,
            (ObjectKind Kind, string Value)? customize = null, string petNames = "", char fileName = 'a')
        {
            var data = new CharacterData
            {
                PetNamesData = petNames,
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] = [Replacement(fileName, $"chara/equipment/e0001/texture/{fileName}.tex")]
                }
            };

            if (glamourer is { } glamourerValue)
            {
                data.GlamourerData[glamourerValue.Kind] = glamourerValue.Value;
            }

            if (customize is { } customizeValue)
            {
                data.CustomizePlusData[customizeValue.Kind] = customizeValue.Value;
            }

            return data;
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