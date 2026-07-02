using System.Collections.Concurrent;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using LightlessSync.Interop;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.ActorTracking;

/// <summary> centralizes actor draw state waits and per frame runtime state caching </summary>
public sealed class ActorDrawReadinessService(
    IFramework framework,
    IClientState clientState,
    ActorObjectService actorObjectService,
    DrawObjectTrackingService drawObjectTracking,
    BlockedCharacterHandler blockedCharacterHandler,
    PerformanceCollectorService performanceCollector) : IHostedService
{
    private const int DefaultPollIntervalMs = 250;
    private const int DefaultGlobalBlockRetryDelayMs = 750;
    private const int MaxRuntimeStateCacheEntries = 256;

    private readonly TaskRegistry<nint> _runtimeStateQueries = new();
    private readonly ConcurrentDictionary<nint, CachedRuntimeState> _runtimeStateCache = new();
    private readonly Lock _globalDrawBlockWaitLock = new();
    private readonly SortedDictionary<int, int> _globalDrawBlockScanIntervals = new();
    private long _frame;
    private bool _globalDrawBlockActive;
    private long _nextGlobalDrawBlockScanTick;
    private int _globalDrawBlockWaitCount;

    private bool IsGlobalDrawBlocked => Volatile.Read(ref _globalDrawBlockActive);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        framework.Update += OnFrameworkUpdate;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        framework.Update -= OnFrameworkUpdate;
        _runtimeStateCache.Clear();
        ClearGlobalDrawBlockWaits();
        ClearGlobalDrawBlockState();
        return Task.CompletedTask;
    }

    public async Task<bool> InvokeOnFrameworkWhenNotDrawingAsync(
        ILogger callerLogger,
        GameObjectHandler handler,
        Guid operationId,
        Action<ICharacter> action,
        int timeoutMs,
        CancellationToken token)
    {
        var ready = await WaitUntilNotDrawingAsync(
            callerLogger,
            handler,
            operationId,
            ActorDrawWaitOptions.TargetOnly(timeoutMs),
            token).ConfigureAwait(false);
        if (!ready)
            return false;

        var actionAddress = handler.Address;
        var invoked = await framework.RunOnFrameworkThread(() =>
        {
            if (handler.GetGameObject() is not ICharacter character)
                return false;

            action(character);
            return true;
        }).ConfigureAwait(false);

        InvalidateRuntimeState(actionAddress);
        return invoked;
    }

    public async Task<bool> WaitUntilNotDrawingAsync(
        ILogger callerLogger,
        GameObjectHandler handler,
        Guid operationId,
        ActorDrawWaitOptions options,
        CancellationToken token = default)
    {
        if (!clientState.IsLoggedIn)
            return true;

        using var globalDrawBlockWait = options.IncludeGlobalDrawBlock
            ? BeginGlobalDrawBlockWait(options.PollIntervalMs)
            : default;

        using var drawWaitProfile = OperationTimingProfile.MeasureCurrent("draw.wait");
        var maxAttempts = Math.Max(1, options.GlobalBlockRetryLimit + 1);

        using (OperationTimingProfile.MeasureCurrent("draw.link_wait"))
        {
            await WaitForDrawObjectLinkAsync(handler, options, token).ConfigureAwait(false);
        }

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var waitedMs = 0;
            var lastQuery = ActorDrawQuery.Empty;
            try
            {
                callerLogger.LogTrace(
                    "[{operationId}] Starting draw wait for {handler} (attempt {attempt}/{maxAttempts})",
                    operationId,
                    handler,
                    attempt,
                    maxAttempts);

                await DelayAsync(options.InitialDelayMs, token).ConfigureAwait(false);
                waitedMs += options.InitialDelayMs;

                while (!token.IsCancellationRequested && waitedMs < options.TimeoutMs)
                {
                    ActorDrawQuery query;
                    using (OperationTimingProfile.MeasureCurrent("draw.poll"))
                    {
                        query = await QueryAsync(handler, options.IncludeGlobalDrawBlock).ConfigureAwait(false);
                    }

                    lastQuery = query;
                    if (!query.IsDrawing)
                    {
                        if (waitedMs >= Math.Min(options.TimeoutMs, 1000))
                        {
                            callerLogger.LogDebug(
                                "[{operationId}] Draw wait completed after {waitedMs}ms for {handler} (address=0x{address:X}, objectIndex={objectIndex}, condition={condition}, globalBlock={globalBlock})",
                                operationId,
                                waitedMs,
                                handler,
                                (long)query.Address,
                                query.ObjectIndex,
                                query.DrawCondition,
                                query.GlobalBlockActive);
                        }

                        callerLogger.LogTrace("[{operationId}] Finished drawing after {waitedMs}ms", operationId, waitedMs);
                        return true;
                    }

                    callerLogger.LogTrace(
                        "[{operationId}] Waiting for {handler} to finish drawing ({condition}, globalBlock={globalBlock})",
                        operationId,
                        handler,
                        query.DrawCondition,
                        query.GlobalBlockActive);
                    waitedMs += options.PollIntervalMs;
                    await DelayAsync(options.PollIntervalMs, token).ConfigureAwait(false);
                }

                if (token.IsCancellationRequested)
                {
                    callerLogger.LogTrace("[{operationId}] Draw wait canceled after {waitedMs}ms for {handler}", operationId, waitedMs, handler);
                    return false;
                }

                var globalBlockActive = options.IncludeGlobalDrawBlock && IsGlobalDrawBlocked;
                if (!globalBlockActive || attempt >= maxAttempts)
                {
                    callerLogger.LogDebug(
                        "[{operationId}] Draw wait timeout for {handler} after {waitedMs}ms (condition={condition}, address=0x{address:X}, objectIndex={objectIndex}, globalBlock={globalBlock}, attempts={attempt}/{maxAttempts})",
                        operationId,
                        handler,
                        waitedMs,
                        lastQuery.DrawCondition,
                        (long)lastQuery.Address,
                        lastQuery.ObjectIndex,
                        globalBlockActive || lastQuery.GlobalBlockActive,
                        attempt,
                        maxAttempts);
                    return false;
                }

                callerLogger.LogDebug(
                    "[{operationId}] Draw wait timed out for {handler} with global draw block active; retrying in {delayMs}ms ({attempt}/{maxAttempts})",
                    operationId,
                    handler,
                    options.GlobalBlockRetryDelayMs,
                    attempt,
                    maxAttempts);
                await Task.Delay(options.GlobalBlockRetryDelayMs, token).ConfigureAwait(false);
            }
            catch (AccessViolationException ex)
            {
                callerLogger.LogWarning(ex, "Error accessing {handler}, object does not exist anymore?", handler);
                return false;
            }
            catch (OperationCanceledException)
            {
                callerLogger.LogTrace("[{operationId}] Draw wait canceled for {handler}", operationId, handler);
                return false;
            }
        }

        return false;
    }

    private async Task<ActorDrawQuery> QueryAsync(
        GameObjectHandler handler,
        bool includeGlobalDrawBlock)
    {
        var address = handler.Address;
        if (address == nint.Zero)
            return new ActorDrawQuery(address, 0, NativeObjectDrawCondition.ObjectZero, IsDrawing: true, GlobalBlockActive: false);

        var runtimeState = await GetRuntimeStateAsync(address).ConfigureAwait(false);
        if (runtimeState.Success)
        {
            handler.ApplyRuntimeState(runtimeState.State);
        }

        var targetDrawing = !runtimeState.Success || !runtimeState.State.IsReady;
        var globalDrawing = includeGlobalDrawBlock && IsGlobalDrawBlocked;
        return new ActorDrawQuery(
            runtimeState.Success ? runtimeState.State.Address : address,
            runtimeState.Success ? runtimeState.State.ObjectIndex : (ushort)0,
            runtimeState.Success ? runtimeState.State.DrawCondition : NativeObjectDrawCondition.ObjectZero,
            targetDrawing || globalDrawing,
            globalDrawing);
    }

    private async Task<RuntimeStateQuery> GetRuntimeStateAsync(nint address)
    {
        var frame = Volatile.Read(ref _frame);
        if (_runtimeStateCache.TryGetValue(address, out var cached) && cached.Frame == frame)
            return cached.Query;

        return await _runtimeStateQueries
            .GetOrStart(address, () => QueryRuntimeStateAsync(address, frame))
            .ConfigureAwait(false);
    }

    private async Task<RuntimeStateQuery> QueryRuntimeStateAsync(nint address, long frame)
    {
        var result = await actorObjectService.TryGetObjectRuntimeStateAsync(address).ConfigureAwait(false);
        var query = new RuntimeStateQuery(result.Success, result.State);
        _runtimeStateCache[address] = new CachedRuntimeState(frame, query);
        return query;
    }

    private async Task WaitForDrawObjectLinkAsync(GameObjectHandler handler, ActorDrawWaitOptions options, CancellationToken token)
    {
        var address = handler.Address;
        if (!options.WaitForDrawObjectLink
            || !drawObjectTracking.HooksActive
            || address == nint.Zero
            || drawObjectTracking.HasDrawObjectLinked(address))
        {
            return;
        }

        var minLinkTimeout = Math.Min(options.PollIntervalMs, 3000);
        var linkTimeout = Math.Clamp(options.TimeoutMs / 4, minLinkTimeout, 3000);
        await drawObjectTracking.WaitForDrawObjectLinkedAsync(address, linkTimeout, token).ConfigureAwait(false);
    }

    private unsafe void UpdateGlobalDrawBlockState()
    {
        var drawingDetected = false;
        if (clientState.IsLoggedIn)
        {
            if (NativeGameObjectUtils.TryGetLocalPlayer(out var localPlayer) && localPlayer != null)
            {
                var localAddress = (nint)localPlayer;
                if (localAddress != nint.Zero)
                {
                    drawingDetected = IsActorDrawing(localAddress, skipBlockList: true);
                }
            }

            if (!drawingDetected)
            {
                if (actorObjectService.DrawHooksActive)
                {
                    performanceCollector.LogPerformance(this, $"GlobalDrawBlockScan>RenderedPlayers",
                        () => drawingDetected = ScanRenderedPlayers());
                }
                else
                {
                    performanceCollector.LogPerformance(this, $"GlobalDrawBlockScan>TrackedPlayers",
                        () => drawingDetected = ScanTrackedPlayers());
                }
            }
        }

        Volatile.Write(ref _globalDrawBlockActive, drawingDetected);
    }

    private bool ScanRenderedPlayers()
    {
        var playerAddresses = actorObjectService.RenderedPlayerAddresses;
        if (playerAddresses.Count == 0)
        {
            return ScanTrackedPlayers();
        }

        for (var i = 0; i < playerAddresses.Count; i++)
        {
            var playerAddress = playerAddresses[i];
            if (playerAddress == nint.Zero)
            {
                continue;
            }

            if (!actorObjectService.TryGetTrackedDescriptor(playerAddress, out var actor))
            {
                continue;
            }

            if (IsActorDrawing(actor))
                return true;
        }

        return false;
    }

    private bool ScanTrackedPlayers()
    {
        var playerDescriptors = actorObjectService.PlayerDescriptors;
        for (var i = 0; i < playerDescriptors.Count; i++)
        {
            if (IsActorDrawing(playerDescriptors[i]))
                return true;
        }

        return false;
    }

    private bool IsActorDrawing(ActorObjectService.ActorDescriptor actor)
    {
        if (actor.ObjectIndex >= GposeIndexUtils.GposeCameraIndex)
        {
            return false;
        }

        return IsActorDrawing(actor.Address, skipBlockList: false);
    }

    private bool IsActorDrawing(nint address, bool skipBlockList)
    {
        if (address == nint.Zero)
        {
            return false;
        }

        if (!actorObjectService.TryGetObjectRuntimeStateOnFrameworkThread(address, out var runtimeState))
        {
            return false;
        }

        if (!skipBlockList && IsBlockedActor(address, runtimeState.ObjectIndex))
            return false;

        return IsGlobalDrawBlockCondition(runtimeState.DrawCondition);
    }

    private bool IsBlockedActor(nint address, ushort objectIndex)
        => blockedCharacterHandler.IsCharacterBlocked(address, objectIndex, out var firstTime, out _)
            && firstTime;

    private void ClearGlobalDrawBlockState()
        => Volatile.Write(ref _globalDrawBlockActive, false);

    private static bool IsGlobalDrawBlockCondition(NativeObjectDrawCondition drawCondition)
        => drawCondition is NativeObjectDrawCondition.RenderFlags
            or NativeObjectDrawCondition.ModelInSlotLoaded
            or NativeObjectDrawCondition.ModelFilesInSlotLoaded;

    private static Task DelayAsync(int delayMs, CancellationToken token)
        => delayMs > 0 ? Task.Delay(delayMs, token) : Task.CompletedTask;

    private void InvalidateRuntimeState(nint address)
    {
        if (address != nint.Zero)
        {
            _runtimeStateCache.TryRemove(address, out var _);
        }
    }

    private GlobalDrawBlockWaitScope BeginGlobalDrawBlockWait(int pollIntervalMs)
    {
        var scanIntervalMs = Math.Max(1, pollIntervalMs);
        lock (_globalDrawBlockWaitLock)
        {
            _globalDrawBlockWaitCount++;
            _globalDrawBlockScanIntervals.TryGetValue(scanIntervalMs, out var count);
            _globalDrawBlockScanIntervals[scanIntervalMs] = count + 1;

            _nextGlobalDrawBlockScanTick = 0;
        }

        return new GlobalDrawBlockWaitScope(this, scanIntervalMs);
    }

    private void EndGlobalDrawBlockWait(int pollIntervalMs)
    {
        lock (_globalDrawBlockWaitLock)
        {
            if (_globalDrawBlockWaitCount > 0)
                _globalDrawBlockWaitCount--;

            if (_globalDrawBlockScanIntervals.TryGetValue(pollIntervalMs, out var count))
            {
                if (count <= 1)
                {
                    _globalDrawBlockScanIntervals.Remove(pollIntervalMs);
                }
                else
                {
                    _globalDrawBlockScanIntervals[pollIntervalMs] = count - 1;
                }
            }

            if (_globalDrawBlockWaitCount != 0)
                return;

            _globalDrawBlockScanIntervals.Clear();
            _nextGlobalDrawBlockScanTick = 0;
        }
    }

    private void ClearGlobalDrawBlockWaits()
    {
        lock (_globalDrawBlockWaitLock)
        {
            _globalDrawBlockWaitCount = 0;
            _globalDrawBlockScanIntervals.Clear();
            _nextGlobalDrawBlockScanTick = 0;
        }
    }

    private bool TryConsumeGlobalDrawBlockScan(out bool hasWaiters)
    {
        var now = Environment.TickCount64;
        lock (_globalDrawBlockWaitLock)
        {
            hasWaiters = _globalDrawBlockWaitCount > 0;
            if (!hasWaiters)
                return false;

            if (_nextGlobalDrawBlockScanTick > now)
                return false;

            var scanIntervalMs = _globalDrawBlockScanIntervals.Count > 0
                ? _globalDrawBlockScanIntervals.First().Key
                : DefaultPollIntervalMs;
            _nextGlobalDrawBlockScanTick = now + scanIntervalMs;
            return true;
        }
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        var frame = Interlocked.Increment(ref _frame);
        var scanGlobalDrawBlock = TryConsumeGlobalDrawBlockScan(out var hasGlobalDrawBlockWaiters);
        if (scanGlobalDrawBlock)
        {
            performanceCollector.LogPerformance(this, $"GlobalDrawBlockScan",
                UpdateGlobalDrawBlockState);
        }
        else if (!hasGlobalDrawBlockWaiters)
        {
            ClearGlobalDrawBlockState();
        }

        if ((frame & 0x3F) != 0 || _runtimeStateCache.Count <= MaxRuntimeStateCacheEntries)
            return;

        foreach (var (address, cached) in _runtimeStateCache)
        {
            if (cached.Frame < frame - 2)
            {
                _runtimeStateCache.TryRemove(address, out var _);
            }
        }
    }

    private readonly record struct ActorDrawQuery(
        nint Address,
        ushort ObjectIndex,
        NativeObjectDrawCondition DrawCondition,
        bool IsDrawing,
        bool GlobalBlockActive)
    {
        public static ActorDrawQuery Empty => new(nint.Zero, 0, NativeObjectDrawCondition.ObjectZero, IsDrawing: true, GlobalBlockActive: false);
    }
    private readonly record struct RuntimeStateQuery(bool Success, ActorObjectService.ObjectRuntimeState State);
    private readonly record struct CachedRuntimeState(long Frame, RuntimeStateQuery Query);

    private readonly struct GlobalDrawBlockWaitScope(ActorDrawReadinessService? owner, int pollIntervalMs) : IDisposable
    {
        public void Dispose()
        {
            if (owner != null)
                owner.EndGlobalDrawBlockWait(pollIntervalMs);
        }
    }

    /// <summary> controls how actor draw waits query and retry draw state </summary>
    public readonly record struct ActorDrawWaitOptions(
        int TimeoutMs,
        int PollIntervalMs,
        int InitialDelayMs,
        bool WaitForDrawObjectLink,
        bool IncludeGlobalDrawBlock,
        int GlobalBlockRetryLimit,
        int GlobalBlockRetryDelayMs)
    {
        public static ActorDrawWaitOptions TargetOnly(int timeoutMs, int pollIntervalMs = DefaultPollIntervalMs)
            => new(timeoutMs, pollIntervalMs, InitialDelayMs: 0, WaitForDrawObjectLink: true, IncludeGlobalDrawBlock: false, GlobalBlockRetryLimit: 0, DefaultGlobalBlockRetryDelayMs);

        public static ActorDrawWaitOptions AfterMutation(int timeoutMs, int pollIntervalMs = DefaultPollIntervalMs)
            => new(timeoutMs, pollIntervalMs, InitialDelayMs: pollIntervalMs, WaitForDrawObjectLink: true, IncludeGlobalDrawBlock: false, GlobalBlockRetryLimit: 0, DefaultGlobalBlockRetryDelayMs);

        public static ActorDrawWaitOptions WithGlobalBlockRetry(int timeoutMs, int pollIntervalMs = DefaultPollIntervalMs)
            => new(timeoutMs, pollIntervalMs, InitialDelayMs: pollIntervalMs, WaitForDrawObjectLink: true, IncludeGlobalDrawBlock: true, GlobalBlockRetryLimit: 2, DefaultGlobalBlockRetryDelayMs);
    }
}
