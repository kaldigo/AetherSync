using LightlessSync.PlayerData.Pairs;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;

namespace LightlessSync.Tests
{
    public sealed class PairRuntimeDisposalScenarioTests
    {
        [Fact]
        public async Task Cleanup_batch_starts_every_retirement_before_waiting()
        {
            var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var starts = 0;
            Func<Task>[] cleanupStarts =
            [
                () =>
                {
                    Interlocked.Increment(ref starts);
                    return firstRelease.Task;
                },
                () =>
                {
                    Interlocked.Increment(ref starts);
                    return Task.CompletedTask;
                },
                () =>
                {
                    Interlocked.Increment(ref starts);
                    return Task.CompletedTask;
                }
            ];

            var cleanup = PairManager.StartAllRuntimeCleanupsAsync(cleanupStarts);

            Assert.Equal(3, Volatile.Read(ref starts));
            Assert.False(cleanup.IsCompleted);
            firstRelease.TrySetResult();
            await cleanup.WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task Shutdown_drains_every_admitted_cleanup_once()
        {
            using var service = CreateService();
            var started = new CountdownEvent(8);
            var release = Enumerable.Range(0, 8)
                .Select(static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                .ToArray();
            var executions = new ConcurrentDictionary<int, int>();

            var admitted = Enumerable.Range(0, 8)
                .Reverse()
                .Select(index => service.ScheduleAsync($"pair-{index}", $"ident-{index}", async _ =>
                {
                    executions.AddOrUpdate(index, 1, static (_, count) => count + 1);
                    started.Signal();
                    await release[index].Task.ConfigureAwait(false);
                }))
                .ToArray();

            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));

            var shutdown = service.ShutdownAsync();
            Assert.False(shutdown.IsCompleted);
            foreach (var completion in release.Reverse())
            {
                completion.TrySetResult();
            }

            await Task.WhenAll(admitted.Append(shutdown)).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(8, executions.Count);
            Assert.All(executions.Values, static count => Assert.Equal(1, count));
        }

        [Fact]
        public async Task Shutdown_is_idempotent_and_closes_admission()
        {
            using var service = CreateService();
            var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var cleanup = service.ScheduleAsync("pair", "ident", async _ =>
            {
                cleanupStarted.TrySetResult();
                await releaseCleanup.Task.ConfigureAwait(false);
            });
            await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var firstShutdown = service.ShutdownAsync();
            var secondShutdown = service.ShutdownAsync();
            var thirdShutdown = service.ShutdownAsync();
            Assert.Throws<InvalidOperationException>(() =>
            {
                _ = service.ScheduleAsync("late-pair", "late-ident", static _ => Task.CompletedTask);
            });

            releaseCleanup.TrySetResult();
            await Task.WhenAll(cleanup, firstShutdown, secondShutdown, thirdShutdown).WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task Cleanup_failure_is_contained_without_skipping_shutdown()
        {
            using var service = CreateService();
            var completed = new ConcurrentDictionary<string, int>();

            var failed = service.ScheduleAsync("failing-pair", "failing-ident",
                static _ => Task.FromException(new InvalidOperationException("expected")));
            var firstSucceeded = service.ScheduleAsync("healthy-pair-a", "healthy-ident-a", _ =>
            {
                completed.AddOrUpdate("healthy-pair-a", 1, static (_, count) => count + 1);
                return Task.CompletedTask;
            });
            var secondSucceeded = service.ScheduleAsync("healthy-pair-b", "healthy-ident-b", _ =>
            {
                completed.AddOrUpdate("healthy-pair-b", 1, static (_, count) => count + 1);
                return Task.CompletedTask;
            });

            await Assert.ThrowsAsync<InvalidOperationException>(() => failed);
            await Task.WhenAll(firstSucceeded, secondSucceeded, service.ShutdownAsync()).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, completed.Count);
            Assert.All(completed.Values, static count => Assert.Equal(1, count));
        }

        private static PairRuntimeDisposalService CreateService()
        {
            return new PairRuntimeDisposalService(NullLogger<PairRuntimeDisposalService>.Instance);
        }
    }
}