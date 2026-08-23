using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;

namespace LightlessSync.Tests
{
    public sealed class PairCleanupQuiescenceScenarioTests
    {
        [Fact]
        public async Task Cleanup_waits_for_every_admitted_mutation_before_reopening()
        {
            var gate = new PairCleanupQuiescenceGate();
            Assert.True(gate.TryEnter(out var playerMutation));
            Assert.True(gate.TryEnter(out var ownedMutation));

            using var cleanup = gate.Acquire();
            Assert.False(gate.TryEnter(out _));
            Assert.False(cleanup.Drain.IsCompleted);

            playerMutation.Dispose();
            Assert.False(cleanup.Drain.IsCompleted);

            ownedMutation.Dispose();
            await cleanup.Drain;

            Assert.True(cleanup.Release());
            Assert.True(gate.TryEnter(out var resumed));
            resumed.Dispose();
        }

        [Fact]
        public void Overlapping_cleanup_owners_reopen_only_after_the_last_release()
        {
            var gate = new PairCleanupQuiescenceGate();
            using var older = gate.Acquire();
            using var newer = gate.Acquire();

            Assert.False(older.Release());
            Assert.False(gate.TryEnter(out _));

            Assert.True(newer.Release());
            Assert.True(gate.TryEnter(out var admission));
            admission.Dispose();
        }

        [Fact]
        public async Task Terminal_cleanup_drains_active_work_and_never_reopens()
        {
            var gate = new PairCleanupQuiescenceGate();
            Assert.True(gate.TryEnter(out var mutation));

            var drain = gate.BeginTerminalQuiescence();
            Assert.False(gate.TryEnter(out _));
            Assert.False(drain.IsCompleted);

            mutation.Dispose();
            await drain;

            using var lateClosure = gate.Acquire();
            Assert.False(lateClosure.Release());
            Assert.False(gate.TryEnter(out _));
        }

        [Fact]
        public async Task Terminal_retirement_waits_for_mutations_and_pause_transition_before_local_disposal()
        {
            var gate = new PairCleanupQuiescenceGate();
            Assert.True(gate.TryEnter(out var mutation));
            var pauseTransition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var drain = PairHandler.WaitForTerminalMutationDrainAsync(gate.BeginTerminalQuiescence(), pauseTransition.Task);

            Assert.False(drain.IsCompleted);
            mutation.Dispose();
            Assert.False(drain.IsCompleted);
            pauseTransition.TrySetResult();
            await drain.WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task Canceled_pause_cleanup_cannot_continue_into_target_retirement()
        {
            using var cancellation = new CancellationTokenSource();
            var targetRetired = false;

            async Task PauseThenRetireAsync()
            {
                await PairHandler.RunPauseCleanupAsync(
                    _ => Task.CompletedTask,
                    _ =>
                    {
                        cancellation.Cancel();
                        return Task.FromResult<PairCleanupReport?>(null);
                    }, cancellation.Token);
                targetRetired = true;
            }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(PauseThenRetireAsync);
            Assert.False(targetRetired);
        }
    }
}
