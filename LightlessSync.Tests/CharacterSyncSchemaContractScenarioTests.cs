using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Integrations;
using Microsoft.Extensions.DependencyInjection;

namespace LightlessSync.Tests
{
    /// <summary>
    /// Runs the same snapshot and patch rules for every field in the production schema.
    /// Adding a field or object kind automatically adds it to these tests.
    /// </summary>
    public sealed class CharacterSyncSchemaContractScenarioTests
    {
        private const int GeneratedCaseCount = 4;

        [Fact]
        public void Every_schema_field_obeys_full_normalization_and_empty_patch_laws()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var contract = CreateContract(engine);

            foreach (var generatedCase in contract.Cases)
            {
                var generated = BuildSnapshot(generatedCase, false);
                var boundary = engine.ExportFull(generated);
                var normalized = engine.ImportFull(boundary);
                var normalizedAgain = engine.ImportFull(engine.ExportFull(normalized));
                AssertEquivalent(generated, normalized, $"case {generatedCase.Index} did not survive its full DTO boundary");
                AssertEquivalent(normalized, normalizedAgain,
                    $"case {generatedCase.Index} full normalization was not idempotent");
                AssertEquivalent(generated, BuildSnapshot(generatedCase, true),
                    $"case {generatedCase.Index} identity depended on insertion order");

                var emptyPatchResult = engine.ApplyDelta(normalized, new PairVisualDeltaDto(), new PairModDeltaDto());
                Assert.Equal(PairChangeType.None, emptyPatchResult.ChangedTypes);
                AssertEquivalent(normalized, emptyPatchResult.Snapshot,
                    $"case {generatedCase.Index} changed after an empty patch");
            }
        }

        [Fact]
        public void Diff_and_apply_converge_for_every_schema_field_and_object_scope()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var contract = CreateContract(engine);
            var expectedFields = contract.Slots
                .Select(static slot => new CharacterFieldKey(slot.Definition.Type, slot.ObjectKind))
                .ToHashSet();

