using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.RuntimeCompatibility;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

internal sealed class PairRuntimeCompatibilityCoordinator : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly RuntimeCompatibilityService         _runtimeCompatibility;
    private readonly PairManager                         _pairManager;
    private readonly ActorObjectService                  _actorObjectService;
    private readonly ApiController                       _apiController;
    private readonly Lock                                _stateLock = new();
    private readonly Dictionary<string, Task>            _activePairCleanups = new(StringComparer.Ordinal);

    private Task _globalCleanupTask = Task.CompletedTask;
    private long _globalStateGeneration;

    public PairRuntimeCompatibilityCoordinator(
        ILogger<PairRuntimeCompatibilityCoordinator> logger,
        RuntimeCompatibilityService runtimeCompatibility,
        PairManager pairManager,
        ActorObjectService actorObjectService,
        ApiController apiController,
        LightlessMediator mediator) : base(logger, mediator)
    {
        _runtimeCompatibility = runtimeCompatibility;
        _pairManager          = pairManager;
        _actorObjectService   = actorObjectService;
        _apiController        = apiController;

        Mediator.Subscribe<RuntimeCompatibilityChangedMessage>(this, HandleCompatibilityChanged);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_runtimeCompatibility.IsSyncSuspended)
        {
            SuspendAllPairs();
            _pairManager.PublishRuntimeStateChanged();
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;

    private void HandleCompatibilityChanged(RuntimeCompatibilityChangedMessage message)
    {
        if (message.IsSuspended != _runtimeCompatibility.IsSyncSuspended)
        {
            return;
        }

        if (message.IsSuspended)
        {
            SuspendAllPairs();
        }
        else
        {
            ResumeAllPairs();
        }

        _pairManager.PublishRuntimeStateChanged();
    }

    private void SuspendAllPairs()
    {
        Logger.LogWarning("Pausing local pair runtimes because {reason}", _runtimeCompatibility.SuspensionReason);
        _pairManager.ClearPendingSyncWork();

        var cleanupTasks = _pairManager.SnapshotPairsForRuntimeCleanup()
            .Where(pair => !_runtimeCompatibility.IsPairSuspended(pair.UserData.UID))
            .Select(pair => StartPairCleanup(pair, "runtime compatibility suspension"))
            .ToArray();
        var cleanupTask = Task.WhenAll(cleanupTasks);

        lock (_stateLock)
        {
            ++_globalStateGeneration;
            _globalCleanupTask = cleanupTask;
        }
    }

    private void ResumeAllPairs()
    {
        Logger.LogInformation("Restoring local pair runtimes after runtime compatibility suspension cleared");

        Task cleanupTask;
        long generation;
        lock (_stateLock)
        {
            cleanupTask = _globalCleanupTask;
            generation  = _globalStateGeneration;
        }

        _ = ResumeAfterCleanupAsync(cleanupTask, generation);
    }

    internal bool TryGetPairUidByObjectIndex(ushort objectIndex, out string pairUid)
    {
        if (_actorObjectService.TryGetVisiblePlayerByObjectIndex(objectIndex, out var descriptor)
            && !string.IsNullOrWhiteSpace(descriptor.HashedContentId)
            && _pairManager.GetPairForRuntimeCleanupByIdent(descriptor.HashedContentId) is { } pair)
        {
            pairUid = pair.UserData.UID;
            return true;
        }

        pairUid = string.Empty;
        return false;
    }

    internal bool TrySuspendPair(string uid, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        var pair = _pairManager.GetPairForRuntimeCleanup(uid);
        if (pair is null)
        {
            return false;
        }

        if (!_runtimeCompatibility.TrySuspendPair(uid))
        {
            return true;
        }

        Logger.LogWarning("Suspending pair {uid}: {reason}", uid, reason);
        _ = StartPairCleanup(pair, reason);
        Mediator.Publish(new NotificationMessage(
            "Pair sync stopped",
            $"Sync with {pair.UserData.AliasOrUID} was stopped.",
            NotificationType.Warning,
            RuntimeCompatibilityService.WarningNotificationDuration));
        _pairManager.PublishRuntimeStateChanged();
        return true;
    }

    private Task StartPairCleanup(Pair pair, string reason)
    {
        _pairManager.DeactivatePairRuntime(pair);
        var uid = pair.UserData.UID;
        TaskCompletionSource completion;
        lock (_stateLock)
        {
            if (_activePairCleanups.TryGetValue(uid, out var active))
            {
                return active;
            }

            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _activePairCleanups.Add(uid, completion.Task);
            _runtimeCompatibility.BeginPairCleanup(uid);
        }

        _ = CompletePairCleanupAsync(pair, reason, completion);
        return completion.Task;
    }

    private async Task CompletePairCleanupAsync(Pair pair, string reason, TaskCompletionSource completion)
    {
        var uid = pair.UserData.UID;
        try
        {
            await pair.ClearRuntimeDataAsync(reason, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed cleaning up pair runtime for {uid} during {reason}", uid, reason);
        }
        finally
        {
            lock (_stateLock)
            {
                _activePairCleanups.Remove(uid);
                _runtimeCompatibility.EndPairCleanup(uid);
                completion.TrySetResult();
            }
        }
    }

    private async Task ResumeAfterCleanupAsync(Task cleanupTask, long generation)
    {
        await cleanupTask.ConfigureAwait(false);

        lock (_stateLock)
        {
            if (generation != _globalStateGeneration || _runtimeCompatibility.IsSyncSuspended)
            {
                return;
            }
        }

        _apiController.RequestPairInboundFullReseed("runtime compatibility suspension cleared");
    }
}
