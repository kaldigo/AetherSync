using LightlessSync.API.Data;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> pair apply queue implementation </summary>
internal sealed class PairApplyQueue(
    ILogger logger,
    Func<string> ident,
    Action ensureInitialized,
    Func<bool> isPaused,
    Func<bool> blockApplyData,
    Action requestDeferredVisibleReplay,
    Func<PairInboundUpdateType, PairApplyIntent, IReadOnlyList<PairInboundDeltaHint>?, PairInboundUpdate?> buildLastReceivedInboundUpdate,
    Action<PairInboundUpdate> syncOwnedObjectInboundUpdate,
    Func<bool> isVisible,
    Func<bool> shouldDeferVisibleApply,
    Action<CharacterData> cacheSanitizedData,
    Action<Guid, PairInboundUpdate, IReadOnlyList<PairInboundDeltaHint>?> applyCharacterData,
    Action<CharacterData> loadCachedCharacterData)
{
    private static TaskCompletionSource<bool> CreateIdleStateChangeSource()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TaskCompletionSource<bool> _idleStateChanged = CreateIdleStateChangeSource();

    public void SignalIdleStateChanged()
    {
        var previous = Interlocked.Exchange(ref _idleStateChanged, CreateIdleStateChangeSource());
        previous.TrySetResult(true);
    }

    private Task WaitForIdleStateChangeAsync(CancellationToken token)
        => _idleStateChanged.Task.WaitAsync(token);

    public async Task WaitForTaskOrIdleStateChangeAsync(Task task, CancellationToken token)
    {
        if (task.IsCompleted)
        {
            return;
        }

        await Task.WhenAny(task, WaitForIdleStateChangeAsync(token)).WaitAsync(token).ConfigureAwait(false);
    }

    public void ApplyLastReceivedData(PairInboundUpdateType inboundType, PairApplyIntent intent, IReadOnlyList<PairInboundDeltaHint>? deltaHints = null)
    {
        if (!CanApply())
            return;

        var inboundUpdate = buildLastReceivedInboundUpdate(inboundType, intent, deltaHints);
        if (inboundUpdate is null)
        {
            return;
        }

        DispatchIfNotPaused(inboundUpdate.Value, deltaHints, "Permissions paused for {Ident}, skipping reapply");
    }

    public void ApplyInboundUpdate(PairInboundUpdate inboundUpdate, IReadOnlyList<PairInboundDeltaHint>? deltaHints = null)
    {
        if (!CanApply())
            return;

        DispatchIfNotPaused(inboundUpdate, deltaHints, "Permissions paused for {Ident}, skipping apply");
    }

    private bool CanApply()
    {
        if (blockApplyData())
            return false;

        ensureInitialized();
        return true;
    }

    private void DispatchIfNotPaused(PairInboundUpdate inboundUpdate, IReadOnlyList<PairInboundDeltaHint>? deltaHints, string pausedMessage)
    {
        syncOwnedObjectInboundUpdate(inboundUpdate);

        if (isPaused())
        {
            requestDeferredVisibleReplay();
            logger.LogTrace(pausedMessage, ident());
            return;
        }

        DispatchInboundUpdate(inboundUpdate, deltaHints);
    }

    private void DispatchInboundUpdate(PairInboundUpdate inboundUpdate, IReadOnlyList<PairInboundDeltaHint>? deltaHints = null)
    {
        if (!isVisible() || shouldDeferVisibleApply())
        {
            if (inboundUpdate.CharacterData is not null)
            {
                logger.LogTrace(
                    !isVisible()
                        ? "Handler for {Ident} not visible, caching sanitized data for later"
                        : "Handler for {Ident} deferring visible apply, caching sanitized data for later",
                    ident());
                cacheSanitizedData(inboundUpdate.CharacterData);
            }
            else
            {
                logger.LogTrace(
                    !isVisible()
                        ? "Handler for {Ident} not visible, keeping typed delta state for later"
                        : "Handler for {Ident} deferring visible apply, keeping typed delta state for later",
                    ident());
            }

            requestDeferredVisibleReplay();
            return;
        }

        applyCharacterData(Guid.NewGuid(), inboundUpdate, deltaHints);
    }

    public void LoadCachedCharacterData(CharacterData data)
        => loadCachedCharacterData(data);
}
