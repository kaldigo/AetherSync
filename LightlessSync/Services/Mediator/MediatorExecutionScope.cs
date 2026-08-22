namespace LightlessSync.Services.Mediator;

internal readonly record struct MediatorExecutionLifetime(object Capability);

/// <summary>
/// Used by <see cref="LightlessMediator"/> to drop queued messages after their
/// SignalR connection has been replaced or closed. The mediator captures the
/// guard when queueing a message and calls <see cref="TryRun"/> before delivery.
/// </summary>
internal interface IMediatorExecutionGuard
{
    MediatorExecutionLifetime Lifetime { get; }

    bool TryRun(Action action);
}

internal static class MediatorExecutionScope
{
    private sealed class RestoreScope(IMediatorExecutionGuard? previous) : IDisposable
    {
        private IMediatorExecutionGuard? _previous = previous;

        public void Dispose()
        {
            CurrentGuard.Value = _previous;
            _previous = null;
        }
    }

    private static readonly AsyncLocal<IMediatorExecutionGuard?> CurrentGuard = new();

    public static IMediatorExecutionGuard? Capture()
    {
        return CurrentGuard.Value;
    }

    public static IDisposable Enter(IMediatorExecutionGuard guard)
    {
        var previous = CurrentGuard.Value;
        CurrentGuard.Value = guard;
        return new RestoreScope(previous);
    }
}
