using LightlessSync.API.Data;
using LightlessSync.PlayerData.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using LightlessSync.UtilsEnum.Enum;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> runs outbound push and resend work on framework updates </summary>
internal sealed class PairOutboundUpdateService : IDisposable
{
    private static readonly TimeSpan FullResendRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan OutboundSeedNoPlayerRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan OutboundSeedInitialRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan OutboundSeedMaxRetryDelay = TimeSpan.FromSeconds(30);

    private readonly ILogger<PairOutboundUpdateService>    _logger;
    private readonly ApiController                         _apiController;
    private readonly CacheCreationService                  _cacheCreationService;
    private readonly LocalOutboundChangeService            _localOutboundChangeService;
    private readonly IPairOutboundUpdateIngestor           _outboundUpdateIngestor;
    private readonly IPairOutboundDistributionCoordinator  _outboundDistributionCoordinator;
    private readonly LightlessMediator                     _mediator;

    private readonly Lock                         _fullResendLock = new();
    private readonly Lock                         _outboundSeedLock = new();
    private readonly Lock                         _scheduleLock = new();
    private readonly Lock                         _visibleUsersLock = new();
    private readonly Dictionary<string, UserData> _pendingFullResendUsers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UserData> _visibleUsers = new(StringComparer.Ordinal);

    private CancellationTokenSource _workCts = new();

    private DateTimeOffset? _scheduledPushAt;
    private bool _scheduledPushNeedsVisibleCapture;
    private bool _scheduledPushRequiresPendingChanges;

    private string _pendingFullResendReason = string.Empty;
    private DateTimeOffset? _fullResendNextAttemptAt;
    private bool _fullResendInFlight;

    private string _pendingOutboundSeedReason = string.Empty;
    private DateTimeOffset? _outboundSeedNextAttemptAt;
    private TimeSpan _outboundSeedRetryDelay = OutboundSeedInitialRetryDelay;
    private bool _outboundSeedInFlight;
    private bool _outboundSeedForceRefresh;

    public PairOutboundUpdateService(
        ILogger<PairOutboundUpdateService> logger,
        ApiController apiController,
        CacheCreationService cacheCreationService,
        LocalOutboundChangeService localOutboundChangeService,
        IPairOutboundUpdateIngestor outboundUpdateIngestor,
        IPairOutboundDistributionCoordinator outboundDistributionCoordinator,
        LightlessMediator mediator)
    {
        _logger = logger;
        _apiController = apiController;
        _cacheCreationService = cacheCreationService;
        _localOutboundChangeService = localOutboundChangeService;
        _outboundUpdateIngestor = outboundUpdateIngestor;
        _outboundDistributionCoordinator = outboundDistributionCoordinator;
        _mediator = mediator;
    }

    private string CurrentDataHashForLog => _outboundUpdateIngestor.CurrentDataHash ?? "UNKNOWN";

    public void Dispose()
        => _workCts.CancelDispose();

    public void HandleConnected(IReadOnlyCollection<UserData> visibleUsers)
    {
        if (!_apiController.IsConnected)
        {
            return;
        }

        ResetForSessionChange(clearPendingUsers: true);
        ReplaceVisibleUsersSnapshot(visibleUsers);
    }

    public void HandleDisconnected()
    {
        ResetForSessionChange(clearPendingUsers: true);
    }

    public void HandleFrameworkUpdate(IReadOnlyCollection<UserData> visibleUsers, IReadOnlyCollection<UserData> newVisibleUsers, bool playerPresent)
    {
        if (!_apiController.IsConnected)
        {
            return;
        }

        ReplaceVisibleUsersSnapshot(visibleUsers);

        if (playerPresent && newVisibleUsers.Count > 0)
        {
            QueueNewVisibleUserResends(newVisibleUsers);
        }

        ProcessDueWork(playerPresent);
    }

    public void HandlePairOutboundLiveStateDelta(PairOutboundLiveStateDeltaMessage message)
    {
        if (!_outboundUpdateIngestor.TryApplyLiveStateDelta(message.VisualDelta, message.ModDelta))
        {
            return;
        }

        if (!_outboundUpdateIngestor.HasPendingChanges)
        {
            return;
        }

        _logger.LogTrace(
            "Applied live outbound delta generation {generation} and keeping outbound push schedule",
            message.Generation);
        ScheduleImmediateVisibleUserPush();
        TryExecuteImmediatePush();
    }

