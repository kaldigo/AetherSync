using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> shared actor ready wait used by player and owned object apply paths </summary>
internal readonly record struct PairActorReadyWaitRequest(
    Guid ApplicationId,
    GameObjectHandler Handler,
    int TotalTimeoutMs,
    int DrawTimeoutMs,
    int FullyLoadedTimeoutMs,
    bool RequireFullyLoaded,
    string Context,
    TimeSpan PollInterval,
    bool WaitWhileZoning,
    Func<bool>? CanContinue);

internal static class PairActorReadyWait
{
    public static async Task<bool> WaitAsync(
        ILogger logger,
        DalamudUtilService dalamudUtil,
        ActorObjectService actorObjectService,
        PairActorReadyWaitRequest request,
        CancellationToken token)
    {
        if (!request.Handler.IsPlayerRelated)
        {
            return await WaitForPassiveHandlerAsync(logger, dalamudUtil, actorObjectService, request, token).ConfigureAwait(false);
        }

        return await WaitForSubscribedHandlerAsync(logger, dalamudUtil, actorObjectService, request, token).ConfigureAwait(false);
    }

    private static async Task<bool> WaitForSubscribedHandlerAsync(
        ILogger logger,
        DalamudUtilService dalamudUtil,
        ActorObjectService actorObjectService,
        PairActorReadyWaitRequest request,
        CancellationToken token)
    {
        var timeoutAt = Environment.TickCount64 + Math.Max(1, request.TotalTimeoutMs);
        while (!token.IsCancellationRequested)
        {
            if (request.CanContinue is not null && !request.CanContinue())
            {
                return false;
            }

            if (request.WaitWhileZoning && dalamudUtil.ShouldBlockPairApplyDuringLoadScreen)
            {
                await Task.Delay(request.PollInterval, token).ConfigureAwait(false);
                continue;
            }

            var expectedAddress = request.Handler.Address;
            if (expectedAddress == nint.Zero)
            {
                if (Environment.TickCount64 >= timeoutAt)
                {
                    logger.LogDebug("[{applicationId}] {context} timed out waiting for non-zero address on {handler}",
                        request.ApplicationId,
                        request.Context,
                        request.Handler);
                    return false;
                }

                await Task.Delay(request.PollInterval, token).ConfigureAwait(false);
                continue;
            }

            var remainingMs = (int)Math.Max(1, timeoutAt - Environment.TickCount64);
            var drawStepTimeoutMs = Math.Min(Math.Min(request.DrawTimeoutMs, 1000), remainingMs);
            var drawCompleted = await dalamudUtil
                .WaitWhileCharacterIsDrawing(logger, request.Handler, request.ApplicationId, drawStepTimeoutMs, token)
                .ConfigureAwait(false);

            var currentAddress = request.Handler.Address;
            if (drawCompleted && currentAddress == expectedAddress)
            {
                if (!request.RequireFullyLoaded)
                {
                    return true;
                }

                remainingMs = (int)Math.Max(1, timeoutAt - Environment.TickCount64);
                var fullyLoadedStepTimeoutMs = Math.Min(Math.Min(request.FullyLoadedTimeoutMs, 1000), remainingMs);
                var fullyLoaded = await actorObjectService
                    .WaitForFullyLoadedAsync(currentAddress, token, fullyLoadedStepTimeoutMs)
                    .ConfigureAwait(false);

                if (fullyLoaded && request.Handler.Address == currentAddress)
                {
                    return true;
                }

                currentAddress = request.Handler.Address;
            }

            if (currentAddress != nint.Zero && currentAddress != expectedAddress)
            {
                timeoutAt = Environment.TickCount64 + Math.Max(1, request.TotalTimeoutMs);
                continue;
            }

            if (Environment.TickCount64 >= timeoutAt)
            {
                logger.LogDebug("[{applicationId}] {context} timed out waiting for ready state on {handler} addr=0x{address:X}",
                    request.ApplicationId,
                    request.Context,
                    request.Handler,
                    (long)expectedAddress);
                return false;
            }

            await Task.Delay(request.PollInterval, token).ConfigureAwait(false);
        }

        return false;
    }

