using LightlessSync.API.Data.Enum;
using LightlessSync.Services.Mediator;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Routes owned-object updates and binding events to each kind's handler.</summary>
internal sealed class PairOwnedObjectSyncCoordinator(IReadOnlyDictionary<ObjectKind, PairOwnedObjectHandler> handlers,
    Func<bool>? isDesiredPublicationBlocked = null)
    : IDisposable
{
    public void Dispose()
    {
        ForEachHandler(static handler => handler.Dispose());
    }

    public async Task CleanupCurrentBindingsAsync(string reason, CancellationToken cancellationToken)
    {
        foreach (var handler in handlers.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = await handler.CleanupCurrentBindingAsync(reason, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RetireAsync(string reason, bool restoreExternalState, CancellationToken cancellationToken)
    {
        foreach (var handler in handlers.Values)
        {
            await handler.RetireAsync(reason, restoreExternalState, cancellationToken).ConfigureAwait(false);
        }
    }

    public void Reset()
    {
        ForEachHandler(static handler => handler.Reset());
    }

    public void InvalidateRemoteBaseline()
    {
        ForEachHandler(static handler => handler.InvalidateRemoteBaseline());
    }

    public void UpdateParentState(PairOwnedObjectParentState state)
    {
        ForEachHandler(handler => handler.UpdateParentState(state));
    }

    public Task RedrawIfRenderedAsync(ObjectKind kind, Guid applicationId, CancellationToken token)
    {
        return handlers.TryGetValue(kind, out var handler)
            ? handler.RedrawIfRenderedAsync(applicationId, token)
            : Task.CompletedTask;
    }

    public async Task RedrawRenderedForStructuralCleanupAsync(Guid applicationId, CancellationToken cancellationToken)
    {
        foreach (var handler in handlers.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await handler.RedrawCurrentTargetForStructuralCleanupAsync(applicationId, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public void ApplyDesired(PairEffectiveDesiredState desired, bool forceReplay = false)
    {
        if (isDesiredPublicationBlocked?.Invoke() == true)
        {
            return;
        }

        foreach (var handler in handlers.Values)
        {
            handler.ApplyDesiredPatch(desired.Patch, forceReplay);
        }
    }

    public void RequestPluginReady(PairChangeType types)
    {
        ForEachHandler(handler => handler.RequestPluginReady(types));
    }

    public void RequestBootstrap()
    {
        ForEachHandler(static handler => handler.RequestBootstrap());
    }

    public void HandleOwnedSlotChanged(OwnedObjectSlotChangedMessage msg)
    {
        if (!handlers.TryGetValue(msg.OwnedKind, out var handler))
        {
            return;
        }

        handler.HandleSlotChanged(msg);
    }

    private void ForEachHandler(Action<PairOwnedObjectHandler> action)
    {
        foreach (var handler in handlers.Values)
        {
            action(handler);
        }
    }
}
