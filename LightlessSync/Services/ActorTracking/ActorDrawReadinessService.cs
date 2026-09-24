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

    private readonly GlobalDrawBlockTracker _globalDrawBlock = new(DefaultPollIntervalMs);
    private readonly ActorRuntimeStateCache _runtimeStates = new(address =>
        actorObjectService.TryGetObjectRuntimeStateOnFrameworkThread(address, out var state) ? state : null);

    private bool IsGlobalDrawBlocked => _globalDrawBlock.IsActive;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        framework.Update += OnFrameworkUpdate;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        framework.Update -= OnFrameworkUpdate;
        _globalDrawBlock.Clear();
        return Task.CompletedTask;
    }

    public Task<bool> InvokeOnFrameworkWhenNotDrawingAsync(
        ILogger callerLogger,
        GameObjectHandler handler,
        Guid operationId,
        Action<ICharacter> action,
        int timeoutMs,
        CancellationToken token)
    {
        return WaitForReadinessAsync(callerLogger, handler, operationId, ActorDrawWaitOptions.TargetOnly(timeoutMs),
            action, token);
    }

    public Task<bool> WaitUntilNotDrawingAsync(
        ILogger callerLogger,
        GameObjectHandler handler,
        Guid operationId,
        ActorDrawWaitOptions options,
        CancellationToken token = default)
    {
        return WaitForReadinessAsync(callerLogger, handler, operationId, options, null, token);
    }

    private async Task<bool> WaitForReadinessAsync(ILogger callerLogger, GameObjectHandler handler, Guid operationId,
        ActorDrawWaitOptions options, Action<ICharacter>? action, CancellationToken token)
    {
        if (!clientState.IsLoggedIn)
            return action is null;

        GameObjectHandler.ObjectIdentity? target = framework.IsInFrameworkUpdateThread
            ? handler.CaptureIdentity()
            : await framework.RunOnTick(handler.CaptureIdentity, cancellationToken: token).ConfigureAwait(false);
        if (!target.Value.IsPresent)
            target = null;

        ActorDrawQuery PollOnFrameworkThread()
            => QueryOnFrameworkThread(handler, ref target, options.IncludeGlobalDrawBlock, action, token);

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
                        query = framework.IsInFrameworkUpdateThread
                            ? PollOnFrameworkThread()
                            : await framework.RunOnTick(PollOnFrameworkThread, cancellationToken: token)
                                .ConfigureAwait(false);
                    }

                    lastQuery = query;
                    if (query.TargetChanged || ShouldStopForUnavailableTarget(options, query.Address))
                    {
                        callerLogger.LogTrace(
                            "[{operationId}] Draw wait stopped because {handler} changed or is no longer available",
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

    private ActorDrawQuery QueryOnFrameworkThread(GameObjectHandler handler,
        ref GameObjectHandler.ObjectIdentity? target, bool includeGlobalDrawBlock, Action<ICharacter>? action,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var current = handler.CaptureIdentity();
        if (!current.IsPresent)
            return ActorDrawQuery.Empty with { TargetChanged = target.HasValue };

        target ??= current;
        if (!target.Value.IsSameActor(current) || handler.GetGameObject() is not ICharacter character ||
            character.Address != current.Address || character.ObjectIndex != current.ObjectIndex ||
            character.GameObjectId != current.GameObjectId || character.EntityId != current.EntityId)
        {
            return ActorDrawQuery.Empty with { TargetChanged = true };
        }

        var globalDrawing = includeGlobalDrawBlock && IsGlobalDrawBlocked;
        if (action is null)
        {
            var state = _runtimeStates.ReadForPolling(current, framework.LastUpdateUTC);
            return EvaluateReadiness(target.Value, current, state, globalDrawing, null, token);
        }

        var expected = target.Value;
        return _runtimeStates.WithFreshState(current, state =>
            EvaluateReadiness(expected, current, state, globalDrawing, () => action(character), token));
    }

    internal static ActorDrawQuery EvaluateReadiness(GameObjectHandler.ObjectIdentity target,
        GameObjectHandler.ObjectIdentity current, ActorObjectService.ObjectRuntimeState? state, bool globalDrawing,
        Action? action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!target.IsPresent || !target.IsSameActor(current))
            return ActorDrawQuery.Empty with { TargetChanged = true };

        if (state is not { } runtimeState)
            return new ActorDrawQuery(current.Address, current.ObjectIndex, NativeObjectDrawCondition.ObjectZero,
                IsDrawing: true, globalDrawing);

        if (runtimeState.Address != current.Address || runtimeState.ObjectIndex != current.ObjectIndex)
            return ActorDrawQuery.Empty with { TargetChanged = true };

        var drawing = !runtimeState.IsReady || globalDrawing;
        if (!drawing)
        {
            action?.Invoke();
        }

        return new ActorDrawQuery(
            runtimeState.Address,
            runtimeState.ObjectIndex,
            runtimeState.DrawCondition,
            drawing,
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
            if (actorObjectService.TryGetLiveLocalPlayer(out var localPlayer))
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

    private void OnFrameworkUpdate(IFramework _)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.ActorReadinessUpdate);
        _runtimeStates.BeginFrame(framework.LastUpdateUTC);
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
    }

    internal readonly record struct ActorDrawQuery(
        nint Address,
        ushort ObjectIndex,
        NativeObjectDrawCondition DrawCondition,
        bool IsDrawing,
        bool GlobalBlockActive)
    {
        public bool TargetChanged { get; init; }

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
