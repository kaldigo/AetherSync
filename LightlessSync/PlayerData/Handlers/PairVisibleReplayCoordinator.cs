using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> owns visible replay request state and replay start for a pair handler </summary>
internal sealed class PairVisibleReplayCoordinator
{
    private readonly ILogger _logger;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly ActorObjectService _actorObjectService;
    private readonly Func<bool> _isPaused;
    private readonly Func<bool> _isVisible;
    private readonly Func<bool> _hasDesiredState;
    private readonly Func<bool> _hasReceivedState;
    private readonly Func<nint> _getCurrentAddress;
    private readonly Func<string> _getLogIdentifier;
    private readonly Func<PairInboundUpdate?> _createDesiredReplayUpdate;
    private readonly Action<Guid, PairInboundUpdate> _applyDesiredReplay;
    private readonly Action _applyLastReceivedData;
    private readonly Func<CancellationToken, Task> _waitForApplyReplayIdleAsync;
    private readonly Action _requestOwnedObjectBootstrap;
    private readonly Func<CancellationTokenSource> _createReplayCancellationSource;
    private readonly TimeSpan _pollInterval;
    private readonly int _fullyLoadedTimeoutMs;

    private CancellationTokenSource? _visibleReplayCancellationTokenSource;
    private int _pendingVisibleReplayRequested;

    public PairVisibleReplayCoordinator(
        ILogger logger,
        DalamudUtilService dalamudUtil,
        ActorObjectService actorObjectService,
        Func<bool> isPaused,
        Func<bool> isVisible,
        Func<bool> hasDesiredState,
        Func<bool> hasReceivedState,
        Func<nint> getCurrentAddress,
        Func<string> getLogIdentifier,
        Func<PairInboundUpdate?> createDesiredReplayUpdate,
        Action<Guid, PairInboundUpdate> applyDesiredReplay,
        Action applyLastReceivedData,
        Func<CancellationToken, Task> waitForApplyReplayIdleAsync,
        Action requestOwnedObjectBootstrap,
        Func<CancellationTokenSource> createReplayCancellationSource,
        TimeSpan pollInterval,
        int fullyLoadedTimeoutMs)
    {
        _logger = logger;
        _dalamudUtil = dalamudUtil;
        _actorObjectService = actorObjectService;
        _isPaused = isPaused;
        _isVisible = isVisible;
        _hasDesiredState = hasDesiredState;
        _hasReceivedState = hasReceivedState;
        _getCurrentAddress = getCurrentAddress;
        _getLogIdentifier = getLogIdentifier;
        _createDesiredReplayUpdate = createDesiredReplayUpdate;
        _applyDesiredReplay = applyDesiredReplay;
        _applyLastReceivedData = applyLastReceivedData;
        _waitForApplyReplayIdleAsync = waitForApplyReplayIdleAsync;
        _requestOwnedObjectBootstrap = requestOwnedObjectBootstrap;
        _createReplayCancellationSource = createReplayCancellationSource;
        _pollInterval = pollInterval;
        _fullyLoadedTimeoutMs = fullyLoadedTimeoutMs;
    }

    public bool ShouldDeferVisibleApply()
        => _dalamudUtil.ShouldBlockPairApplyDuringLoadScreen;

    public void RequestReplay()
    {
        if (_hasDesiredState() || _hasReceivedState())
        {
            Interlocked.Exchange(ref _pendingVisibleReplayRequested, 1);
        }
    }

    public void ClearReplay()
    {
        Interlocked.Exchange(ref _pendingVisibleReplayRequested, 0);
    }

    public void CancelInFlightReplay()
    {
        _visibleReplayCancellationTokenSource?.CancelDispose();
        _visibleReplayCancellationTokenSource = null;
    }

    public bool TryStartReplay(Guid? applicationId = null)
    {
        if (Volatile.Read(ref _pendingVisibleReplayRequested) == 0
            || _isPaused()
            || !_isVisible())
        {
            return false;
        }

        if (Interlocked.Exchange(ref _pendingVisibleReplayRequested, 0) == 0)
        {
            return false;
        }

        StartReplay(applicationId);
        return true;
    }

