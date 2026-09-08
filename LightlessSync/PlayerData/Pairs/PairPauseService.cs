using System.Collections.Concurrent;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

public sealed class PairPauseService
{
    private readonly Func<string, Pair?> _resolvePair;
    private readonly ConcurrentDictionary<string, PendingPauseRequest> _pendingLocalRequests = new(StringComparer.Ordinal);
    private readonly ILogger<PairPauseService> _logger;
    private static readonly TimeSpan PendingRequestTimeout = TimeSpan.FromSeconds(20);

    public PairPauseService(
        ILogger<PairPauseService> logger, PairManager pairManager) : this(logger, pairManager.GetPairByUID)
    {
    }

    internal PairPauseService(ILogger<PairPauseService> logger, Func<string, Pair?> resolvePair)
    {
        _logger = logger;
        _resolvePair = resolvePair;
    }

    public bool TryTrackPauseRequest(string uid, bool requestedPaused)
    {
        var pair = _resolvePair(uid);
        if (pair is null)
        {
            return false;
        }

        if (TryGetPendingLocalRequest(uid, out var expectedPaused))
        {
            if (expectedPaused == requestedPaused)
            {
                return false;
            }
        }
        else if (pair.UserPair.OwnPermissions.IsPaused() == requestedPaused)
        {
            return false;
        }

        var pendingRequest = new PendingPauseRequest(requestedPaused, DateTime.UtcNow.Add(PendingRequestTimeout));
        _pendingLocalRequests.AddOrUpdate(uid, pendingRequest, (_, previous) =>
        {
            previous.Complete(false);
            return pendingRequest;
        });
        _ = ExpirePauseRequestAsync(uid, pendingRequest);
        _ = pair.SetRuntimePaused(pair.IsEffectivelyPausedWithOwnPaused(requestedPaused));

        if (_logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace("Tracked pause request for {Uid}: {Paused}", uid, requestedPaused);
        }

        return true;
    }

    public void CancelPauseRequest(string uid)
    {
        if (_pendingLocalRequests.TryRemove(uid, out var pendingRequest))
        {
            pendingRequest.Complete(false);
        }
        ReconcileRuntimePaused(uid);
    }

    /// <summary>
    /// Records a pause value after PairManager applies the server callback. A
    /// successful request alone does not confirm the pause, so a pause cycle waits
    /// for this callback before requesting unpause.
    /// </summary>
    public void ObserveConfirmedOwnPauseState(string uid, bool paused)
    {
        if (!_pendingLocalRequests.TryGetValue(uid, out var pendingRequest) || pendingRequest.ExpectedPaused != paused)
        {
            return;
        }

        ICollection<KeyValuePair<string, PendingPauseRequest>> pendingRequests = _pendingLocalRequests;
        if (pendingRequests.Remove(new KeyValuePair<string, PendingPauseRequest>(uid, pendingRequest)))
        {
            pendingRequest.Complete(true);
        }
    }

    internal async Task<PairPauseCycleResult> CyclePauseAsync(string uid,
        Func<bool, CancellationToken, Task<bool>> requestPauseState, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(uid);
        ArgumentNullException.ThrowIfNull(requestPauseState);

        try
        {
            if (_resolvePair(uid) is null)
            {
                return PairPauseCycleResult.PairMissing;
            }

            if (!await requestPauseState(true, cancellationToken).ConfigureAwait(false))
            {
                return PairPauseCycleResult.PauseRequestFailed;
            }

            if (!await WaitForConfirmedPauseStateAsync(uid, true, cancellationToken).ConfigureAwait(false))
            {
                // The server may have accepted the pause even if its callback was
                // lost. Request unpause on the same connection, but report that the
                // pause was never confirmed.
                _ = await requestPauseState(false, cancellationToken).ConfigureAwait(false);
                return PairPauseCycleResult.PauseNotConfirmed;
            }

            if (!await requestPauseState(false, cancellationToken).ConfigureAwait(false))
            {
                return PairPauseCycleResult.UnpauseRequestFailed;
            }

            return await WaitForConfirmedPauseStateAsync(uid, false, cancellationToken).ConfigureAwait(false)
                ? PairPauseCycleResult.Completed
                : PairPauseCycleResult.UnpauseNotConfirmed;
        }
        catch (OperationCanceledException)
        {
            CancelPauseRequest(uid);
            throw;
        }
    }

