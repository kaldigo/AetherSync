using LightlessSync.API.Data;
using LightlessSync.API.Data.Comparer;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.RuntimeCompatibility;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> handles pending outbound recipients, upload reuse, and data distribution </summary>
internal sealed class PairOutboundDistributionCoordinator : IPairOutboundDistributionCoordinator, IDisposable
{
    private sealed class DispatchAttempt(PairOutboundDispatchSnapshot snapshot)
    {
        public PairOutboundDispatchSnapshot Snapshot { get; } = snapshot;
        public List<UserData> RetryRecipients { get; } = [];
        public bool RequiresStateRefresh { get; set; }
    }

    private readonly ILogger<PairOutboundDistributionCoordinator> _logger;
    private readonly ApiController _apiController;
    private readonly FileUploadManager _fileTransferManager;
    private readonly IPairOutboundUpdateIngestor _outboundUpdateIngestor;
    private readonly RuntimeCompatibilityService _runtimeCompatibility;
    private readonly LightlessMediator _mediator;
    private readonly PairManager _pairManager;
    private readonly Lock _stateLock = new();

    private static readonly TimeSpan RetryDispatchDelay = TimeSpan.FromSeconds(1);
    private readonly HashSet<UserData> _usersToPushDataTo = new(UserDataComparer.Instance);
    private readonly HashSet<string> _recipientPendingFullSyncState = new(StringComparer.Ordinal);
    private readonly HashSet<string> _recipientFullSyncState = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _pushDataSemaphore = new(1, 1);
    private readonly CancellationTokenSource _runtimeCts = new();
    private bool _disposed;

    public PairOutboundDistributionCoordinator(
        ILogger<PairOutboundDistributionCoordinator> logger,
        ApiController apiController,
        FileUploadManager fileTransferManager,
        IPairOutboundUpdateIngestor outboundUpdateIngestor,
        RuntimeCompatibilityService runtimeCompatibility,
        LightlessMediator mediator,
        PairManager pairManager)
    {
        _logger = logger;
        _apiController = apiController;
        _fileTransferManager = fileTransferManager;
        _outboundUpdateIngestor = outboundUpdateIngestor;
        _runtimeCompatibility = runtimeCompatibility;
        _mediator = mediator;
        _pairManager = pairManager;
    }

    public int PendingUserCount
    {
        get
        {
            lock (_stateLock)
            {
                return _usersToPushDataTo.Count;
            }
        }
    }

    public void QueueUsers(IEnumerable<UserData> users)
    {
        lock (_stateLock)
        {
            foreach (var user in users)
            {
                if (_recipientPendingFullSyncState.Contains(user.UID))
                {
                    continue;
                }

                _usersToPushDataTo.Remove(user);
                _usersToPushDataTo.Add(user);
            }
        }
    }

    public void HoldUsersForFullSync(IEnumerable<UserData> users)
    {
        lock (_stateLock)
        {
            foreach (var user in users)
            {
                _usersToPushDataTo.Remove(user);
                _recipientPendingFullSyncState.Add(user.UID);
                _recipientFullSyncState.Remove(user.UID);
            }
        }
    }

    public int QueueHeldUsersForFullSync(IEnumerable<UserData> users)
    {
        var queuedCount = 0;
        lock (_stateLock)
        {
            foreach (var user in users)
            {
                if (!_recipientPendingFullSyncState.Contains(user.UID))
                {
                    continue;
                }

                _usersToPushDataTo.Remove(user);
                if (_usersToPushDataTo.Add(user))
                {
                    queuedCount++;
                }
            }
        }

        return queuedCount;
    }

    public void ClearPendingUsers()
    {
        lock (_stateLock)
        {
            _usersToPushDataTo.Clear();
            _recipientPendingFullSyncState.Clear();
            _recipientFullSyncState.Clear();
        }
    }