    public void HandlePairOutboundLiveStateReseed(PairOutboundLiveStateReseedMessage message)
    {
        if (message.Origin == PairOutboundRefreshOrigin.FullResend)
        {
            return;
        }

        _outboundUpdateIngestor.ReseedCurrentState(message.CharacterData, message.ChangedObjectKinds);

        _logger.LogTrace(
            "Applied outbound live state reseed from {origin} generation {generation} for {count} object kinds",
            message.Origin,
            message.Generation,
            message.ChangedObjectKinds.Count);

        if (_outboundUpdateIngestor.HasPendingChanges)
        {
            ScheduleImmediateVisibleUserPush();
            TryExecuteImmediatePush();
        }
    }

    public void ScheduleQueuedRecipientRetry(TimeSpan delay)
    {
        if (_outboundDistributionCoordinator.PendingUserCount == 0)
        {
            return;
        }

        SchedulePush(
            delay,
            queueVisibleUsers: false,
            requirePendingChanges: false,
            logReason: "queued recipient retry");
    }

    public void RequestOutboundStateSeedForQueuedRecipients(TimeSpan delay, string reason, bool forceRefresh = false)
    {
        if (_outboundDistributionCoordinator.PendingUserCount == 0)
        {
            return;
        }

        if (_outboundUpdateIngestor.HasCurrentState && !forceRefresh)
        {
            return;
        }

        lock (_outboundSeedLock)
        {
            _pendingOutboundSeedReason = reason;
            _outboundSeedForceRefresh |= forceRefresh;
            var dueAt = DateTimeOffset.UtcNow.Add(delay);
            _outboundSeedNextAttemptAt = _outboundSeedNextAttemptAt is { } scheduled
                ? (dueAt < scheduled ? dueAt : scheduled)
                : dueAt;
        }
    }

    public void RequestFullResend(IEnumerable<UserData> users, string reason)
    {
        var recipients = users.DistinctBy(static user => user.UID).ToList();
        if (recipients.Count == 0)
        {
            return;
        }

        _outboundDistributionCoordinator.HoldUsersForFullSync(recipients);
        var now = DateTimeOffset.UtcNow;
        lock (_fullResendLock)
        {
            foreach (var recipient in recipients)
            {
                _pendingFullResendUsers[recipient.UID] = recipient;
            }

            _pendingFullResendReason = reason;
            _fullResendNextAttemptAt = _fullResendNextAttemptAt is { } scheduled
                ? (now < scheduled ? now : scheduled)
                : now;
        }
    }

    private void ScheduleImmediateVisibleUserPush()
    {
        SchedulePush(
            TimeSpan.Zero,
            queueVisibleUsers: true,
            requirePendingChanges: true,
            logReason: "queued pair push");
    }

    private void TryExecuteImmediatePush()
    {
        if (!_apiController.IsConnected)
        {
            return;
        }

        TryExecuteScheduledPush(DateTimeOffset.UtcNow);
    }

    private void ProcessDueWork(bool playerPresent)
    {
        var now = DateTimeOffset.UtcNow;
        TryStartFullResend(now);
        TryStartOutboundSeed(now, playerPresent);
        TryExecuteScheduledPush(now);
    }