    public UserPermissions ReconcileSelfPermissionUpdate(string uid, UserPermissions incomingPermissions, UserPermissions currentPermissions)
    {
        if (!TryGetPendingLocalRequest(uid, out var expectedPaused))
        {
            return incomingPermissions;
        }

        if (incomingPermissions.IsPaused() == expectedPaused)
        {
            return incomingPermissions;
        }

        if (_logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace(
                "Preserving current pause state for {Uid}: incoming {Incoming} (expecting {Expected})",
                uid,
                incomingPermissions.IsPaused(),
                expectedPaused);
        }

        var reconciledPermissions = incomingPermissions;
        reconciledPermissions.SetPaused(currentPermissions.IsPaused());
        return reconciledPermissions;
    }

    private bool TryGetPendingLocalRequest(string uid, out bool expectedPaused)
    {
        expectedPaused = false;
        if (!_pendingLocalRequests.TryGetValue(uid, out var pendingRequest))
        {
            return false;
        }

        if (pendingRequest.ExpiresAt <= DateTime.UtcNow)
        {
            ICollection<KeyValuePair<string, PendingPauseRequest>> pendingRequests = _pendingLocalRequests;
            if (pendingRequests.Remove(new KeyValuePair<string, PendingPauseRequest>(uid, pendingRequest)))
            {
                pendingRequest.Complete(false);
                _logger.LogDebug("Pending pause request for {Uid} expired after {TimeoutSeconds}s", uid,
                    PendingRequestTimeout.TotalSeconds);
                ReconcileRuntimePaused(uid);
            }
            return false;
        }

        expectedPaused = pendingRequest.ExpectedPaused;
        return true;
    }

    private void ReconcileRuntimePaused(string uid)
    {
        var pair = _resolvePair(uid);
        if (pair is not null)
        {
            _ = pair.SetRuntimePaused(pair.IsEffectivelyPaused);
        }
    }

    private async Task<bool> WaitForConfirmedPauseStateAsync(string uid, bool expectedPaused,
        CancellationToken cancellationToken)
    {
        if (_resolvePair(uid)?.UserPair.OwnPermissions.IsPaused() == expectedPaused)
        {
            ObserveConfirmedOwnPauseState(uid, expectedPaused);
            return true;
        }

        if (!_pendingLocalRequests.TryGetValue(uid, out var pendingRequest) ||
            pendingRequest.ExpectedPaused != expectedPaused)
        {
            return false;
        }

        try
        {
            return await pendingRequest.Confirmation.Task.WaitAsync(PendingRequestTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private async Task ExpirePauseRequestAsync(string uid, PendingPauseRequest pendingRequest)
    {
        await Task.Delay(PendingRequestTimeout).ConfigureAwait(false);

        var pendingRequests = (ICollection<KeyValuePair<string, PendingPauseRequest>>)_pendingLocalRequests;
        if (!pendingRequests.Remove(new KeyValuePair<string, PendingPauseRequest>(uid, pendingRequest)))
        {
            return;
        }

        pendingRequest.Complete(false);
        _logger.LogDebug("Pending pause request for {Uid} expired after {TimeoutSeconds}s", uid, PendingRequestTimeout.TotalSeconds);
        ReconcileRuntimePaused(uid);
    }

    private sealed class PendingPauseRequest(bool expectedPaused, DateTime expiresAt)
    {
        internal bool ExpectedPaused { get; } = expectedPaused;
        internal DateTime ExpiresAt { get; } = expiresAt;
        internal TaskCompletionSource<bool> Confirmation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Complete(bool confirmed)
        {
            Confirmation.TrySetResult(confirmed);
        }
    }
}

internal enum PairPauseCycleResult
{
    Completed,
    PairMissing,
    PauseRequestFailed,
    PauseNotConfirmed,
    UnpauseRequestFailed,
    UnpauseNotConfirmed
}
