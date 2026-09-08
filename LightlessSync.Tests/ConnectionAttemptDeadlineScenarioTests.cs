using LightlessSync.WebAPI.SignalR.Utils;

namespace LightlessSync.Tests
{
    public sealed class ConnectionAttemptDeadlineScenarioTests
    {
        [Fact]
        public async Task Deadline_expiry_is_distinct_from_lifecycle_cancellation()
        {
            using var deadline = new ConnectionAttemptDeadline(CancellationToken.None, TimeSpan.Zero);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token));

            Assert.True(deadline.IsExpired);
        }

        [Fact]
        public async Task Lifecycle_cancellation_is_not_reported_as_attempt_timeout()
        {
            using var lifecycle = new CancellationTokenSource();
            using var deadline = new ConnectionAttemptDeadline(lifecycle.Token, TimeSpan.FromMinutes(1));

            lifecycle.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token));

            Assert.False(deadline.IsExpired);
        }
    }
}