    private void StartReplay(Guid? applicationId)
    {
        if (_isPaused())
        {
            return;
        }

        CancelInFlightReplay();
        _visibleReplayCancellationTokenSource = _createReplayCancellationSource();
        var replayToken = _visibleReplayCancellationTokenSource.Token;
        var replayApplicationId = applicationId ?? Guid.NewGuid();
        _ = Task.Run(() => ApplyReplayWhenReadyAsync(replayApplicationId, replayToken), replayToken);
    }

    private async Task ApplyReplayWhenReadyAsync(Guid applicationId, CancellationToken token)
    {
        try
        {
            if (!await WaitForReplayReadyAsync(applicationId, token).ConfigureAwait(false))
            {
                if (!token.IsCancellationRequested && !_isPaused() && _isVisible())
                {
                    RequestReplay();
                }
                return;
            }

            if (token.IsCancellationRequested || _isPaused() || !_isVisible())
            {
                return;
            }

            var replayedPlayerState = false;
            if (_hasDesiredState())
            {
                var desiredReplayUpdate = _createDesiredReplayUpdate();
                if (desiredReplayUpdate is not null)
                {
                    _applyDesiredReplay(applicationId, desiredReplayUpdate.Value);
                    replayedPlayerState = true;
                }
            }
            else if (_hasReceivedState())
            {
                _applyLastReceivedData();
                replayedPlayerState = true;
            }

            if (replayedPlayerState)
            {
                await _waitForApplyReplayIdleAsync(token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _isPaused() || !_isVisible())
                {
                    return;
                }
            }

            _requestOwnedObjectBootstrap();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Deferred visible replay failed for {handler}", _getLogIdentifier());
        }
    }

    private async Task<bool> WaitForReplayReadyAsync(Guid applicationId, CancellationToken token)
    {
        var timeoutAt = Environment.TickCount64 + _fullyLoadedTimeoutMs;
        while (!token.IsCancellationRequested)
        {
            if (_isPaused() || !_isVisible())
            {
                return false;
            }

            if (_dalamudUtil.ShouldBlockPairApplyDuringLoadScreen)
            {
                timeoutAt = Environment.TickCount64 + _fullyLoadedTimeoutMs;
                await Task.Delay(100, token).ConfigureAwait(false);
                continue;
            }

            var expectedAddress = _getCurrentAddress();
            if (expectedAddress == nint.Zero)
            {
                if (Environment.TickCount64 >= timeoutAt)
                {
                    _logger.LogDebug(
                        "[{applicationId}] Deferred visible replay timed out waiting for player address on {handler}",
                        applicationId,
                        _getLogIdentifier());
                    return false;
                }

                await Task.Delay(_pollInterval, token).ConfigureAwait(false);
                continue;
            }

            var remainingMs = (int)Math.Max(1, timeoutAt - Environment.TickCount64);
            var stepTimeoutMs = Math.Min(1000, remainingMs);
            var ready = await _actorObjectService
                .WaitForFullyLoadedAsync(expectedAddress, token, stepTimeoutMs)
                .ConfigureAwait(false);

            var currentAddress = _getCurrentAddress();
            if (ready && currentAddress == expectedAddress)
            {
                return true;
            }

            if (currentAddress != expectedAddress)
            {
                timeoutAt = Environment.TickCount64 + _fullyLoadedTimeoutMs;
                continue;
            }

            if (Environment.TickCount64 >= timeoutAt)
            {
                _logger.LogDebug(
                    "[{applicationId}] Deferred visible replay timed out waiting for full load on {handler} addr=0x{address:X}",
                    applicationId,
                    _getLogIdentifier(),
                    expectedAddress);
                return false;
            }

            await Task.Delay(100, token).ConfigureAwait(false);
        }

        return false;
    }
}