            for (var index = 0; index < contract.Cases.Count; index++)
            {
                var baselineCase = contract.Cases[index];
                var targetCase = contract.Cases[(index + 1) % contract.Cases.Count];
                var baseline = ImportGeneratedFull(engine, baselineCase);
                var target = ImportGeneratedFull(engine, targetCase);

                var changedFields = engine.GetChangedFields(baseline, target);
                Assert.True(expectedFields.SetEquals(changedFields),
                    $"generated transition {baselineCase.Index} -> {targetCase.Index} " +
                    "did not exercise every schema field/object scope");

                var reconstructed = engine.ApplyDelta(baseline, engine.CreateSparseVisualDelta(target, changedFields),
                    engine.CreateSparseModDelta(target, changedFields));
                AssertEquivalent(target, reconstructed.Snapshot,
                    $"Diff/apply did not converge for transition " + $"{baselineCase.Index} -> {targetCase.Index}");
            }
        }

        [Fact]
        public void Player_only_wire_field_targeted_at_an_owned_object_is_rejected_instead_of_retargeted()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var illegal = new PairVisualDeltaDto([
                new PairVisualDeltaEntryDto(ObjectKind.Pet, PairChangeType.Honorific, "not-a-pet-title")
            ]);

            var patch = engine.ImportVisualPatch(illegal);

            Assert.True(patch.IsEmpty);
        }

        private static GeneratedContract CreateContract(CharacterSyncAlgebra algebra)
        {
            var slots = algebra.Bindings.SelectMany(static binding =>
                    binding.ObjectKinds.Select(objectKind => new ContractSlot(binding, objectKind)))
                .ToArray();
            var cases = Enumerable.Range(0, GeneratedCaseCount)
                .Select(caseIndex => new GeneratedCase(caseIndex,
                    slots.Select((slot, slotIndex) => CreateValue(slot, slotIndex, caseIndex)).ToArray()))
                .ToArray();

            return new GeneratedContract(slots, cases);
        }

        private static GeneratedValue CreateValue(ContractSlot slot, int slotIndex, int caseIndex)
        {
            var mode = (slotIndex + caseIndex) % GeneratedCaseCount;
            if (!slot.Definition.IsFile)
            {
                var rawValue =
                    $"contract/{caseIndex}/{slotIndex}/{(int)slot.Definition.Type}/{(int)slot.ObjectKind}/value-{mode}";
                var value = mode == 0
                    ? string.Empty
                    : PulsarScenarioFixture.EncodeFieldValue(slot.Definition.Type, rawValue);
                return new GeneratedValue(slot, value, null);
            }

            return new GeneratedValue(slot, null, CreateFileState(caseIndex, slotIndex, mode));
        }

        private static IReadOnlyList<FileReplacementData> CreateFileState(int caseIndex, int slotIndex, int mode)
        {
            var root = $"contract/{caseIndex:D2}/{slotIndex:D2}";
            return mode switch
            {
                0 => [],
                1 =>
                [
                    new FileReplacementData
                    {
                        Hash = new string('A', 64), GamePaths = [$"chara/{root}/b.tex", $"chara/{root}/a.tex"]
                    }
                ],
                2 =>
                [
                    new FileReplacementData
                    {
                        FileSwapPath = $"vfx/{root}/source.avfx",
                        GamePaths = [$"vfx/{root}/target-b.avfx", $"vfx/{root}/target-a.avfx"]
                    }
                ],
                _ =>
                [
                    new FileReplacementData { Hash = new string('B', 64), GamePaths = [$"chara/{root}/mixed.tex"] },
                    new FileReplacementData
                    {
                        FileSwapPath = $"vfx/{root}/mixed-source.avfx", GamePaths = [$"vfx/{root}/mixed-target.avfx"]
                    }
                ]
            };
        }

        private static CharacterSyncSnapshot ImportGeneratedFull(CharacterSyncAlgebra algebra, GeneratedCase generatedCase)
        {
            return algebra.ImportFull(algebra.ExportFull(BuildSnapshot(generatedCase, false)));
        }

        private static CharacterSyncSnapshot BuildSnapshot(GeneratedCase generatedCase, bool alternateConstruction)
        {
            var builder = new CharacterSyncBuilder();
            var values = alternateConstruction ? generatedCase.Values.Reverse() : generatedCase.Values;
            foreach (var value in values)
            {
                if (value.EncodedValue is not null)
                {
                    value.Slot.Definition.SetEncoded(builder, value.Slot.ObjectKind, value.EncodedValue);
                    continue;
                }

                else
                {
                    value.Slot.Definition.SetFiles(builder, value.Slot.ObjectKind,
                        EquivalentFiles(value.FileReplacements!, alternateConstruction));
                }
            }

            return builder.Build();
        }

        private static IEnumerable<FileReplacementData> EquivalentFiles(IReadOnlyList<FileReplacementData> replacements,
            bool alternateConstruction)
        {
            var ordered = alternateConstruction ? replacements.Reverse() : replacements;
            foreach (var replacement in ordered)
            {
                yield return new FileReplacementData
                {
                    Hash = alternateConstruction ? replacement.Hash.ToLowerInvariant() : replacement.Hash,
                    FileSwapPath =
                        alternateConstruction ? replacement.FileSwapPath.ToUpperInvariant() : replacement.FileSwapPath,
                    GamePaths = alternateConstruction
                        ? replacement.GamePaths.Reverse().Select(static path => path.ToUpperInvariant()).ToArray()
                        : [.. replacement.GamePaths]
                };
            }
        }

        private static void AssertEquivalent(CharacterSyncSnapshot expected, CharacterSyncSnapshot actual, string message)
        {
            Assert.True(expected.SemanticallyEquals(actual), message);
        }

        private static ServiceProvider BuildMetadataComposition()
        {
            var services = new ServiceCollection();
            services.AddTestSyncIntegrations();
            return services.BuildServiceProvider(true);
        }

        private sealed record ContractSlot(CharacterFieldDefinition Definition, ObjectKind ObjectKind);

        private sealed record GeneratedValue(
            ContractSlot Slot,
            string? EncodedValue,
            IReadOnlyList<FileReplacementData>? FileReplacements);

        private sealed record GeneratedCase(int Index, IReadOnlyList<GeneratedValue> Values);

        private sealed record GeneratedContract(IReadOnlyList<ContractSlot> Slots, IReadOnlyList<GeneratedCase> Cases);
    }
}