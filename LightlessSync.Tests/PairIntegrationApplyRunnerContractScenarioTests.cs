using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.Tests
{
    public sealed class PairIntegrationApplyRunnerContractScenarioTests
    {
        [Theory]
        [InlineData(IpcConnectionState.Available, (int)IntegrationApplyDisposition.RetryRealization)]
        [InlineData(IpcConnectionState.MissingPlugin, (int)IntegrationApplyDisposition.DeferredOptional)]
        [InlineData(IpcConnectionState.PluginDisabled, (int)IntegrationApplyDisposition.DeferredOptional)]
        [InlineData(IpcConnectionState.NotReady, (int)IntegrationApplyDisposition.RetryRealization)]
        [InlineData(IpcConnectionState.Error, (int)IntegrationApplyDisposition.RetryRealization)]
        public void Failed_optional_apply_is_classified_from_the_post_call_ipc_state(IpcConnectionState postCallState,
            int expectedDisposition)
        {
            var state = IpcConnectionState.Available;
            var applyCalls = 0;
            var petNames = new PetNamesIntegration(new TestPetNamesCharacterIpc
            {
                GetState = () => state,
                Apply = _ =>
                {
                    applyCalls++;
                    state = postCallState;
                    return false;
                }
            });
            var runner = CreateRunner(petNames);
            using var authority = new TestTargetAuthority();
            var target = CreateTarget(authority, ObjectKind.Player);

            var report = runner.ExecuteAllOnFrameworkThread(CreateContext(authority, target, CreatePetNamesSnapshot(),
                PairChangeType.PetNames));

            var result = Assert.Single(report.Steps).Result;
            Assert.Equal(expectedDisposition, (int)result.Disposition);
            Assert.Equal(1, applyCalls);
            Assert.Equal(expectedDisposition != (int)IntegrationApplyDisposition.RetryRealization,
                report.AllowsCharacterCommit);
        }

        [Fact]
        public void Optional_apply_recovers_with_the_latest_value_and_a_later_failure_remains_retryable()
        {
            var state = IpcConnectionState.Available;
            var attempt = 0;
            var values = new List<string>();
            var petNames = new PetNamesIntegration(new TestPetNamesCharacterIpc
            {
                GetState = () => state,
                Apply = value =>
                {
                    values.Add(value);
                    attempt++;
                    if (attempt == 1)
                    {
                        state = IpcConnectionState.MissingPlugin;
                        return false;
                    }

                    if (attempt == 3)
                    {
                        state = IpcConnectionState.Error;
                        return false;
                    }

                    return true;
                }
            });
            var runner = CreateRunner(petNames);
            using var authority = new TestTargetAuthority();
            var target = CreateTarget(authority, ObjectKind.Player);

            var missing = runner.ExecuteAllOnFrameworkThread(CreateContext(authority, target,
                CreatePetNamesSnapshot("older"), PairChangeType.PetNames));
            state = IpcConnectionState.Available;
            var recovered = runner.ExecuteAllOnFrameworkThread(CreateContext(authority, target,
                CreatePetNamesSnapshot("latest"), PairChangeType.PetNames));
            var transient = runner.ExecuteAllOnFrameworkThread(CreateContext(authority, target,
                CreatePetNamesSnapshot("next"), PairChangeType.PetNames));

            Assert.Equal(IntegrationApplyDisposition.DeferredOptional, Assert.Single(missing.Steps).Result.Disposition);
            Assert.Equal(IntegrationApplyDisposition.Applied, Assert.Single(recovered.Steps).Result.Disposition);
            Assert.Equal(IntegrationApplyDisposition.RetryRealization, Assert.Single(transient.Steps).Result.Disposition);
            Assert.Equal(["older", "latest", "next"], values);
        }

        [Theory]
        [InlineData(IpcConnectionState.MissingPlugin)]
        [InlineData(IpcConnectionState.PluginDisabled)]
        public void Semantic_retry_is_not_reclassified_when_ipc_state_changes_after_acknowledgement(
            IpcConnectionState postCallState)
        {
            var state = IpcConnectionState.Available;
            var customizePlus = new CustomizePlusIntegration(new TestCustomizePlusCharacterIpc
            {
                GetState = () => state,
                Reconcile = (_, _, _) =>
                {
                    state = postCallState;
                    return CustomizePlusMutationResult.Applied(null);
                }
            });
            var runner = CreateRunner(customizePlus: customizePlus);
            using var authority = new TestTargetAuthority();
            var target = CreateTarget(authority, ObjectKind.Player);
            var builder = new CharacterSyncBuilder();
            builder.SetString(PairChangeType.CustomizePlus, ObjectKind.Player, "encoded-scale");

            var report = runner.ExecuteAllOnFrameworkThread(CreateContext(authority, target, builder.Build(),
                PairChangeType.CustomizePlus));

            var result = Assert.Single(report.Steps).Result;
            Assert.Equal(IntegrationApplyDisposition.RetryRealization, result.Disposition);
            Assert.False(result.RecheckIpcState);
            Assert.False(report.AllowsCharacterCommit);
        }

        [Fact]
        public void Optional_absence_settles_until_plugin_readiness_changes()
        {
            var report = new PairIntegrationApplyReport([
                new PairIntegrationApplyStepReport(PairChangeType.PetNames,
                    IntegrationApplyResult.DeferredOptional("plugin absent")),
                new PairIntegrationApplyStepReport(PairChangeType.Honorific,
                    IntegrationApplyResult.Retry("transient failure")),
                new PairIntegrationApplyStepReport(PairChangeType.Glamourer,
                    IntegrationApplyResult.Applied(IntegrationRedrawIntent.SoftReapply))
            ]);

            Assert.Equal(PairChangeType.PetNames, report.GetSettledTypes(false, true));
            Assert.Equal(PairChangeType.PetNames | PairChangeType.Glamourer, report.GetSettledTypes(true, true));
        }

        [Fact]
        public void Stale_target_admission_becomes_the_canonical_integration_retry_without_invoking_ipc()
        {
            var applyCalls = 0;
            var petNames = new PetNamesIntegration(new TestPetNamesCharacterIpc
            {
                Apply = _ =>
                {
                    applyCalls++;
                    return true;
                }
            });
            var runner = CreateRunner(petNames);
            using var authority = new TestTargetAuthority();
            var target = CreateTarget(authority, ObjectKind.Player);
            Assert.True(TestTargetEffectAdmission.Retire(authority, target.Lease));

            var report = runner.ExecuteAllOnFrameworkThread(CreateContext(authority, target, CreatePetNamesSnapshot(),
                PairChangeType.PetNames));

            var result = Assert.Single(report.Steps).Result;
            Assert.Equal(IntegrationApplyDisposition.RetryRealization, result.Disposition);
            Assert.Equal("Pet Renamer target incarnation changed during apply", result.Reason);
            Assert.Equal(0, applyCalls);
        }

        [Theory]
        [InlineData(IpcConnectionState.MissingPlugin)]
        [InlineData(IpcConnectionState.PluginDisabled)]
        public void Prepared_pulsar_tail_preserves_optional_availability_classification(IpcConnectionState state)
        {
            var clearCalls = 0;
            var pulsar = PulsarScenarioFixture.CreateStoppedIntegration(getState: () => state, onClear: () => clearCalls++);
            var runner = new PairIntegrationApplyRunner([], [], pulsar);
            using var authority = new TestTargetAuthority();
            var target = CreateTarget(authority, ObjectKind.Player);

            var report = runner.ExecutePlayerAllOnFrameworkThread(
                CreateContext(authority, target, CharacterSyncSnapshot.Empty, PairChangeType.Pulsar),
                new PulsarPreparationResult(null));

            var result = Assert.Single(report.Steps).Result;
            Assert.Equal(IntegrationApplyDisposition.DeferredOptional, result.Disposition);
            Assert.Equal(0, clearCalls);
        }

        private static PairIntegrationApplyRunner CreateRunner(PetNamesIntegration? petNames = null,
            CustomizePlusIntegration? customizePlus = null)
        {
            var glamourer = TestCharacterIntegrationComposition.CreateGlamourer();
            IFrameworkCharacterApplyStep[] after =
            [
                customizePlus ?? TestCharacterIntegrationComposition.CreateCustomizePlus(),
                TestCharacterIntegrationComposition.CreateSimpleHeels(),
                TestCharacterIntegrationComposition.CreateHonorific(),
                TestCharacterIntegrationComposition.CreateMoodles(),
                petNames ?? TestCharacterIntegrationComposition.CreatePetNames()
            ];
            return new PairIntegrationApplyRunner([glamourer], after, PulsarScenarioFixture.CreateStoppedIntegration());
        }

        private static PairTarget CreateTarget(TestTargetAuthority authority, ObjectKind objectKind)
        {
            return new PairTarget(objectKind, (nint)0x4200, 42, $"apply-runner-{objectKind}",
                TestTargetEffectAdmission.BeginTarget(authority, objectKind));
        }

        private static PairApplyTargetContext CreateContext(TestTargetAuthority authority, PairTarget target,
            CharacterSyncSnapshot desired, PairChangeType selectedTypes)
        {
            return new PairApplyTargetContext(Guid.NewGuid(), desired, selectedTypes, target, CancellationToken.None,
                TestTargetEffectAdmission.For(authority), TestTargetEffectAdmission.Effects(authority),
                penumbraSession: TestTargetEffectAdmission.Penumbra(authority));
        }

        private static CharacterSyncSnapshot CreatePetNamesSnapshot(string value = "Mochi")
        {
            var builder = new CharacterSyncBuilder();
            builder.SetString(PairChangeType.PetNames, ObjectKind.Player, value);
            return builder.Build();
        }
    }
}