    public void PushCharacterData(bool forced = false)
    {
        if (_disposed || _runtimeCompatibility.IsSyncSuspended)
        {
            return;
        }

        if (!_outboundUpdateIngestor.TryCaptureDispatchSnapshot(out var dispatchSnapshot))
        {
            if (PendingUserCount > 0)
            {
                _logger.LogDebug(
                    "Outbound push requested for {count} queued recipients without current outbound state, requesting state seed",
                    PendingUserCount);
                _mediator.Publish(new PairOutboundStateSeedRequestedMessage(RetryDispatchDelay, "queued recipients without outbound state"));
            }
            return;
        }

        _ = Task.Run(() => PushCharacterDataInternalAsync(dispatchSnapshot, forced));
    }

    private async Task PushCharacterDataInternalAsync(PairOutboundDispatchSnapshot dispatchSnapshot, bool forced)
    {
        List<UserData>? capturedRecipients = null;
        try
        {
            await _pushDataSemaphore.WaitAsync(_runtimeCts.Token).ConfigureAwait(false);
            try
            {
                if (_runtimeCompatibility.IsSyncSuspended)
                {
                    return;
                }

                if (!_apiController.IsConnected)
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("Skipping outbound push for {hash} because api is disconnected", _outboundUpdateIngestor.CurrentDataHash ?? "UNKNOWN");
                    }
                    return;
                }

                if (dispatchSnapshot.SessionVersion != _outboundUpdateIngestor.SessionVersion)
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("Skipping outbound push for {hash} due to session version change ({captured}->{current})",
                            _outboundUpdateIngestor.CurrentDataHash ?? "UNKNOWN",
                            dispatchSnapshot.SessionVersion,
                            _outboundUpdateIngestor.SessionVersion);
                    }
                    return;
                }

                List<UserData> usersToPushDataTo;
                lock (_stateLock)
                {
                    if (_usersToPushDataTo.Count == 0)
                    {
                        return;
                    }

                    usersToPushDataTo = [.. _usersToPushDataTo];
                    capturedRecipients = usersToPushDataTo;
                    _usersToPushDataTo.Clear();
                }

                if (!_runtimeCompatibility.FilterRecipients(usersToPushDataTo))
                {
                    return;
                }

                var dispatchPlan = PairOutboundDispatchRules.ResolveDispatchPlan(dispatchSnapshot.PendingState);
                var recipientGroups = PartitionRecipients(
                    usersToPushDataTo,
                    dispatchSnapshot.HasDispatchedBaseline,
                    forced,
                    dispatchPlan);
                var payloadPlan = PairOutboundDispatchRules.ResolvePayloadPlan(recipientGroups);

                if (!_outboundUpdateIngestor.TryPrepareDispatch(
                    dispatchSnapshot,
                    payloadPlan.IncludeFullData,
                    payloadPlan.IncludeVisualDelta,
                    payloadPlan.IncludeSingleVisual,
                    payloadPlan.IncludeModDelta,
                    out var preparedDispatch))
                {
                    RequeueRecipients(usersToPushDataTo, clearFullSyncState: true);
                    _logger.LogDebug("Skipping outbound push because dispatch plan became stale before payload preparation");
                    return;
                }

                var dispatchAttempt = new DispatchAttempt(dispatchSnapshot);
                var fullRecipients = recipientGroups.FullRecipients;
                var visualSingleRecipients = recipientGroups.VisualSingleRecipients;
                var visualBatchRecipients = recipientGroups.VisualBatchRecipients;
                var modRecipients = recipientGroups.ModRecipients;
                var visualBatchPayload = preparedDispatch.VisualDelta;
                var singleVisualEntry = preparedDispatch.SingleVisualEntry;
                var singleVisualPayload = singleVisualEntry is not null
                    ? CreateSingleVisualPayload(singleVisualEntry)
                    : null;
                var modDeltaPayload = preparedDispatch.ModDelta;
                CharacterData? preparedFullData = preparedDispatch.FullData;

                async Task<CharacterData?> GetOrPrepareFullDataAsync()
                {
                    if (preparedFullData is not null)
                    {
                        return preparedFullData;
                    }

                    if (!_outboundUpdateIngestor.TryPrepareDispatch(
                        dispatchSnapshot,
                        includeFullData: true,
                        includeVisualDelta: false,
                        includeSingleVisual: false,
                        includeModDelta: false,
                        out var fullDispatch)
                        || fullDispatch.FullData is null)
                    {
                        _logger.LogDebug("Skipping outbound full push because full payload could not be prepared for the current dispatch snapshot");
                        return null;
                    }

                    preparedFullData = fullDispatch.FullData;
                    return preparedFullData;
                }

                if (visualSingleRecipients.Count > 0 && singleVisualEntry is null)
                {
                    RequeueRecipients(usersToPushDataTo, clearFullSyncState: true);
                    _logger.LogDebug("Skipping outbound push because single visual payload could not be prepared");
                    return;
                }

                if (visualBatchRecipients.Count > 0 && visualBatchPayload?.Entries is not { Count: > 0 })
                {
                    RequeueRecipients(usersToPushDataTo, clearFullSyncState: true);
                    _logger.LogDebug("Skipping outbound push because visual batch payload could not be prepared");
                    return;
                }

                if (modRecipients.Count > 0 && modDeltaPayload is not { FileReplacements.Count: > 0 })
                {
                    RequeueRecipients(usersToPushDataTo, clearFullSyncState: true);
                    _logger.LogDebug("Skipping outbound push because mods payload could not be prepared");
                    return;
                }

                var anySuccess = false;
                var fullSuccess = false;
                CharacterData? committedFullPayload = null;
                var visualSuccess = false;
                var modSuccess = false;
                PairModDeltaDto? committedModPayload = null;

                var fullDispatch = await DispatchPreparedFullRecipientsAsync(
                    dispatchAttempt,
                    fullRecipients,
                    GetOrPrepareFullDataAsync).ConfigureAwait(false);
                fullSuccess = fullDispatch.Sent;
                committedFullPayload = fullDispatch.Payload;
                anySuccess |= fullSuccess;
                var visualSingleDispatch = await DispatchVisualRecipientsAsync(
                    dispatchAttempt,
                    visualSingleRecipients,
                    PairOutboundDispatchRoute.VisualSingle,
                    visualBatchPayload,
                    singleVisualPayload,
                    GetOrPrepareFullDataAsync).ConfigureAwait(false);
                visualSuccess |= visualSingleDispatch.Sent;
                fullSuccess |= visualSingleDispatch.UsedFullFallback;
                committedFullPayload ??= visualSingleDispatch.FullPayload;
                var visualBatchDispatch = await DispatchVisualRecipientsAsync(
                    dispatchAttempt,
                    visualBatchRecipients,
                    PairOutboundDispatchRoute.VisualBatch,
                    visualBatchPayload!,
                    null,
                    GetOrPrepareFullDataAsync).ConfigureAwait(false);
                visualSuccess |= visualBatchDispatch.Sent;
                fullSuccess |= visualBatchDispatch.UsedFullFallback;
                committedFullPayload ??= visualBatchDispatch.FullPayload;
                anySuccess |= visualSuccess;
                var modDispatch = await DispatchModRecipientsAsync(
                    dispatchAttempt,
                    modRecipients,
                    modDeltaPayload!,
                    dispatchPlan.HasManipulationChanges,
                    preparedDispatch.ManipulationData,
                    GetOrPrepareFullDataAsync).ConfigureAwait(false);
                modSuccess = modDispatch.Sent;
                fullSuccess |= modDispatch.UsedFullFallback;
                committedFullPayload ??= modDispatch.FullPayload;
                committedModPayload = modDispatch.Payload;
                anySuccess |= modSuccess;

                if (dispatchAttempt.RetryRecipients.Count > 0)
                {
                    RequeueRecipients(
                        dispatchAttempt.RetryRecipients,
                        clearFullSyncState: true,
                        scheduleRetry: !dispatchAttempt.RequiresStateRefresh);
                }

                if (dispatchAttempt.RequiresStateRefresh)
                {
                    _mediator.Publish(new PairOutboundStateSeedRequestedMessage(
                        TimeSpan.Zero,
                        "local upload files changed during outbound dispatch",
                        ForceRefresh: true));
                }

                if (!anySuccess)
                {
                    if (!payloadPlan.HasDispatchRoutes)
                    {
                        if (!_outboundUpdateIngestor.TryCommitDispatch(new PairOutboundDispatchCommit(
                                dispatchSnapshot,
                                null,
                                null,
                                null)))
                        {
                            RequeueRecipients(usersToPushDataTo, clearFullSyncState: true);
                        }
                    }

                    return;
                }

                var visualCommitDelta = !fullSuccess && visualSuccess
                    ? ResolveVisualCommitDelta(visualSingleRecipients.Count > 0, visualBatchPayload, singleVisualPayload)
                    : null;
                visualCommitDelta = AppendManipulationCommitDelta(
                    visualCommitDelta,
                    !fullSuccess && modSuccess && dispatchPlan.HasManipulationChanges,
                    preparedDispatch.ManipulationData);
                var modCommitDelta = !fullSuccess && modSuccess ? committedModPayload : null;
                if (!_outboundUpdateIngestor.TryCommitDispatch(new PairOutboundDispatchCommit(
                        dispatchSnapshot,
                        fullSuccess ? committedFullPayload : null,
                        visualCommitDelta,
                        modCommitDelta)))
                {
                    _logger.LogDebug(
                        "Retrying {count} outbound recipients because state changed before dispatch commit",
                        usersToPushDataTo.Count);
                    RequeueRecipients(usersToPushDataTo, clearFullSyncState: true);
                }
            }
            finally
            {
                _pushDataSemaphore.Release();
            }
        }
        catch (OperationCanceledException) when (_runtimeCts.IsCancellationRequested)
        {
            _logger.LogTrace("Stopping outbound push task due to runtime shutdown");
        }
        catch (OperationCanceledException)
        {
            if (capturedRecipients is { Count: > 0 })
            {
                RequeueRecipients(capturedRecipients, clearFullSyncState: true);
            }

            _logger.LogDebug("Outbound character data push cancelled before dispatch committed");
        }
        catch (Exception ex)
        {
            if (capturedRecipients is { Count: > 0 })
            {
                RequeueRecipients(capturedRecipients, clearFullSyncState: true);
            }

            _logger.LogWarning(ex, "Error while pushing outbound character data");
        }
    }

    private async Task<(bool Sent, CharacterData? Payload)> DispatchPreparedFullRecipientsAsync(
        DispatchAttempt dispatchAttempt,
        List<UserData> recipients,
        Func<Task<CharacterData?>> getPreparedFullDataAsync)
    {
        if (!_runtimeCompatibility.FilterRecipients(recipients))
        {
            return (false, null);
        }

        var preparedFullData = await getPreparedFullDataAsync().ConfigureAwait(false);
        if (preparedFullData is null)
        {
            _logger.LogDebug("Could not use prepared full data for {count} recipients", recipients.Count);
            dispatchAttempt.RetryRecipients.AddRange(recipients);
            return (false, null);
        }

        return await DispatchFullRecipientsAsync(dispatchAttempt, recipients, preparedFullData).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _runtimeCts.Cancel();
        _runtimeCts.Dispose();
    }

    private async Task<(bool Sent, CharacterData? Payload)> DispatchFullRecipientsAsync(
        DispatchAttempt dispatchAttempt,
        List<UserData> recipients,
        CharacterData currentData)
    {
        if (!_runtimeCompatibility.FilterRecipients(recipients))
        {
            return (false, null);
        }

        try
        {
            var payload = await _fileTransferManager.UploadFiles(currentData.DeepClone(), recipients).ConfigureAwait(false);
            if (!_runtimeCompatibility.FilterRecipients(recipients))
            {
                return (false, null);
            }

            if (!TryContinuePreparedDispatch(dispatchAttempt, recipients, PairOutboundDispatchRoute.Full))
            {
                return (false, null);
            }

            _logger.LogDebug(
                "Pushing full character data {hash} to {count} users",
                payload.DataHash.Value,
                recipients.Count);
            var sent = await _apiController.PushCharacterData(payload, recipients).ConfigureAwait(false);
            if (!sent)
            {
                dispatchAttempt.RetryRecipients.AddRange(recipients);
                return (false, null);
            }

            MarkRecipientsDispatchSuccess(recipients);
            return (true, payload);
        }
        catch (MissingLocalUploadFilesException ex)
        {
            HandleMissingLocalUploadFiles(dispatchAttempt, recipients, ex);
            return (false, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Full pair dispatch failed for {count} users", recipients.Count);
            dispatchAttempt.RetryRecipients.AddRange(recipients);
            return (false, null);
        }
    }

    private async Task<(bool Sent, bool UsedFullFallback, CharacterData? FullPayload)> DispatchVisualRecipientsAsync(
        DispatchAttempt dispatchAttempt,
        List<UserData> recipients,
        PairOutboundDispatchRoute route,
        PairVisualDeltaDto? visualDelta,
        PairVisualDeltaDto? singleVisualPayload,
        Func<Task<CharacterData?>> getPreparedFullDataAsync)
    {
        if (!_runtimeCompatibility.FilterRecipients(recipients))
        {
            return (false, false, null);
        }

        if (!TryContinuePreparedDispatch(dispatchAttempt, recipients, route))
        {
            return (false, false, null);
        }

        var sent = route switch
        {
            PairOutboundDispatchRoute.VisualSingle => await TryPairPushVisualSingleWithDeltaFallbackAsync(
                dispatchAttempt,
                recipients,
                singleVisualPayload,
                visualDelta).ConfigureAwait(false),
            PairOutboundDispatchRoute.VisualBatch => await _apiController.TryPairPushVisualDelta(
                new PairOutboundDto<PairVisualDeltaDto>(recipients, visualDelta!)).ConfigureAwait(false),
            _ => false,
        };

        if (sent)
        {
            return (true, false, null);
        }

        if (!TryContinuePreparedDispatch(dispatchAttempt, recipients, route))
        {
            return (false, false, null);
        }

        _logger.LogDebug(
            "Visual delta route {route} unavailable or failed for {count} users, falling back to full push",
            route,
            recipients.Count);
        var fallbackDispatch = await DispatchPreparedFullRecipientsAsync(
            dispatchAttempt,
            recipients,
            getPreparedFullDataAsync).ConfigureAwait(false);
        return (fallbackDispatch.Sent, fallbackDispatch.Sent, fallbackDispatch.Payload);
    }

    private async Task<(bool Sent, bool UsedFullFallback, CharacterData? FullPayload, PairModDeltaDto? Payload)> DispatchModRecipientsAsync(
        DispatchAttempt dispatchAttempt,
        List<UserData> recipients,
        PairModDeltaDto modDelta,
        bool hasManipulationUpdate,
        string manipulationData,
        Func<Task<CharacterData?>> getPreparedFullDataAsync)
    {
        if (!_runtimeCompatibility.FilterRecipients(recipients))
        {
            return (false, false, null, null);
        }

        try
        {
            var payloadModDelta = modDelta;
            if (modDelta.FileReplacements.Count > 0)
            {
                payloadModDelta = await _fileTransferManager.UploadModFiles(modDelta, recipients).ConfigureAwait(false);
            }

            if (!_runtimeCompatibility.FilterRecipients(recipients))
            {
                return (false, false, null, null);
            }

            if (!TryContinuePreparedDispatch(dispatchAttempt, recipients, PairOutboundDispatchRoute.Mods))
            {
                return (false, false, null, null);
            }

            if (payloadModDelta.FileReplacements.Count == 0 && !hasManipulationUpdate)
            {
                _logger.LogDebug(
                    "Mods delta for {count} users had no sendable file payload, falling back to full push",
                    recipients.Count);
                var fullDispatch = await DispatchPreparedFullRecipientsAsync(
                    dispatchAttempt,
                    recipients,
                    getPreparedFullDataAsync).ConfigureAwait(false);
                return (fullDispatch.Sent, fullDispatch.Sent, fullDispatch.Payload, null);
            }

            var sent = await _apiController.TryPairPushModDelta(
                new UserModDataMessageDto(recipients, payloadModDelta, hasManipulationUpdate, manipulationData)).ConfigureAwait(false);
            if (sent)
            {
                return (true, false, null, payloadModDelta);
            }

            if (!TryContinuePreparedDispatch(dispatchAttempt, recipients, PairOutboundDispatchRoute.Mods))
            {
                return (false, false, null, null);
            }

            _logger.LogDebug(
                "Mods delta route unavailable or failed for {count} users, falling back to full push",
                recipients.Count);
            var fallbackDispatch = await DispatchPreparedFullRecipientsAsync(
                dispatchAttempt,
                recipients,
                getPreparedFullDataAsync).ConfigureAwait(false);
            return (fallbackDispatch.Sent, fallbackDispatch.Sent, fallbackDispatch.Payload, null);
        }
        catch (MissingLocalUploadFilesException ex)
        {
            HandleMissingLocalUploadFiles(dispatchAttempt, recipients, ex);
            return (false, false, null, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Mods pair dispatch failed for {count} users", recipients.Count);
            dispatchAttempt.RetryRecipients.AddRange(recipients);
            return (false, false, null, null);
        }
    }

    private async Task<bool> TryPairPushVisualSingleWithDeltaFallbackAsync(
        DispatchAttempt dispatchAttempt,
        List<UserData> recipients,
        PairVisualDeltaDto? singleVisualPayload,
        PairVisualDeltaDto? visualBatchFallback)
    {
        if (singleVisualPayload is null || !_runtimeCompatibility.FilterRecipients(recipients))
        {
            return false;
        }

        var sentSingle = await _apiController.TryPairPushVisualSingle(
            new PairOutboundDto<PairVisualDeltaDto>(recipients, singleVisualPayload)).ConfigureAwait(false);
        if (sentSingle)
        {
            return true;
        }

        if (!_runtimeCompatibility.FilterRecipients(recipients))
        {
            return false;
        }

        if (!_outboundUpdateIngestor.IsDispatchCurrent(dispatchAttempt.Snapshot))
        {
            return false;
        }

        var visualBatchPayload = visualBatchFallback ?? singleVisualPayload;
        return await _apiController.TryPairPushVisualDelta(
            new PairOutboundDto<PairVisualDeltaDto>(recipients, visualBatchPayload)).ConfigureAwait(false);
    }

    private bool TryContinuePreparedDispatch(
        DispatchAttempt dispatchAttempt,
        List<UserData> recipients,
        PairOutboundDispatchRoute route)
    {
        if (_outboundUpdateIngestor.IsDispatchCurrent(dispatchAttempt.Snapshot))
        {
            return true;
        }

        _logger.LogDebug(
            "Skipping stale outbound {route} payload for {count} users and retrying with current state",
            route,
            recipients.Count);
        dispatchAttempt.RetryRecipients.AddRange(recipients);
        return false;
    }

    private void HandleMissingLocalUploadFiles(
        DispatchAttempt dispatchAttempt,
        List<UserData> recipients,
        MissingLocalUploadFilesException exception)
    {
        dispatchAttempt.RequiresStateRefresh = true;
        dispatchAttempt.RetryRecipients.AddRange(recipients);
        _logger.LogWarning(
            "Refreshing outbound state because {count} required upload files are no longer available locally",
            exception.Hashes.Count);
    }

    private PairOutboundRecipientGroups PartitionRecipients(
        List<UserData> recipients,
        bool hasPreviousData,
        bool forced,
        PairOutboundDispatchPlan dispatchPlan)
    {
        List<UserData>? fullRecipients = null;
        List<UserData>? visualSingleRecipients = null;
        List<UserData>? visualBatchRecipients = null;
        List<UserData>? modRecipients = null;

        lock (_stateLock)
        {
            foreach (var recipient in recipients)
            {
                if (!_runtimeCompatibility.CanSync(recipient.UID))
                {
                    continue;
                }

                if (_recipientPendingFullSyncState.Contains(recipient.UID))
                {
                    (fullRecipients ??= []).Add(recipient);
                    continue;
                }

                var supportsDeltaUpdates = _pairManager.GetPairByUID(recipient.UID)?.Capabilities?.DeltaUpdates ?? false;
                var hasFullBaseline = _recipientFullSyncState.Contains(recipient.UID);
                var route = PairOutboundDispatchRules.ResolveRecipientRoute(
                    hasPreviousData: hasPreviousData,
                    forced: forced,
                    hasFullBaseline: hasFullBaseline,
                    pairSupportsDeltaUpdates: supportsDeltaUpdates,
                    dispatchPlan: dispatchPlan);
                switch (route)
                {
                    case PairOutboundDispatchRoute.Full:
                        (fullRecipients ??= []).Add(recipient);
                        break;
                    case PairOutboundDispatchRoute.VisualSingle:
                        (visualSingleRecipients ??= []).Add(recipient);
                        break;
                    case PairOutboundDispatchRoute.VisualBatch:
                        (visualBatchRecipients ??= []).Add(recipient);
                        break;
                    case PairOutboundDispatchRoute.Mods:
                        (modRecipients ??= []).Add(recipient);
                        break;
                    case PairOutboundDispatchRoute.None:
                    default:
                        break;
                }
            }
        }

        return new PairOutboundRecipientGroups(
            fullRecipients ?? [],
            visualSingleRecipients ?? [],
            visualBatchRecipients ?? [],
            modRecipients ?? []);
    }

    private void MarkRecipientsDispatchSuccess(IEnumerable<UserData> recipients)
    {
        lock (_stateLock)
        {
            foreach (var recipient in recipients)
            {
                _recipientPendingFullSyncState.Remove(recipient.UID);
                _recipientFullSyncState.Add(recipient.UID);
            }
        }
    }

    private void RequeueRecipients(
        IEnumerable<UserData> recipients,
        bool clearFullSyncState = false,
        bool scheduleRetry = true)
    {
        var queuedAny = false;
        lock (_stateLock)
        {
            foreach (var recipient in recipients)
            {
                if (!_runtimeCompatibility.CanSync(recipient.UID))
                {
                    _usersToPushDataTo.Remove(recipient);
                    _recipientPendingFullSyncState.Remove(recipient.UID);
                    _recipientFullSyncState.Remove(recipient.UID);
                    continue;
                }

                _usersToPushDataTo.Remove(recipient);
                if (_usersToPushDataTo.Add(recipient))
                {
                    queuedAny = true;
                }

                if (clearFullSyncState)
                {
                    _recipientFullSyncState.Remove(recipient.UID);
                }
            }
        }

        if (queuedAny && scheduleRetry)
        {
            _mediator.Publish(new PairOutboundRetryRequestedMessage(RetryDispatchDelay));
        }
    }

    private static PairVisualDeltaDto? ResolveVisualCommitDelta(
        bool usedSingleRoute,
        PairVisualDeltaDto? visualBatchPayload,
        PairVisualDeltaDto? singleVisualPayload)
    {
        if (!usedSingleRoute)
        {
            return visualBatchPayload;
        }

        return singleVisualPayload;
    }

    private static PairVisualDeltaDto CreateSingleVisualPayload(PairVisualDeltaEntryDto singleVisualEntry)
        => new([singleVisualEntry]);

    private static PairVisualDeltaDto? AppendManipulationCommitDelta(
        PairVisualDeltaDto? visualCommitDelta,
        bool includeManipulation,
        string manipulationData)
    {
        if (!includeManipulation)
        {
            return visualCommitDelta;
        }

        var entries = visualCommitDelta?.Entries is { Count: > 0 }
            ? new List<PairVisualDeltaEntryDto>(visualCommitDelta.Entries)
            : [];

        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Type == PairChangeType.Manipulation)
            {
                return visualCommitDelta;
            }
        }

        entries.Add(PairChangeTypeRules.CreateVisualEntry(PairChangeType.Manipulation, ObjectKind.Player, manipulationData));
        return new PairVisualDeltaDto(entries);
    }

}
