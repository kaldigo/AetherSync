using LightlessSync.API.Data.Enum;
using LightlessSync.Services.Mediator;
using LightlessObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> routes owned object updates and binding events to the per kind handlers </summary>
internal sealed class PairOwnedObjectSyncCoordinator(
    IReadOnlyDictionary<LightlessObjectKind, PairOwnedObjectHandler> handlers,
    Func<bool> isVisible,
    Func<bool> isPaused,
    Func<bool> hasPlayerAddress) : IDisposable
{
    public void Dispose()
        => ForEachHandler(static handler => handler.Dispose());

    public void Reset()
        => ForEachHandler(static handler => handler.Reset());

    public void ClearRetainedState()
        => ForEachHandler(static handler => handler.ClearRetainedState());

    public Task StopOperationsAsync(CancellationToken token)
        => Task.WhenAll(handlers.Values.Select(handler => handler.StopOperationsAsync(token)));

    public void AppendCleanupKinds(HashSet<LightlessObjectKind> kinds)
        => ForEachHandler(handler => handler.AppendCleanupKinds(kinds));

    public List<Guid> SnapshotCustomizeIds()
    {
        var customizeIds = new List<Guid>(handlers.Count);
        ForEachHandler(handler => handler.TryAppendCustomizeId(customizeIds));
        return customizeIds;
    }

    public List<PairOwnedObjectCleanupSnapshot> SnapshotCleanupStates()
    {
        var snapshots = new List<PairOwnedObjectCleanupSnapshot>(handlers.Count);
        foreach (var handler in handlers.Values)
        {
            var snapshot = handler.CaptureCleanupSnapshot();
            if (snapshot.HasWork)
            {
                snapshots.Add(snapshot);
            }
        }

        return snapshots;
    }

    public async Task<(bool Success, ushort ObjectIndex)> TryGetRenderedObjectIndexAsync(LightlessObjectKind kind)
    {
        if (TryGetHandler(kind, out var handler))
        {
            return await handler.TryGetRenderedObjectIndexAsync().ConfigureAwait(false);
        }

        return (false, 0);
    }

    public Task RevertCustomizationAsync(LightlessObjectKind kind, Guid applicationId, CancellationToken token)
    {
        if (TryGetHandler(kind, out var handler))
        {
            return handler.RevertCustomizationAsync(applicationId, token);
        }

        return Task.CompletedTask;
    }

    public Task RedrawIfRenderedAsync(LightlessObjectKind kind, Guid applicationId, CancellationToken token)
    {
        if (TryGetHandler(kind, out var handler))
        {
            return handler.RedrawIfRenderedAsync(applicationId, token);
        }

        return Task.CompletedTask;
    }

    public void ApplyInboundUpdate(PairInboundUpdate inboundUpdate)
    {
        List<(PairOwnedObjectHandler Handler, PairApplyObjectChanges Changes)>? changedHandlers = null;
        if (inboundUpdate.CharacterData is not null)
        {
            foreach (var handler in handlers.Values)
            {
                TrackChangedHandler(handler, handler.ApplyInboundUpdate(inboundUpdate), ref changedHandlers);
            }
        }
        else if (inboundUpdate.DeltaState is { IsEmpty: false } deltaState)
        {
            foreach (var objectKind in deltaState.GlamourerData.Keys)
            {
                TryApplyDeltaHandler(objectKind, deltaState, ref changedHandlers);
            }

            foreach (var objectKind in deltaState.CustomizePlusData.Keys)
            {
                TryApplyDeltaHandler(objectKind, deltaState, ref changedHandlers);
            }
        }

        if (!CanNotify() || changedHandlers is null)
        {
            return;
        }

        foreach (var (handler, changedVisuals) in changedHandlers)
        {
            handler.RequestApplyIfRendered(changedVisuals.Has(PlayerChanges.Glamourer));
        }
    }

    public void RequestReapply()
    {
        if (!CanNotify())
        {
            return;
        }

        foreach (var handler in handlers.Values)
        {
            handler.RequestReapply();
        }
    }

    public void RequestBindCurrentAddress()
    {
        if (!CanNotify())
        {
            return;
        }

        foreach (var handler in handlers.Values)
        {
            handler.RequestBindCurrentAddress();
        }
    }

    public void RequestBootstrap()
    {
        if (!CanNotify())
        {
            return;
        }

        foreach (var handler in handlers.Values)
        {
            handler.RequestBootstrap();
        }
    }

    public void HandleOwnedSlotChanged(OwnedObjectSlotChangedMessage msg)
    {
        if (!TryGetHandler(msg.OwnedKind, out var handler))
        {
            return;
        }

        handler.HandleSlotChanged(
            msg.PreviousAddress,
            msg.PreviousObjectIndex,
            msg.CurrentAddress,
            msg.CurrentObjectIndex);
    }

    private bool CanNotify()
        => isVisible() && !isPaused() && hasPlayerAddress();

    private bool TryGetHandler(LightlessObjectKind kind, out PairOwnedObjectHandler handler)
        => handlers.TryGetValue(kind, out handler!);

    private void TryApplyDeltaHandler(
        LightlessObjectKind kind,
        PairInboundDeltaState deltaState,
        ref List<(PairOwnedObjectHandler Handler, PairApplyObjectChanges Changes)>? changedHandlers)
    {
        if (!TryGetHandler(kind, out var handler))
        {
            return;
        }

        TrackChangedHandler(handler, handler.ApplyDelta(deltaState), ref changedHandlers);
    }

    private static void TrackChangedHandler(
        PairOwnedObjectHandler handler,
        PairApplyObjectChanges changedVisuals,
        ref List<(PairOwnedObjectHandler Handler, PairApplyObjectChanges Changes)>? changedHandlers)
    {
        if (changedVisuals == PairApplyObjectChanges.None)
        {
            return;
        }

        changedHandlers ??= new List<(PairOwnedObjectHandler Handler, PairApplyObjectChanges Changes)>(4);
        for (var i = 0; i < changedHandlers.Count; i++)
        {
            if (!ReferenceEquals(changedHandlers[i].Handler, handler))
            {
                continue;
            }

            changedHandlers[i] = (handler, changedHandlers[i].Changes | changedVisuals);
            return;
        }

        changedHandlers.Add((handler, changedVisuals));
    }

    private void ForEachHandler(Action<PairOwnedObjectHandler> action)
    {
        foreach (var handler in handlers.Values)
        {
            action(handler);
        }
    }
}
