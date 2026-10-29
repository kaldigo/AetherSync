using LightlessSync.Utils;

namespace LightlessSync.WebAPI.SignalR
{
    internal static class ConnectionMaintenance
    {
        internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
        internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

        internal static Task RunAsync(Func<CancellationToken, Task> heartbeat, Func<CancellationToken, Task> refresh,
            CancellationToken lifetime, Action<Exception> onFailure, TimeProvider? timeProvider = null)
        {
            var clock = timeProvider ?? TimeProvider.System;
            return Task.WhenAll(RunPeriodicAsync(heartbeat, lifetime, onFailure, clock),
                RunPeriodicAsync(refresh, lifetime, onFailure, clock));
        }

        private static async Task RunPeriodicAsync(Func<CancellationToken, Task> operation,
            CancellationToken lifetime, Action<Exception> onFailure, TimeProvider clock)
        {
            using var timer = new PeriodicTimer(Interval, clock);
            try
            {
                while (await timer.WaitForNextTickAsync(lifetime).ConfigureAwait(false))
                {
                    using var timeout = new CancellationTokenSource(RequestTimeout, clock);
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, timeout.Token);
                    try
                    {
                        await operation(request.Token).WaitAndObserveAsync(request.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!lifetime.IsCancellationRequested)
                    {
                        onFailure(ex);
                    }
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                // normal session retirement
            }
        }
    }
}
