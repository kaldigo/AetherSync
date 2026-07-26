using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Animation;

internal sealed unsafe class SkeletonResourceGuardService(
    ILogger<SkeletonResourceGuardService> logger,
    IGameInteropProvider gameInteropProvider,
    ISigScanner sigScanner) : IHostedService, IDisposable
{
    private const string SetSkeletonResourceSignature = "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 48 89 7C 24 ?? 41 56 48 83 EC 20 48 8B 41 ?? 48 8B D9";
    private static readonly TimeSpan WarningInterval = TimeSpan.FromSeconds(30);

    private unsafe delegate byte SetSkeletonResourceDelegate(
        Skeleton* skeleton,
        ushort partialSkeletonIndex,
        SkeletonResourceHandle* resource);

    private readonly Lock _warningLock = new();
    private Hook<SetSkeletonResourceDelegate>? _setSkeletonResourceHook;
    private DateTime _nextWarningUtc;
    private int _suppressedWarnings;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var address = sigScanner.ScanText(SetSkeletonResourceSignature);
            _setSkeletonResourceHook = gameInteropProvider.HookFromAddress<SetSkeletonResourceDelegate>(
                address,
                SetSkeletonResourceDetour);
            _setSkeletonResourceHook.Enable();
            logger.LogInformation("Enabled skeleton resource safety check");
        }
        catch (Exception ex)
        {
            DisposeHook();
            logger.LogWarning(ex, "Skeleton resource safety check could not be enabled");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _setSkeletonResourceHook?.Disable();
        return Task.CompletedTask;
    }

    public void Dispose()
        => DisposeHook();

    internal static bool CanSetSkeletonResource(
        Skeleton* skeleton,
        ushort partialSkeletonIndex,
        SkeletonResourceHandle* resource,
        out string failure)
    {
        if (skeleton == null)
        {
            failure = "missing skeleton";
            return false;
        }

        if (partialSkeletonIndex >= skeleton->PartialSkeletonCount)
        {
            failure = "partial skeleton index is out of range";
            return false;
        }

        if (skeleton->SkeletonResourceHandles == null)
        {
            failure = "missing skeleton resource storage";
            return false;
        }

        if (resource == null)
        {
            failure = string.Empty;
            return true;
        }

        if (skeleton->PartialSkeletons == null)
        {
            failure = "missing partial skeleton storage";
            return false;
        }

        if (resource->HavokSkeleton == null)
        {
            failure = "skeleton resource is not loaded";
            return false;
        }

        if (partialSkeletonIndex != 0 && skeleton->SkeletonResourceHandles[0] == null)
        {
            failure = "base skeleton resource is missing";
            return false;
        }

        failure = string.Empty;
        return true;
    }

    private byte SetSkeletonResourceDetour(
        Skeleton* skeleton,
        ushort partialSkeletonIndex,
        SkeletonResourceHandle* resource)
    {
        if (CanSetSkeletonResource(skeleton, partialSkeletonIndex, resource, out var failure))
            return _setSkeletonResourceHook!.Original(skeleton, partialSkeletonIndex, resource);

        LogRejection(skeleton, partialSkeletonIndex, resource, failure);
        if (CanRemoveSkeletonResource(skeleton, partialSkeletonIndex))
            return _setSkeletonResourceHook!.Original(skeleton, partialSkeletonIndex, null);

        // the native function reports success after every completed call
        return 1;
    }

    internal static bool CanRemoveSkeletonResource(Skeleton* skeleton, ushort partialSkeletonIndex)
        => skeleton != null
        && partialSkeletonIndex < skeleton->PartialSkeletonCount
        && skeleton->SkeletonResourceHandles != null;

    private void DisposeHook()
    {
        _setSkeletonResourceHook?.Dispose();
        _setSkeletonResourceHook = null;
    }

    private void LogRejection(
        Skeleton* skeleton,
        ushort partialSkeletonIndex,
        SkeletonResourceHandle* resource,
        string failure)
    {
        var now = DateTime.UtcNow;
        var suppressed = 0;
        lock (_warningLock)
        {
            if (now < _nextWarningUtc)
            {
                _suppressedWarnings++;
                return;
            }

            _nextWarningUtc = now + WarningInterval;
            suppressed = _suppressedWarnings;
            _suppressedWarnings = 0;
        }

        var partialCount = skeleton != null ? skeleton->PartialSkeletonCount : 0;
        var baseResource = skeleton != null
            && skeleton->PartialSkeletonCount != 0
            && skeleton->SkeletonResourceHandles != null
            ? skeleton->SkeletonResourceHandles[0]
            : null;
        logger.LogWarning(
            "Skipped an unsafe skeleton resource install: {reason} "
            + "(skeleton=0x{skeleton:X}, partialIndex={partialIndex}, partialCount={partialCount}, "
            + "resource=0x{resource:X}, baseResource=0x{baseResource:X}, suppressed={suppressed})",
            failure,
            (nuint)skeleton,
            partialSkeletonIndex,
            partialCount,
            (nuint)resource,
            (nuint)baseResource,
            suppressed);
    }
}
