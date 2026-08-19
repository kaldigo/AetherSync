using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using LightlessSync.Interop;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.ActorTracking;

/// <summary> coordinates actor draw state waits and global draw-block checks </summary>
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

    private readonly ActorRuntimeStateCache _runtimeStates = new(actorObjectService);
    private readonly GlobalDrawBlockTracker _globalDrawBlock = new(DefaultPollIntervalMs);

    private bool IsGlobalDrawBlocked => _globalDrawBlock.IsActive;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        framework.Update += OnFrameworkUpdate;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        framework.Update -= OnFrameworkUpdate;
        _runtimeStates.Clear();
        _globalDrawBlock.Clear();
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
        var invoked = await framework.RunOnTick(() =>
        {
            if (handler.GetGameObject() is not ICharacter character)
                return false;

            action(character);
            return true;
        }, cancellationToken: token).ConfigureAwait(false);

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
            ? _globalDrawBlock.BeginWait(options.PollIntervalMs)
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
                    if (ShouldStopForUnavailableTarget(options, query.Address))
                    {
                        callerLogger.LogTrace(
                            "[{operationId}] Draw wait stopped because {handler} is no longer available",
                            operationId,
                            handler);
                        return false;
                    }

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

        var runtimeState = await _runtimeStates.GetAsync(address).ConfigureAwait(false);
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

        _globalDrawBlock.SetActive(drawingDetected);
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

    private static bool IsGlobalDrawBlockCondition(NativeObjectDrawCondition drawCondition)
        => drawCondition is NativeObjectDrawCondition.RenderFlags
            or NativeObjectDrawCondition.ModelInSlotLoaded
            or NativeObjectDrawCondition.ModelFilesInSlotLoaded;

    internal static bool ShouldStopForUnavailableTarget(ActorDrawWaitOptions options, nint address)
        => options.StopWhenTargetUnavailable && address == nint.Zero;

    private static Task DelayAsync(int delayMs, CancellationToken token)
        => delayMs > 0 ? Task.Delay(delayMs, token) : Task.CompletedTask;

    private void InvalidateRuntimeState(nint address)
    {
        _runtimeStates.Invalidate(address);
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.ActorReadinessUpdate);
        var frame = _runtimeStates.AdvanceFrame();
        var scanGlobalDrawBlock = _globalDrawBlock.TryConsumeScan(out var hasGlobalDrawBlockWaiters);
        if (scanGlobalDrawBlock)
        {
            performanceCollector.LogPerformance(this, $"GlobalDrawBlockScan",
                UpdateGlobalDrawBlockState);
        }
        else if (!hasGlobalDrawBlockWaiters)
        {
            _globalDrawBlock.ClearActiveState();
        }

        _runtimeStates.Prune(frame);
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

    /// <summary> controls how actor draw waits query and retry draw state </summary>
    public readonly record struct ActorDrawWaitOptions(
        int TimeoutMs,
        int PollIntervalMs,
        int InitialDelayMs,
        bool WaitForDrawObjectLink,
        bool IncludeGlobalDrawBlock,
        bool StopWhenTargetUnavailable,
        int GlobalBlockRetryLimit,
        int GlobalBlockRetryDelayMs)
    {
        public static ActorDrawWaitOptions TargetOnly(int timeoutMs, int pollIntervalMs = DefaultPollIntervalMs)
            => new(timeoutMs, pollIntervalMs, InitialDelayMs: 0, WaitForDrawObjectLink: true, IncludeGlobalDrawBlock: false, StopWhenTargetUnavailable: false, GlobalBlockRetryLimit: 0, DefaultGlobalBlockRetryDelayMs);

        public static ActorDrawWaitOptions AfterMutation(int timeoutMs, int pollIntervalMs = DefaultPollIntervalMs)
            => new(timeoutMs, pollIntervalMs, InitialDelayMs: pollIntervalMs, WaitForDrawObjectLink: true, IncludeGlobalDrawBlock: false, StopWhenTargetUnavailable: true, GlobalBlockRetryLimit: 0, DefaultGlobalBlockRetryDelayMs);

        public static ActorDrawWaitOptions WithGlobalBlockRetry(int timeoutMs, int pollIntervalMs = DefaultPollIntervalMs)
            => new(timeoutMs, pollIntervalMs, InitialDelayMs: pollIntervalMs, WaitForDrawObjectLink: true, IncludeGlobalDrawBlock: true, StopWhenTargetUnavailable: false, GlobalBlockRetryLimit: 2, DefaultGlobalBlockRetryDelayMs);
    }
}
