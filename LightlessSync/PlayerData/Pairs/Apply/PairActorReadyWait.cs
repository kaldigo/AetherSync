using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Diagnostics;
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
        ActorDrawReadinessService actorDrawReadiness,
        PairActorReadyWaitRequest request,
        CancellationToken token)
    {
        return await WaitForHandlerAsync(logger, dalamudUtil, actorObjectService, actorDrawReadiness, request, token).ConfigureAwait(false);
    }

    private static async Task<bool> WaitForHandlerAsync(
        ILogger logger,
        DalamudUtilService dalamudUtil,
        ActorObjectService actorObjectService,
        ActorDrawReadinessService actorDrawReadiness,
        PairActorReadyWaitRequest request,
        CancellationToken token)
    {
        var timeoutAt = Environment.TickCount64 + Math.Max(1, request.TotalTimeoutMs);
        var addressChangeCount = 0;
        var fullyLoadedFailCount = 0;
        var zeroAddressPollCount = 0;
        var zoningPollCount = 0;
        while (!token.IsCancellationRequested)
        {
            if (request.CanContinue is not null && !request.CanContinue())
            {
                return false;
            }

            if (request.WaitWhileZoning && dalamudUtil.ShouldBlockPairApplyDuringLoadScreen)
            {
                zoningPollCount++;
                OperationTimingProfile.CountCurrent("draw.zoning_wait");
                timeoutAt = Environment.TickCount64 + Math.Max(1, request.TotalTimeoutMs);
                await Task.Delay(request.PollInterval, token).ConfigureAwait(false);
                continue;
            }

            var expectedAddress = request.Handler.Address;
            if (expectedAddress == nint.Zero)
            {
                zeroAddressPollCount++;
                OperationTimingProfile.CountCurrent("draw.zero_address");
                if (Environment.TickCount64 >= timeoutAt)
                {
                    logger.LogDebug("[{applicationId}] {context} timed out waiting for non-zero address on {handler} (zeroPolls={zeroPolls}, zoningPolls={zoningPolls}, addressChanges={addressChanges})",
                        request.ApplicationId,
                        request.Context,
                        request.Handler,
                        zeroAddressPollCount,
                        zoningPollCount,
                        addressChangeCount);
                    return false;
                }

                await Task.Delay(request.PollInterval, token).ConfigureAwait(false);
                continue;
            }

            var drawStepTimeoutMs = Math.Min(Math.Min(request.DrawTimeoutMs, 1000), GetRemainingMs(timeoutAt));
            var drawCompleted = await actorDrawReadiness
                .WaitUntilNotDrawingAsync(
                    logger,
                    request.Handler,
                    request.ApplicationId,
                    ActorDrawReadinessService.ActorDrawWaitOptions.TargetOnly(drawStepTimeoutMs, GetPollIntervalMs(request.PollInterval)),
                    token)
                .ConfigureAwait(false);

            var currentAddress = request.Handler.Address;
            if (drawCompleted && currentAddress == expectedAddress)
            {
                if (!request.RequireFullyLoaded)
                {
                    return true;
                }

                var fullyLoadedStepTimeoutMs = Math.Min(Math.Min(request.FullyLoadedTimeoutMs, 1000), GetRemainingMs(timeoutAt));
                bool fullyLoaded;
                using (OperationTimingProfile.MeasureCurrent("draw.fully_loaded"))
                {
                    fullyLoaded = await actorObjectService
                        .WaitForFullyLoadedAsync(currentAddress, token, fullyLoadedStepTimeoutMs)
                        .ConfigureAwait(false);
                }

                if (fullyLoaded && request.Handler.Address == currentAddress)
                {
                    return true;
                }

                fullyLoadedFailCount++;
                OperationTimingProfile.CountCurrent("draw.fully_loaded_retry");
                currentAddress = request.Handler.Address;
            }

            if (currentAddress != nint.Zero && currentAddress != expectedAddress)
            {
                addressChangeCount++;
                OperationTimingProfile.CountCurrent("draw.address_change");
                timeoutAt = Environment.TickCount64 + Math.Max(1, request.TotalTimeoutMs);
                continue;
            }

            if (Environment.TickCount64 >= timeoutAt)
            {
                logger.LogDebug("[{applicationId}] {context} timed out waiting for ready state on {handler} addr=0x{address:X} (zeroPolls={zeroPolls}, zoningPolls={zoningPolls}, addressChanges={addressChanges}, fullyLoadedRetries={fullyLoadedRetries})",
                    request.ApplicationId,
                    request.Context,
                    request.Handler,
                    (long)expectedAddress,
                    zeroAddressPollCount,
                    zoningPollCount,
                    addressChangeCount,
                    fullyLoadedFailCount);
                return false;
            }

            await Task.Delay(request.PollInterval, token).ConfigureAwait(false);
        }

        return false;
    }

    private static int GetPollIntervalMs(TimeSpan pollInterval)
        => Math.Max(1, (int)Math.Round(pollInterval.TotalMilliseconds));

    private static int GetRemainingMs(long timeoutAt)
        => (int)Math.Max(1, timeoutAt - Environment.TickCount64);
}
