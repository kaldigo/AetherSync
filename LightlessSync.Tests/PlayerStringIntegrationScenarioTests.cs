using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.Tests
{
    public sealed class PlayerStringIntegrationScenarioTests
    {
        [Fact]
        public async Task Heels_and_honorific_keep_explicit_empty_effects_until_cleanup()
        {
            var heelsApply = 0;
            var heelsRestore = 0;
            await AssertEmptyApplyAndCleanupAsync(new SimpleHeelsIntegration(new TestSimpleHeelsCharacterIpc
            {
                Apply = (index, value) =>
                {
                    Assert.Equal(51, index);
                    Assert.Empty(value);
                    heelsApply++;
                    return true;
                },
                Restore = index =>
                {
                    Assert.Equal(51, index);
                    heelsRestore++;
                    return true;
                }
            }));

            var honorificApply = 0;
            var honorificClear = 0;
            await AssertEmptyApplyAndCleanupAsync(new HonorificIntegration(new TestHonorificCharacterIpc
            {
                Apply = (index, value) =>
                {
                    Assert.Equal(51, index);
                    Assert.Empty(value);
                    honorificApply++;
                    return true;
                },
                Clear = index =>
                {
                    Assert.Equal(51, index);
                    honorificClear++;
                    return true;
                }
            }));

            Assert.Equal((1, 1, 1, 1), (heelsApply, heelsRestore, honorificApply, honorificClear));
        }

        [Fact]
        public async Task Pet_names_routes_values_to_apply_and_empty_to_clear()
        {
            var calls = new List<string>();
            var integration = new PetNamesIntegration(new TestPetNamesCharacterIpc
            {
                Apply = value =>
                {
                    calls.Add($"apply:{value}");
                    return true;
                },
                Clear = index =>
                {
                    calls.Add($"clear:{index}");
                    return true;
                }
            });
            using var scenario = new CharacterIntegrationApplyScenario();

            Assert.False(integration.ApplyOnFrameworkThread(scenario.Apply("first")).RequiresRetry);
            Assert.True(scenario.Receipts.TryGet<PetNamesIntegration>(scenario.Target.Lease, out _));

            Assert.False(integration.ApplyOnFrameworkThread(scenario.Apply(string.Empty)).RequiresRetry);
            Assert.False(scenario.Receipts.TryGet<PetNamesIntegration>(scenario.Target.Lease, out _));
            Assert.False((await integration.RestoreAsync(scenario.Cleanup(), default)).EffectCompleted);

            Assert.False(integration.ApplyOnFrameworkThread(scenario.Apply("second")).RequiresRetry);
            Assert.True((await integration.RestoreAsync(scenario.Cleanup(), default)).EffectCompleted);
            Assert.Equal(["apply:first", "clear:51", "apply:second", "clear:51"], calls);
        }

        [Fact]
        public async Task Rejected_apply_requests_an_ipc_state_recheck_without_owning_cleanup()
        {
            var integration = new SimpleHeelsIntegration(new TestSimpleHeelsCharacterIpc { Apply = static (_, _) => false });
            using var scenario = new CharacterIntegrationApplyScenario();

            var result = integration.ApplyOnFrameworkThread(scenario.Apply("1.5"));

            Assert.True(result.RequiresRetry);
            Assert.True(result.RecheckIpcState);
            Assert.False(scenario.Receipts.TryGet<SimpleHeelsIntegration>(scenario.Target.Lease, out _));
            Assert.False((await integration.RestoreAsync(scenario.Cleanup(), default)).EffectCompleted);
        }

        [Fact]
        public async Task Failed_cleanup_keeps_the_exact_receipt_until_success()
        {
            var clearSucceeds = false;
            var clearCalls = 0;
            var integration = new HonorificIntegration(new TestHonorificCharacterIpc
            {
                Clear = _ =>
                {
                    clearCalls++;
                    return clearSucceeds;
                }
            });
            using var scenario = new CharacterIntegrationApplyScenario();
            integration.ApplyOnFrameworkThread(scenario.Apply("title"));

            var failed = await integration.RestoreAsync(scenario.Cleanup(), default);
            Assert.False(failed.IsSuccessful);
            Assert.True(scenario.Receipts.TryGet<HonorificIntegration>(scenario.Target.Lease, out _));

            clearSucceeds = true;
            var completed = await integration.RestoreAsync(scenario.Cleanup(), default);
            var duplicate = await integration.RestoreAsync(scenario.Cleanup(), default);

            Assert.True(completed.EffectCompleted);
            Assert.False(duplicate.EffectCompleted);
            Assert.Equal(2, clearCalls);
        }

        private static async Task AssertEmptyApplyAndCleanupAsync<TIntegration>(TIntegration integration)
            where TIntegration : CharacterFieldIntegration, IFrameworkCharacterApplyStep, IPluginStateCleanup
        {
            using var scenario = new CharacterIntegrationApplyScenario();

            var applied = integration.ApplyOnFrameworkThread(scenario.Apply(string.Empty));
            Assert.False(applied.RequiresRetry);
            Assert.True(scenario.Receipts.TryGet<TIntegration>(scenario.Target.Lease, out _));

            var cleanup = await integration.RestoreAsync(scenario.Cleanup(), default);
            var duplicate = await integration.RestoreAsync(scenario.Cleanup(), default);

            Assert.True(cleanup.EffectCompleted);
            Assert.False(duplicate.EffectCompleted);
            Assert.False(scenario.Receipts.TryGet<TIntegration>(scenario.Target.Lease, out _));
        }
    }
}