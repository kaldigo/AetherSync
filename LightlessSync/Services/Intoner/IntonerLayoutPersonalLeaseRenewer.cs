using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Intoner
{
    internal sealed class IntonerLayoutPersonalLeaseRenewer(
        ILogger<IntonerLayoutPersonalLeaseRenewer> logger,
        ApiConnectionSessionSource sessionSource,
        ApiController apiController,
        IntonerLayoutSnapshotClient snapshotClient) : BackgroundService
    {
        private static readonly TimeSpan RenewalInterval = TimeSpan.FromHours(6);
        private static readonly TimeSpan FailureRetryInterval = TimeSpan.FromMinutes(5);

        private readonly IApiConnectionSessionSource _sessionSource = sessionSource;
        private readonly Lock _sessionLock = new();
        private TaskCompletionSource _sessionChanged = NewSessionChangedSource();
        private ApiConnectionSession? _session;

        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            await base.StartAsync(cancellationToken).ConfigureAwait(false);
            _sessionSource.Subscribe(OnSessionChanged);
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            _sessionSource.Unsubscribe(OnSessionChanged);
            OnSessionChanged(null);
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    ApiConnectionSession? session;
                    Task sessionChanged;
                    lock (_sessionLock)
                    {
                        session = _session;
                        sessionChanged = _sessionChanged.Task;
                    }

                    if (session is null || snapshotClient.GetUnavailableReason(session) is not null)
                    {
                        await WaitForSessionChangeAsync(sessionChanged, Timeout.InfiniteTimeSpan, stoppingToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    var delay = RenewalInterval;
                    try
                    {
                        await apiController.RenewIntonerLayoutPersonalLeaseAsync(session, stoppingToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested &&
                                                             (session.Lifetime.IsCancellationRequested ||
                                                              snapshotClient.GetUnavailableReason(session) is not null))
                    {
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException ||
                                                      !stoppingToken.IsCancellationRequested)
                    {
                        delay = FailureRetryInterval;
                        logger.LogWarning(exception, "Could not renew the personal Intoner layout lease");
                    }

                    await WaitForSessionChangeAsync(sessionChanged, delay, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
        }

        private void OnSessionChanged(ApiConnectionSession? session)
        {
            TaskCompletionSource changed;
            lock (_sessionLock)
            {
                _session = session;
                changed = _sessionChanged;
                _sessionChanged = NewSessionChangedSource();
            }

            changed.TrySetResult();
        }

        private static async Task WaitForSessionChangeAsync(Task sessionChanged, TimeSpan timeout, CancellationToken token)
        {
            try
            {
                await sessionChanged.WaitAsync(timeout, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        private static TaskCompletionSource NewSessionChangedSource()
        {
            return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}