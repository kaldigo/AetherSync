using LightlessSync.PlayerData.Services;

namespace LightlessSync.Tests
{
    public sealed class LocalCaptureActorWorkerScenarioTests
    {
        [Fact]
        public async Task Multiple_idle_signals_produce_one_advance()
        {
            var calls = 0;
            var advanced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new LocalCaptureActorWorker(_ =>
            {
                Interlocked.Increment(ref calls);
                advanced.TrySetResult();
                return Task.FromResult<DateTimeOffset?>(null);
            });
            worker.Signal();
            worker.Signal();
            worker.Signal();

            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var run = Task.Run(() => worker.RunAsync(cancellation.Token));
            await advanced.Task.WaitAsync(TimeSpan.FromSeconds(1));

            worker.Complete();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(1, Volatile.Read(ref calls));
        }

        [Fact]
        public async Task Deadline_rechecks_work_without_another_signal()
        {
            var calls = 0;
            var secondAdvance = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new LocalCaptureActorWorker(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    return Task.FromResult<DateTimeOffset?>(DateTimeOffset.UtcNow.AddMilliseconds(30));
                }

                secondAdvance.TrySetResult();
                return Task.FromResult<DateTimeOffset?>(null);
            });

            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var run = Task.Run(() => worker.RunAsync(cancellation.Token));
            worker.Signal();

            await secondAdvance.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(2, Volatile.Read(ref calls));
            worker.Complete();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }

        [Fact]
        public async Task New_signal_preempts_a_future_deadline()
        {
            var firstAdvance = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondAdvance = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            var worker = new LocalCaptureActorWorker(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    firstAdvance.TrySetResult();
                    return Task.FromResult<DateTimeOffset?>(DateTimeOffset.UtcNow.AddMinutes(1));
                }

                secondAdvance.TrySetResult();
                return Task.FromResult<DateTimeOffset?>(null);
            });

            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var run = Task.Run(() => worker.RunAsync(cancellation.Token));
            worker.Signal();
            await firstAdvance.Task.WaitAsync(TimeSpan.FromSeconds(1));

            worker.Signal();

            await secondAdvance.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(2, Volatile.Read(ref calls));
            worker.Complete();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }

        [Fact]
        public async Task Signal_arriving_during_active_work_is_retained_for_the_follow_up()
        {
            var active = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var followUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            var worker = new LocalCaptureActorWorker(async cancellationToken =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    active.TrySetResult();
                    await release.Task.WaitAsync(cancellationToken);
                    return null;
                }

                followUp.TrySetResult();
                return null;
            });

            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var run = Task.Run(() => worker.RunAsync(cancellation.Token));
            worker.Signal();
            await active.Task.WaitAsync(TimeSpan.FromSeconds(1));

            worker.Signal();
            release.TrySetResult();

            await followUp.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(2, Volatile.Read(ref calls));
            worker.Complete();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }
}