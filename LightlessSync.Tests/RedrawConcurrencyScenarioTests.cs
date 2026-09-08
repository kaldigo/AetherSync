using LightlessSync.Interop.Ipc;

namespace LightlessSync.Tests
{
    public sealed class RedrawConcurrencyScenarioTests
    {
        [Fact]
        public async Task Redraw_slot_limits_concurrent_operations_to_two()
        {
            var manager = new RedrawManager(null!, null!);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var twoEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var active = 0;
            var maximum = 0;

            async Task<bool> Operation(CancellationToken token)
            {
                var current = Interlocked.Increment(ref active);
                UpdateMaximum(ref maximum, current);
                if (current == 2)
                {
                    twoEntered.TrySetResult();
                }

                try
                {
                    await release.Task.WaitAsync(token);
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }

                return true;
            }

            var operations = Enumerable.Range(0, 3)
                .Select(_ => manager.RunWithRedrawSlotAsync(Operation, CancellationToken.None))
                .ToArray();

            await twoEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(2, Volatile.Read(ref active));
            Assert.Equal(2, Volatile.Read(ref maximum));

            release.TrySetResult();
            await Task.WhenAll(operations).WaitAsync(TimeSpan.FromSeconds(1));

            Assert.Equal(2, maximum);
        }

        private static void UpdateMaximum(ref int maximum, int candidate)
        {
            var observed = Volatile.Read(ref maximum);
            while (candidate > observed)
            {
                var prior = Interlocked.CompareExchange(ref maximum, candidate, observed);
                if (prior == observed)
                {
                    return;
                }

                observed = prior;
            }
        }
    }
}