    private static async Task<bool> WaitForPassiveHandlerAsync(
        ILogger logger,
        DalamudUtilService dalamudUtil,
        ActorObjectService actorObjectService,
        PairActorReadyWaitRequest request,
        CancellationToken token)
    {
        var timeoutAt = Environment.TickCount64 + Math.Max(1, request.TotalTimeoutMs);
        var lastDrawCondition = NativeObjectDrawCondition.ObjectZero;

        while (!token.IsCancellationRequested)
        {
            if (request.CanContinue is not null && !request.CanContinue())
            {
                return false;
            }

            if (request.WaitWhileZoning && dalamudUtil.ShouldBlockPairApplyDuringLoadScreen)
            {
                await Task.Delay(request.PollInterval, token).ConfigureAwait(false);
                continue;
            }

            var expectedAddress = request.Handler.Address;
            if (expectedAddress == nint.Zero)
            {
                if (Environment.TickCount64 >= timeoutAt)
                {
                    logger.LogDebug(
                        "[{applicationId}] {context} timed out waiting for non-zero address on {handler}",
                        request.ApplicationId,
                        request.Context,
                        request.Handler);
                    return false;
                }

                await Task.Delay(request.PollInterval, token).ConfigureAwait(false);
                continue;
            }

            var runtimeStateResult = await actorObjectService
                .TryGetObjectRuntimeStateAsync(expectedAddress)
                .ConfigureAwait(false);

            if (runtimeStateResult.Success)
            {
                var runtimeState = runtimeStateResult.State;
                lastDrawCondition = runtimeState.DrawCondition;

                if (runtimeState.IsReady)
                {
                    return true;
                }
            }
            else
            {
                var remainingMs = (int)Math.Max(1, timeoutAt - Environment.TickCount64);
                var drawStepTimeoutMs = Math.Min(Math.Min(request.DrawTimeoutMs, 1000), remainingMs);
                var drawCompleted = await dalamudUtil
                    .WaitWhileCharacterIsDrawing(logger, request.Handler, request.ApplicationId, drawStepTimeoutMs, token)
                    .ConfigureAwait(false);

                var currentAddress = request.Handler.Address;
                if (drawCompleted && currentAddress == expectedAddress)
                {
                    if (!request.RequireFullyLoaded)
                    {
                        return true;
                    }

                    remainingMs = (int)Math.Max(1, timeoutAt - Environment.TickCount64);
                    var fullyLoadedStepTimeoutMs = Math.Min(Math.Min(request.FullyLoadedTimeoutMs, 1000), remainingMs);
                    var fullyLoaded = await actorObjectService
                        .WaitForFullyLoadedAsync(currentAddress, token, fullyLoadedStepTimeoutMs)
                        .ConfigureAwait(false);

                    if (fullyLoaded && request.Handler.Address == currentAddress)
                    {
                        return true;
                    }
                }
            }

            var currentTrackedAddress = request.Handler.Address;
            if (currentTrackedAddress != nint.Zero && currentTrackedAddress != expectedAddress)
            {
                timeoutAt = Environment.TickCount64 + Math.Max(1, request.TotalTimeoutMs);
                continue;
            }

            if (Environment.TickCount64 >= timeoutAt)
            {
                logger.LogDebug(
                    "[{applicationId}] {context} timed out waiting for ready state on {handler} addr=0x{address:X} drawCondition={drawCondition}",
                    request.ApplicationId,
                    request.Context,
                    request.Handler,
                    (long)expectedAddress,
                    lastDrawCondition);
                return false;
            }

            await Task.Delay(request.PollInterval, token).ConfigureAwait(false);
        }

        return false;
    }
}
