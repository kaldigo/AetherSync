using System.Collections.Concurrent;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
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
    DrawObjectTrackingService drawObjectTracking) : IHostedService
{
    private const int DefaultPollIntervalMs = 250;
    private const int DefaultGlobalBlockRetryDelayMs = 750;
    private const int MaxRuntimeStateCacheEntries = 256;

    private readonly TaskRegistry<nint> _runtimeStateQueries = new();
    private readonly ConcurrentDictionary<nint, CachedRuntimeState> _runtimeStateCache = new();
    private long _frame;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        framework.Update += OnFrameworkUpdate;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        framework.Update -= OnFrameworkUpdate;
        _runtimeStateCache.Clear();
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
        CancellationToken token = default,
        Func<bool>? isGlobalDrawBlocked = null)
    {
        if (!clientState.IsLoggedIn)
            return true;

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
                        query = await QueryAsync(handler, options.IncludeGlobalDrawBlock, isGlobalDrawBlocked).ConfigureAwait(false);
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

                var globalBlockActive = options.IncludeGlobalDrawBlock && (isGlobalDrawBlocked?.Invoke() ?? false);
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
        bool includeGlobalDrawBlock,
        Func<bool>? isGlobalDrawBlocked)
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
        var globalDrawing = includeGlobalDrawBlock && (isGlobalDrawBlocked?.Invoke() ?? false);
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

    private static Task DelayAsync(int delayMs, CancellationToken token)
        => delayMs > 0 ? Task.Delay(delayMs, token) : Task.CompletedTask;

    private void InvalidateRuntimeState(nint address)
    {
        if (address != nint.Zero)
        {
            _runtimeStateCache.TryRemove(address, out var _);
        }
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        var frame = Interlocked.Increment(ref _frame);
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
