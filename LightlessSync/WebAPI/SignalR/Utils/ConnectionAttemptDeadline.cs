namespace LightlessSync.WebAPI.SignalR.Utils
{
    internal sealed class ConnectionAttemptDeadline : IDisposable
    {
        private readonly CancellationToken _lifecycleToken;
        private readonly CancellationTokenSource _attemptCts;

        public ConnectionAttemptDeadline(CancellationToken lifecycleToken, TimeSpan timeout)
        {
            _lifecycleToken = lifecycleToken;
            _attemptCts = CancellationTokenSource.CreateLinkedTokenSource(lifecycleToken);
            _attemptCts.CancelAfter(timeout);
        }

        public CancellationToken Token => _attemptCts.Token;

        public bool IsExpired => !_lifecycleToken.IsCancellationRequested && _attemptCts.IsCancellationRequested;

        public void Dispose()
        {
            _attemptCts.Dispose();
        }
    }
}