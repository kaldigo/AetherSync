using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services.PairProcessing;

namespace LightlessSync.Tests
{
    public sealed class PairProcessingPermitQueueScenarioTests
    {
        [Fact]
        public void Configurable_pair_ceiling_allows_sixteen_with_one_cross_lane_slot()
        {
            var laneLimit = TransferConcurrencyLimits.ClampConcurrentPairApplications(16);

            Assert.Equal(16, laneLimit);
            Assert.Equal(16, TransferConcurrencyLimits.ClampConcurrentPairApplications(17));
            Assert.Equal(17, PairProcessingLimiter.GetCombinedLimit(laneLimit));
        }

        [Fact]
        public async Task Preparation_work_is_bounded_from_its_first_operation_until_completion()
        {
            using var queue = new PairProcessingPermitQueue(2, 3);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var twoStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var active = 0;
            var maximum = 0;

            async Task RunPreparationAsync()
            {
                await using var lease = await queue.AcquireAsync(PairProcessingWorkKind.Download, CancellationToken.None);
                var current = Interlocked.Increment(ref active);
                UpdateMaximum(ref maximum, current);
                if (current == 2)
                {
                    twoStarted.TrySetResult();
                }

                try
                {
                    await release.Task;
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            }

            var preparations = Enumerable.Range(0, 3).Select(_ => RunPreparationAsync()).ToArray();

            await twoStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
            var saturated = queue.GetSnapshot();
            Assert.Equal(2, saturated.ActiveDownloads);
            Assert.Equal(1, saturated.WaitingDownloads);
            Assert.Equal(2, Volatile.Read(ref active));

            release.TrySetResult();
            await Task.WhenAll(preparations).WaitAsync(TimeSpan.FromSeconds(1));

            Assert.Equal(2, maximum);
            Assert.Equal(0, queue.GetSnapshot().ActiveDownloads);
        }

        [Fact]
        public async Task Saturated_download_lane_leaves_the_extra_combined_slot_available_for_application()
        {
            using var queue = new PairProcessingPermitQueue(2, 3);
            var firstDownload = await queue.AcquireAsync(PairProcessingWorkKind.Download, CancellationToken.None);
            var secondDownload = await queue.AcquireAsync(PairProcessingWorkKind.Download, CancellationToken.None);

            try
            {
                var application = await queue.AcquireAsync(PairProcessingWorkKind.Application, CancellationToken.None)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(1));

                try
                {
                    var blockedDownload = queue.AcquireAsync(PairProcessingWorkKind.Download, CancellationToken.None)
                        .AsTask();
                    Assert.False(blockedDownload.IsCompleted);

                    await firstDownload.DisposeAsync();
                    var admittedDownload = await blockedDownload.WaitAsync(TimeSpan.FromSeconds(1));
                    await admittedDownload.DisposeAsync();
                }
                finally
                {
                    await application.DisposeAsync();
                }
            }
            finally
            {
                await firstDownload.DisposeAsync();
                await secondDownload.DisposeAsync();
            }
        }

        [Fact]
        public async Task Canceled_waiters_do_not_consume_permits_or_block_surviving_waiters()
        {
            using var queue = new PairProcessingPermitQueue(1, 2);
            var activeDownload = await queue.AcquireAsync(PairProcessingWorkKind.Download, CancellationToken.None);
            using var firstCancellation = new CancellationTokenSource();
            using var thirdCancellation = new CancellationTokenSource();
            var canceledFirst = queue.AcquireAsync(PairProcessingWorkKind.Download, firstCancellation.Token).AsTask();
            var survivingMiddle = queue.AcquireAsync(PairProcessingWorkKind.Download, CancellationToken.None).AsTask();
            var canceledThird = queue.AcquireAsync(PairProcessingWorkKind.Download, thirdCancellation.Token).AsTask();

            firstCancellation.Cancel();
            thirdCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledFirst);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledThird);
            Assert.False(survivingMiddle.IsCompleted);

            await activeDownload.DisposeAsync();
            var admittedMiddle = await survivingMiddle.WaitAsync(TimeSpan.FromSeconds(1));
            await admittedMiddle.DisposeAsync();

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var laterDownload = await queue.AcquireAsync(PairProcessingWorkKind.Download, CancellationToken.None)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(1));
                await laterDownload.DisposeAsync();
            }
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