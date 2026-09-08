using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using System.Collections.Immutable;

namespace LightlessSync.Tests
{
    internal static class OwnedObjectScenarioFields
    {
        private static CharacterSyncAlgebra Algebra { get; } = TestCharacterIntegrationComposition.CreateEngine([
            TestCharacterIntegrationComposition.CreatePetNames(),
            TestCharacterIntegrationComposition.CreateMoodles(),
            TestCharacterIntegrationComposition.CreateHonorific(),
            TestCharacterIntegrationComposition.CreateSimpleHeels(),
            TestCharacterIntegrationComposition.CreateCustomizePlus(),
            TestCharacterIntegrationComposition.CreateGlamourer(),
            TestCharacterIntegrationComposition.CreatePenumbra(),
            PulsarScenarioFixture.CreateStoppedIntegration()
        ]);

        public static ImmutableArray<CharacterFieldDefinition> Bindings => Algebra.OwnedObjectBindings;

        public static PairChangeType TypeMask => Algebra.OwnedObjectTypeMask;
    }
}