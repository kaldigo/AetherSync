using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.Tests
{
    public sealed class MoodlesVerticalSliceScenarioTests
    {
        [Fact]
        public async Task First_baseline_survives_a_rejected_set_and_later_retry()
        {
            var plugin = new MoodlesPluginScenario("original");
            plugin.SetResults.Enqueue(false);
            using var scenario = new CharacterIntegrationApplyScenario();

            var rejected = plugin.Integration.ApplyOnFrameworkThread(scenario.Apply("first"));
            Assert.True(rejected.RequiresRetry);
            Assert.True(rejected.RecheckIpcState);

            plugin.Current = "reload-state";
            var retried = plugin.Integration.ApplyOnFrameworkThread(scenario.Apply("second"));
            Assert.False(retried.RequiresRetry);

            var cleanup = await plugin.Integration.RestoreAsync(scenario.Cleanup(), default);

            Assert.True(cleanup.EffectCompleted);
            Assert.Equal(["first", "second", "original"], plugin.SetValues);
            Assert.Equal(3, plugin.ReadCalls);
            Assert.Equal("original", plugin.Current);
        }

        [Fact]
        public async Task Explicit_empty_is_set_and_cleanup_restores_the_baseline()
        {
            var plugin = new MoodlesPluginScenario("original");
            using var scenario = new CharacterIntegrationApplyScenario();

            var apply = plugin.Integration.ApplyOnFrameworkThread(scenario.Apply(string.Empty));
            var cleanup = await plugin.Integration.RestoreAsync(scenario.Cleanup(), default);

            Assert.False(apply.RequiresRetry);
            Assert.True(cleanup.EffectCompleted);
            Assert.Equal([string.Empty, "original"], plugin.SetValues);
        }

        [Fact]
        public async Task Cleanup_preserves_state_changed_after_the_acknowledged_post_read()
        {
            var plugin = new MoodlesPluginScenario("original")
            {
                NormalizeSet = static value => value == "requested" ? "normalized" : value
            };
            using var scenario = new CharacterIntegrationApplyScenario();
            plugin.Integration.ApplyOnFrameworkThread(scenario.Apply("requested"));

            plugin.Current = "external";
            var cleanup = await plugin.Integration.RestoreAsync(scenario.Cleanup(), default);
            plugin.Current = "normalized";
            var duplicate = await plugin.Integration.RestoreAsync(scenario.Cleanup(), default);

            Assert.True(cleanup.IsSuccessful);
            Assert.False(cleanup.EffectCompleted);
            Assert.False(duplicate.EffectCompleted);
            Assert.Equal(["requested"], plugin.SetValues);
            Assert.Equal("normalized", plugin.Current);
        }

        [Fact]
        public async Task Null_post_read_falls_back_to_desired_for_conditional_cleanup()
        {
            var plugin = new MoodlesPluginScenario("original");
            plugin.ScriptedReads.Enqueue("original");
            plugin.ScriptedReads.Enqueue(null);
            using var scenario = new CharacterIntegrationApplyScenario();

            plugin.Integration.ApplyOnFrameworkThread(scenario.Apply("desired"));
            var cleanup = await plugin.Integration.RestoreAsync(scenario.Cleanup(), default);

            Assert.True(cleanup.EffectCompleted);
            Assert.Equal(["desired", "original"], plugin.SetValues);
        }

        [Fact]
        public async Task Unreadable_current_state_retries_without_losing_the_receipt()
        {
            var plugin = new MoodlesPluginScenario("original");
            using var scenario = new CharacterIntegrationApplyScenario();
            plugin.Integration.ApplyOnFrameworkThread(scenario.Apply("desired"));
            plugin.ScriptedReads.Enqueue(null);

            var unreadable = await plugin.Integration.RestoreAsync(scenario.Cleanup(), default);
            var recovered = await plugin.Integration.RestoreAsync(scenario.Cleanup(), default);

            Assert.False(unreadable.IsSuccessful);
            Assert.True(recovered.EffectCompleted);
            Assert.Equal(["desired", "original"], plugin.SetValues);
        }

        [Theory]
        [InlineData(IpcConnectionState.MissingPlugin)]
        [InlineData(IpcConnectionState.PluginDisabled)]
        [InlineData(IpcConnectionState.NotReady)]
        public async Task Terminal_cleanup_can_drop_unavailable_state_that_pause_retains(IpcConnectionState unavailableState)
        {
            var plugin = new MoodlesPluginScenario("original");
            using var scenario = new CharacterIntegrationApplyScenario();
            plugin.Integration.ApplyOnFrameworkThread(scenario.Apply("desired"));
            plugin.ConnectionState = unavailableState;

            var pause = await plugin.Integration.RestoreAsync(
                scenario.Cleanup(PairCleanupMode.RevertAndRetainStructuralSources), default);
            var terminal = await plugin.Integration.RestoreAsync(scenario.Cleanup(), default);

            plugin.ConnectionState = IpcConnectionState.Available;
            var afterReturn = await plugin.Integration.RestoreAsync(scenario.Cleanup(), default);

            Assert.False(pause.IsSuccessful);
            Assert.True(terminal.IsSuccessful);
            Assert.False(afterReturn.EffectCompleted);
            Assert.Equal(["desired"], plugin.SetValues);
        }

        private sealed class MoodlesPluginScenario
        {
            public MoodlesPluginScenario(string? current)
            {
                Current = current;
                Integration = new MoodlesIntegration(new TestMoodlesCharacterIpc
                {
                    GetState = () => ConnectionState, GetStatus = Read, SetStatus = Set
                });
            }

            public MoodlesIntegration Integration { get; }

            public IpcConnectionState ConnectionState { get; set; } = IpcConnectionState.Available;

            public string? Current { get; set; }

            public Queue<string?> ScriptedReads { get; } = new();

            public Queue<bool> SetResults { get; } = new();

            public List<string> SetValues { get; } = [];

            public Func<string, string>? NormalizeSet { get; init; }

            public int ReadCalls { get; private set; }

            private string? Read(nint _)
            {
                ReadCalls++;
                return ScriptedReads.TryDequeue(out var scripted) ? scripted : Current;
            }

            private bool Set(nint _, string value)
            {
                SetValues.Add(value);
                if (SetResults.TryDequeue(out var accepted) && !accepted)
                {
                    return false;
                }

                Current = NormalizeSet?.Invoke(value) ?? value;
                return true;
            }
        }
    }
}