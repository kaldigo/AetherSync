using System.Collections.Concurrent;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

public sealed class PairPauseService
{
    private readonly PairManager _pairManager;
    private readonly ConcurrentDictionary<string, PendingPauseRequest> _pendingLocalRequests = new(StringComparer.Ordinal);
    private readonly ILogger<PairPauseService> _logger;
    private static readonly TimeSpan PendingRequestTimeout = TimeSpan.FromSeconds(20);

    public PairPauseService(
        ILogger<PairPauseService> logger,
        PairManager pairManager)
    {
        _logger = logger;
        _pairManager = pairManager;
    }

    public bool TryTrackPauseRequest(string uid, bool requestedPaused)
    {
        var pair = _pairManager.GetPairByUID(uid);
        if (pair is null)
        {
            return false;
        }

        var shouldTrack = pair.UserPair.OwnPermissions.IsPaused() != requestedPaused
            || (TryGetPendingLocalRequest(uid, out var expectedPaused) && expectedPaused != requestedPaused);
        if (!shouldTrack)
        {
            return false;
        }

        var pendingRequest = new PendingPauseRequest(requestedPaused, DateTime.UtcNow.Add(PendingRequestTimeout));
        _pendingLocalRequests[uid] = pendingRequest;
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
        _pendingLocalRequests.TryRemove(uid, out _);
        ReconcileRuntimePaused(uid);
    }

    public UserPermissions ReconcileSelfPermissionUpdate(string uid, UserPermissions incomingPermissions, UserPermissions currentPermissions)
    {
        if (!TryGetPendingLocalRequest(uid, out var expectedPaused))
        {
            return incomingPermissions;
        }

        if (incomingPermissions.IsPaused() == expectedPaused)
        {
            _pendingLocalRequests.TryRemove(uid, out _);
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
            _pendingLocalRequests.TryRemove(uid, out _);
            _logger.LogDebug("Pending pause request for {Uid} expired after {TimeoutSeconds}s", uid, PendingRequestTimeout.TotalSeconds);
            return false;
        }

        expectedPaused = pendingRequest.ExpectedPaused;
        return true;
    }

    private void ReconcileRuntimePaused(string uid)
    {
        var pair = _pairManager.GetPairByUID(uid);
        if (pair is not null)
        {
            _ = pair.SetRuntimePaused(pair.IsEffectivelyPaused);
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

        _logger.LogDebug("Pending pause request for {Uid} expired after {TimeoutSeconds}s", uid, PendingRequestTimeout.TotalSeconds);
        ReconcileRuntimePaused(uid);
    }

    private readonly record struct PendingPauseRequest(bool ExpectedPaused, DateTime ExpiresAt);
}