    private void QueueNewVisibleUserResends(IReadOnlyCollection<UserData> newVisibleUsers)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Scheduling full character data resend of {hash} to new visible users {users}",
                CurrentDataHashForLog,
                string.Join(", ", newVisibleUsers.Select(static user => user.AliasOrUID)));
        }

        RequestFullResend(newVisibleUsers, "new visible users resend");
    }

    private void TryExecuteScheduledPush(DateTimeOffset now)
    {
        if (!TryTakeScheduledPush(now, out var needsVisibleCapture, out var requiresPendingChanges))
        {
            return;
        }

        if (requiresPendingChanges && !_outboundUpdateIngestor.HasPendingChanges)
        {
            if (_outboundDistributionCoordinator.PendingUserCount > 0)
            {
                PushQueuedUsers();
            }

            return;
        }

        if (needsVisibleCapture)
            PushToAllVisibleUsers();
        else
            PushQueuedUsers();
    }

    private void SchedulePush(TimeSpan delay, bool queueVisibleUsers, bool requirePendingChanges, string logReason)
    {
        if (!_apiController.IsConnected)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var dueAt = now.Add(delay);
        TimeSpan scheduledDelay;
        lock (_scheduleLock)
        {
            var scheduledAt = _scheduledPushAt is { } existingScheduledAt && existingScheduledAt < dueAt
                ? existingScheduledAt
                : dueAt;
            var mergedNeedsVisibleCapture = _scheduledPushNeedsVisibleCapture || queueVisibleUsers;
            var mergedRequiresPendingChanges = _scheduledPushRequiresPendingChanges || requirePendingChanges;
            scheduledDelay = scheduledAt - now;
            if (scheduledDelay < TimeSpan.Zero)
            {
                scheduledDelay = TimeSpan.Zero;
            }

            if (_scheduledPushAt == scheduledAt
                && _scheduledPushNeedsVisibleCapture == mergedNeedsVisibleCapture
                && _scheduledPushRequiresPendingChanges == mergedRequiresPendingChanges)
            {
                return;
            }

            _scheduledPushAt = scheduledAt;
            _scheduledPushNeedsVisibleCapture = mergedNeedsVisibleCapture;
            _scheduledPushRequiresPendingChanges = mergedRequiresPendingChanges;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Scheduling {reason} of {hash} after {delay}ms",
                logReason,
                CurrentDataHashForLog,
                scheduledDelay.TotalMilliseconds);
        }
    }

    private void ResetScheduledPush()
    {
        lock (_scheduleLock)
        {
            ClearScheduledPushStateLocked();
        }
    }

    private void ResetForSessionChange(bool clearPendingUsers)
    {
        ResetScheduledPush();
        _workCts = _workCts.CancelRecreate();
        ResetFullResendState();
        ResetOutboundSeedState();
        _outboundUpdateIngestor.ResetSession();
        ResetVisibleUsersSnapshot();
        if (clearPendingUsers)
        {
            _outboundDistributionCoordinator.ClearPendingUsers();
        }
    }

    private void PushToAllVisibleUsers(bool forced = false)
    {
        if (!_apiController.IsConnected)
        {
            return;
        }

        _outboundDistributionCoordinator.QueueUsers(CaptureVisibleUsersSnapshot());

        if (_outboundDistributionCoordinator.PendingUserCount > 0)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Pushing data {hash} for {count} visible players",
                    CurrentDataHashForLog,
                    _outboundDistributionCoordinator.PendingUserCount);
            }

            _outboundDistributionCoordinator.PushCharacterData(forced);
        }
    }

    private void PushQueuedUsers(bool forced = false)
    {
        if (!_apiController.IsConnected || _outboundDistributionCoordinator.PendingUserCount == 0)
        {
            return;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Retrying queued outbound pair push of {hash} for {count} users",
                CurrentDataHashForLog,
                _outboundDistributionCoordinator.PendingUserCount);
        }

        _outboundDistributionCoordinator.PushCharacterData(forced);
    }

    private void TryStartFullResend(DateTimeOffset now)
    {
        if (_fullResendInFlight || !_apiController.IsConnected)
        {
            return;
        }

        List<UserData> recipients;
        string reason;
        CancellationTokenSource workCts;
        lock (_fullResendLock)
        {
            if (_pendingFullResendUsers.Count == 0)
            {
                _pendingFullResendReason = string.Empty;
                _fullResendNextAttemptAt = null;
                return;
            }

            if (_fullResendNextAttemptAt is { } scheduled && scheduled > now)
            {
                return;
            }

            recipients = [.. _pendingFullResendUsers.Values];
            reason = _pendingFullResendReason;
            _pendingFullResendUsers.Clear();
            _fullResendNextAttemptAt = null;
            _fullResendInFlight = true;
            workCts = _workCts;
        }

        var token = workCts.Token;
        _ = Task.Run(() => RunFullResendOnceAsync(workCts, recipients, reason), token);
    }

    private async Task RunFullResendOnceAsync(CancellationTokenSource workCts, IReadOnlyCollection<UserData> recipients, string reason)
    {
        var token = workCts.Token;
        try
        {
            if (TryPushCurrentStateFullResend(recipients, reason, token))
            {
                return;
            }

            var snapshot = await _cacheCreationService.BuildFullOutboundSnapshotAsync(
                PairTrackedObjectKinds.All,
                reason,
                token).ConfigureAwait(false);

            if (token.IsCancellationRequested || !_apiController.IsConnected)
            {
                return;
            }

            _outboundUpdateIngestor.ReseedCurrentState(
                snapshot.CharacterData,
                snapshot.ChangedObjectKinds,
                markPendingFullRefresh: false);
            _mediator.Publish(new PairOutboundLiveStateReseedMessage(
                snapshot.CharacterData,
                snapshot.ChangedObjectKinds,
                snapshot.Generation,
                PairOutboundRefreshOrigin.FullResend,
                snapshot.LocalFileReplacements));

            var queuedHeldUsers = _outboundDistributionCoordinator.QueueHeldUsersForFullSync(recipients);
            if (queuedHeldUsers <= 0)
            {
                return;
            }

            _logger.LogDebug(
                "Pushing full character data {hash} to {count} held visible users after {reason}",
                CurrentDataHashForLog,
                queuedHeldUsers,
                reason);
            _outboundDistributionCoordinator.PushCharacterData(forced: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Full resend failed for {count} held users after {reason}, retrying",
                recipients.Count,
                reason);
            lock (_fullResendLock)
            {
                foreach (var recipient in recipients)
                {
                    _pendingFullResendUsers[recipient.UID] = recipient;
                }

                if (string.IsNullOrEmpty(_pendingFullResendReason))
                {
                    _pendingFullResendReason = reason;
                }

                _fullResendNextAttemptAt = DateTimeOffset.UtcNow.Add(FullResendRetryDelay);
            }
        }
        finally
        {
            lock (_fullResendLock)
            {
                if (ReferenceEquals(workCts, _workCts))
                {
                    _fullResendInFlight = false;
                    if (_pendingFullResendUsers.Count == 0)
                    {
                        _pendingFullResendReason = string.Empty;
                        _fullResendNextAttemptAt = null;
                    }
                    else
                    {
                        _fullResendNextAttemptAt ??= DateTimeOffset.UtcNow;
                    }
                }
            }
        }
    }

    private bool TryPushCurrentStateFullResend(IReadOnlyCollection<UserData> recipients, string reason, CancellationToken token)
    {
        if (!CanUseCurrentStateForFullResend())
        {
            return false;
        }

        token.ThrowIfCancellationRequested();
        if (!_apiController.IsConnected)
        {
            return true;
        }

        var queuedHeldUsers = _outboundDistributionCoordinator.QueueHeldUsersForFullSync(recipients);
        if (queuedHeldUsers <= 0)
        {
            return true;
        }

        _logger.LogDebug(
            "Pushing current full character data {hash} to {count} held visible users after {reason}",
            CurrentDataHashForLog,
            queuedHeldUsers,
            reason);
        _outboundDistributionCoordinator.PushCharacterData(forced: true);
        return true;
    }

    private bool CanUseCurrentStateForFullResend()
        => _outboundUpdateIngestor.HasCurrentState
            && !_localOutboundChangeService.HasPendingSourceChanges
            && !_cacheCreationService.HasPendingSourceRefresh;

    private void ResetFullResendState()
    {
        lock (_fullResendLock)
        {
            ResetFullResendStateLocked();
        }
    }

    private void ReplaceVisibleUsersSnapshot(IReadOnlyCollection<UserData> visibleUsers)
    {
        lock (_visibleUsersLock)
        {
            _visibleUsers.Clear();
            foreach (var user in visibleUsers)
            {
                _visibleUsers[user.UID] = user;
            }
        }
    }

    private List<UserData> CaptureVisibleUsersSnapshot()
    {
        lock (_visibleUsersLock)
        {
            return [.. _visibleUsers.Values];
        }
    }

    private void ResetVisibleUsersSnapshot()
    {
        lock (_visibleUsersLock)
        {
            _visibleUsers.Clear();
        }
    }

    private void TryStartOutboundSeed(DateTimeOffset now, bool playerPresent)
    {
        if (_outboundSeedInFlight || !_apiController.IsConnected)
        {
            return;
        }

        if (_outboundDistributionCoordinator.PendingUserCount == 0)
        {
            ResetOutboundSeedState();
            return;
        }

        bool forceRefresh;
        lock (_outboundSeedLock)
        {
            forceRefresh = _outboundSeedForceRefresh;
        }

        if (_outboundUpdateIngestor.HasCurrentState && !forceRefresh)
        {
            lock (_outboundSeedLock)
            {
                _outboundSeedNextAttemptAt = null;
                _outboundSeedRetryDelay = OutboundSeedInitialRetryDelay;
            }

            _outboundDistributionCoordinator.PushCharacterData(forced: true);
            return;
        }

        DateTimeOffset? scheduledAt;
        string reason;
        CancellationTokenSource workCts;
        lock (_outboundSeedLock)
        {
            scheduledAt = _outboundSeedNextAttemptAt;
            if (scheduledAt is null || scheduledAt.Value > now)
            {
                return;
            }

            if (!playerPresent)
            {
                _outboundSeedNextAttemptAt = now.Add(OutboundSeedNoPlayerRetryDelay);
                return;
            }

            reason = string.IsNullOrWhiteSpace(_pendingOutboundSeedReason) ? "queued recipients outbound seed" : _pendingOutboundSeedReason;
            _pendingOutboundSeedReason = string.Empty;
            _outboundSeedForceRefresh = false;
            _outboundSeedNextAttemptAt = null;
            _outboundSeedInFlight = true;
            workCts = _workCts;
        }

        var token = workCts.Token;
        _ = Task.Run(() => RunOutboundSeedOnceAsync(workCts, reason), token);
    }

    private async Task RunOutboundSeedOnceAsync(CancellationTokenSource workCts, string reason)
    {
        var token = workCts.Token;
        try
        {
            var snapshot = await _cacheCreationService.BuildFullOutboundSnapshotAsync(
                PairTrackedObjectKinds.All,
                reason,
                token).ConfigureAwait(false);

            if (token.IsCancellationRequested || !_apiController.IsConnected)
            {
                return;
            }

            _outboundUpdateIngestor.ReseedCurrentState(
                snapshot.CharacterData,
                snapshot.ChangedObjectKinds,
                markPendingFullRefresh: false);

            _logger.LogDebug(
                "Seeded outbound state {hash} for {count} queued recipients after {reason}",
                CurrentDataHashForLog,
                _outboundDistributionCoordinator.PendingUserCount,
                reason);

            lock (_outboundSeedLock)
            {
                _outboundSeedRetryDelay = OutboundSeedInitialRetryDelay;
            }

            _outboundDistributionCoordinator.PushCharacterData(forced: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            TimeSpan retryDelay;
            lock (_outboundSeedLock)
            {
                if (string.IsNullOrEmpty(_pendingOutboundSeedReason))
                {
                    _pendingOutboundSeedReason = reason;
                }

                _outboundSeedForceRefresh = true;
                retryDelay = _outboundSeedRetryDelay;
                _outboundSeedNextAttemptAt = DateTimeOffset.UtcNow.Add(retryDelay);
                _outboundSeedRetryDelay = IncreaseOutboundSeedRetryDelay(_outboundSeedRetryDelay);
            }

            _logger.LogWarning(
                ex,
                "Failed seeding outbound state for {count} queued recipients after {reason}, retrying in {delay}ms",
                _outboundDistributionCoordinator.PendingUserCount,
                reason,
                retryDelay.TotalMilliseconds);
        }
        finally
        {
            lock (_outboundSeedLock)
            {
                if (ReferenceEquals(workCts, _workCts))
                {
                    _outboundSeedInFlight = false;
                    if (_outboundDistributionCoordinator.PendingUserCount == 0)
                    {
                        _outboundSeedNextAttemptAt = null;
                        _outboundSeedRetryDelay = OutboundSeedInitialRetryDelay;
                        _pendingOutboundSeedReason = string.Empty;
                    }
                }
            }
        }
    }

    private static TimeSpan IncreaseOutboundSeedRetryDelay(TimeSpan delay)
    {
        if (delay >= OutboundSeedMaxRetryDelay)
        {
            return delay;
        }

        return TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, OutboundSeedMaxRetryDelay.TotalMilliseconds));
    }

    private void ResetOutboundSeedState()
    {
        lock (_outboundSeedLock)
        {
            ResetOutboundSeedStateLocked();
        }
    }

    private bool TryTakeScheduledPush(DateTimeOffset now, out bool needsVisibleCapture, out bool requiresPendingChanges)
    {
        lock (_scheduleLock)
        {
            if (_scheduledPushAt is not { } scheduledAt || scheduledAt > now)
            {
                needsVisibleCapture = false;
                requiresPendingChanges = false;
                return false;
            }

            needsVisibleCapture = _scheduledPushNeedsVisibleCapture;
            requiresPendingChanges = _scheduledPushRequiresPendingChanges;
            ClearScheduledPushStateLocked();
            return true;
        }
    }

    private void ClearScheduledPushStateLocked()
    {
        _scheduledPushAt = null;
        _scheduledPushNeedsVisibleCapture = false;
        _scheduledPushRequiresPendingChanges = false;
    }

    private void ResetFullResendStateLocked()
    {
        _pendingFullResendUsers.Clear();
        _pendingFullResendReason = string.Empty;
        _fullResendNextAttemptAt = null;
        _fullResendInFlight = false;
    }

    private void ResetOutboundSeedStateLocked()
    {
        _pendingOutboundSeedReason = string.Empty;
        _outboundSeedForceRefresh = false;
        _outboundSeedNextAttemptAt = null;
        _outboundSeedRetryDelay = OutboundSeedInitialRetryDelay;
        _outboundSeedInFlight = false;
    }

}
