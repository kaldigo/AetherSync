using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc.Framework;

public enum IpcConnectionState
{
    Unknown = 0,
    MissingPlugin = 1,
    VersionMismatch = 2,
    PluginDisabled = 3,
    NotReady = 4,
    Available = 5,
    Error = 6,
}

internal sealed class OptionalPluginUnavailableForCaptureException(
    string pluginName,
    IpcConnectionState state,
    Exception? innerException = null)
    : InvalidOperationException($"{pluginName} is unavailable for capture ({state}); preserve its last value.",
        innerException)
{
    public IpcConnectionState State { get; } = state;
}

public sealed record IpcServiceDescriptor(string InternalName, string DisplayName, Version MinimumVersion);

public interface IIpcService : IDisposable
{
    IpcServiceDescriptor Descriptor { get; }
    IpcConnectionState State { get; }
    bool APIAvailable { get; }
    void CheckAPI();
    void CheckPluginState();
}

public abstract class IpcInteropBase(ILogger logger) : IDisposable
{
    protected ILogger Logger { get; } = logger;

    protected IpcConnectionState State { get; private set; } = IpcConnectionState.Unknown;

    protected bool IsAvailable => State == IpcConnectionState.Available;

    public void OnConnectionStateChanged(IpcConnectionState state)
    {
        if (State == state)
        {
            return;
        }

        var previous = State;
        State = state;
        HandleStateChange(previous, state);
    }

    protected abstract void HandleStateChange(IpcConnectionState previous, IpcConnectionState current);

    public virtual void Dispose() { }
}

public abstract class IpcServiceBase(
    ILogger logger,
    LightlessMediator mediator,
    IDalamudPluginInterface pluginInterface,
    IpcServiceDescriptor descriptor) : DisposableMediatorSubscriberBase(logger, mediator), IIpcService
{
    private readonly List<IpcInteropBase> _interops = new();
    private readonly List<Action> _disposeActions = new();

    public IpcServiceDescriptor Descriptor { get; } = descriptor;

    public IpcConnectionState State { get; private set; } = IpcConnectionState.Unknown;

    public bool APIAvailable => State == IpcConnectionState.Available;

    private void EnsureCaptureAvailable()
    {
        var state = State;
        if (state == IpcConnectionState.Available)
        {
            return;
        }

        throw new OptionalPluginUnavailableForCaptureException(Descriptor.DisplayName, state);
    }

    protected T CaptureAuthoritative<T>(Func<T> capture)
    {
        EnsureCaptureAvailable();
        try
        {
            return capture();
        }
        catch (Exception exception)
        {
            ThrowIfCaptureBecameUnavailable(exception);
            throw;
        }
    }

    protected async Task<T> CaptureAuthoritativeAsync<T>(Func<Task<T>> capture)
    {
        EnsureCaptureAvailable();
        try
        {
            return await capture().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            ThrowIfCaptureBecameUnavailable(exception);
            throw;
        }
    }

    private void ThrowIfCaptureBecameUnavailable(Exception captureFailure)
    {
        if (captureFailure is OperationCanceledException or OptionalPluginUnavailableForCaptureException)
        {
            return;
        }

        CheckAPI();
        if (State != IpcConnectionState.Available)
        {
            throw new OptionalPluginUnavailableForCaptureException(Descriptor.DisplayName, State, captureFailure);
        }
    }

    public virtual void CheckAPI()
    {
        UpdateState(EvaluateState());
    }

    public virtual void CheckPluginState()
    {
        var pluginState = EvaluatePluginState();
        if (pluginState != IpcConnectionState.Available)
        {
            UpdateState(pluginState);
        }
        else if (State != IpcConnectionState.Available)
        {
            CheckAPI();
        }
    }

    protected virtual IpcConnectionState EvaluateState()
    {
        return EvaluatePluginState();
    }

    protected IpcConnectionState EvaluateAvailableState(Func<IpcConnectionState> evaluatePluginApi)
    {
        var state = EvaluatePluginState();
        if (state != IpcConnectionState.Available)
        {
            return state;
        }

        try
        {
            return evaluatePluginApi();
        }
        catch (Exception exception)
        {
            Logger.LogDebug(exception, "Failed to query {Service} IPC API state", Descriptor.DisplayName);
            return IpcConnectionState.Error;
        }
    }

    protected virtual IpcConnectionState EvaluatePluginState()
    {
        try
        {
            var plugin = pluginInterface.InstalledPlugins.Where(p =>
                    string.Equals(p.InternalName, Descriptor.InternalName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.IsLoaded)
                .FirstOrDefault();

            return plugin switch
            {
                null => IpcConnectionState.MissingPlugin,
                _ when plugin.Version < Descriptor.MinimumVersion => IpcConnectionState.VersionMismatch,
                { IsLoaded: false } => IpcConnectionState.PluginDisabled,
                _ => IpcConnectionState.Available
            };
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to evaluate IPC state for {Service}", Descriptor.DisplayName);
            return IpcConnectionState.Error;
        }
    }

    protected T CallIpcOr<T>(Func<T> call, T fallback, string failureMessage, params object?[] messageArguments)
    {
        if (!APIAvailable)
        {
            return fallback;
        }

        try
        {
            return call();
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, failureMessage, messageArguments);
            return fallback;
        }
    }

    protected void SubscribeIpc<TResult>(ICallGateSubscriber<TResult> subscriber, Action handler)
    {
        SubscribeIpc(() => subscriber.Subscribe(handler), () => subscriber.Unsubscribe(handler));
    }

    protected void SubscribeIpc<T, TResult>(ICallGateSubscriber<T, TResult> subscriber, Action<T> handler)
    {
        SubscribeIpc(() => subscriber.Subscribe(handler), () => subscriber.Unsubscribe(handler));
    }

    protected void SubscribeIpc<T1, T2, TResult>(ICallGateSubscriber<T1, T2, TResult> subscriber, Action<T1, T2> handler)
    {
        SubscribeIpc(() => subscriber.Subscribe(handler), () => subscriber.Unsubscribe(handler));
    }

    private void SubscribeIpc(Action subscribe, Action unsubscribe)
    {
        subscribe();
        DisposeWithService(unsubscribe);
    }

    protected void DisposeWithService(Action dispose)
    {
        _disposeActions.Add(dispose);
    }

    protected TInterop RegisterInterop<TInterop>(TInterop interop) where TInterop : IpcInteropBase
    {
        _interops.Add(interop);
        interop.OnConnectionStateChanged(State);
        return interop;
    }

    protected void SetConnectionState(IpcConnectionState newState)
    {
        UpdateState(newState);
    }

    private void UpdateState(IpcConnectionState newState)
    {
        if (State == newState)
        {
            return;
        }

        var previous = State;
        State = newState;
        OnConnectionStateChanged(previous, newState);

        foreach (var interop in _interops)
        {
            interop.OnConnectionStateChanged(newState);
        }
    }

    protected virtual void OnConnectionStateChanged(IpcConnectionState previous, IpcConnectionState current)
    {
        Logger.LogTrace("{Service} IPC state transitioned from {Previous} to {Current}", Descriptor.DisplayName, previous,
            current);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (!disposing)
        {
            return;
        }

        for (var i = _interops.Count - 1; i >= 0; --i)
        {
            _interops[i].Dispose();
        }

        _interops.Clear();
        foreach (var dispose in _disposeActions)
        {
            dispose();
        }

        _disposeActions.Clear();
    }
}
