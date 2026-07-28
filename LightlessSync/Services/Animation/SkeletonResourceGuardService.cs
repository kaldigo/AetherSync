using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.Animation;

internal sealed unsafe class SkeletonResourceGuardService(
    ILogger<SkeletonResourceGuardService> logger,
    IGameInteropProvider gameInteropProvider,
    ISigScanner sigScanner) : IHostedService, IDisposable
{
    private const string SetSkeletonResourceSignature = "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 48 89 7C 24 ?? 41 56 48 83 EC 20 48 8B 41 ?? 48 8B D9";
    private const string InitializePartialSkeletonSignature = "4C 89 44 24 ?? 48 89 54 24 ?? 55 53 56 57 41 54 41 55 41 56 41 57 48 8B EC";
    private const string UpdateLookAtGroupSignature = "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 81 EC 80 00 00 00 0F 29 74 24 ?? 48 8B 05";
    private static readonly TimeSpan WarningInterval = TimeSpan.FromSeconds(30);

    [StructLayout(LayoutKind.Explicit)]
    private struct NativeLookAtGroup
    {
        [FieldOffset(0x30)] public Skeleton* Skeleton;
    }

    private unsafe delegate byte SetSkeletonResourceDelegate(
        Skeleton* skeleton,
        ushort partialSkeletonIndex,
        SkeletonResourceHandle* resource);
    private unsafe delegate byte UpdateLookAtGroupDelegate(NativeLookAtGroup* group, void* transform);

    private readonly Lock _warningLock = new();
    private delegate* unmanaged<PartialSkeleton*, SkeletonResourceHandle*, hkaSkeleton*, nint> _initializePartialSkeleton;
    private Hook<SetSkeletonResourceDelegate>? _setSkeletonResourceHook;
    private Hook<UpdateLookAtGroupDelegate>? _updateLookAtGroupHook;
    private DateTime _nextWarningUtc;
    private int _suppressedWarnings;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var setSkeletonResourceAddress = sigScanner.ScanText(SetSkeletonResourceSignature);
            _initializePartialSkeleton = (delegate* unmanaged<PartialSkeleton*, SkeletonResourceHandle*, hkaSkeleton*, nint>)
                sigScanner.ScanText(InitializePartialSkeletonSignature);
            var updateLookAtGroupAddress = sigScanner.ScanText(UpdateLookAtGroupSignature);
            _setSkeletonResourceHook = gameInteropProvider.HookFromAddress<SetSkeletonResourceDelegate>(
                setSkeletonResourceAddress,
                SetSkeletonResourceDetour);
            _updateLookAtGroupHook = gameInteropProvider.HookFromAddress<UpdateLookAtGroupDelegate>(
                updateLookAtGroupAddress,
                UpdateLookAtGroupDetour);
            _updateLookAtGroupHook.Enable();
            _setSkeletonResourceHook.Enable();
            logger.LogInformation("Enabled skeleton resource safety check");
        }
        catch (Exception ex)
        {
            DisposeHooks();
            logger.LogWarning(ex, "Skeleton resource safety check could not be enabled");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _setSkeletonResourceHook?.Disable();
        _updateLookAtGroupHook?.Disable();
        return Task.CompletedTask;
    }

    public void Dispose()
        => DisposeHooks();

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

        failure = string.Empty;
        return true;
    }

    private byte SetSkeletonResourceDetour(
        Skeleton* skeleton,
        ushort partialSkeletonIndex,
        SkeletonResourceHandle* resource)
    {
        if (CanSetSkeletonResource(skeleton, partialSkeletonIndex, resource, out var failure))
        {
            if (resource != null
                && partialSkeletonIndex != 0
                && skeleton->SkeletonResourceHandles[0] == null)
            {
                return SetPartialSkeletonWithoutBase(skeleton, partialSkeletonIndex, resource);
            }

            return _setSkeletonResourceHook!.Original(skeleton, partialSkeletonIndex, resource);
        }

        LogRejection(skeleton, partialSkeletonIndex, resource, failure);
        if (CanRemoveSkeletonResource(skeleton, partialSkeletonIndex))
            return _setSkeletonResourceHook!.Original(skeleton, partialSkeletonIndex, null);

        // the native function reports success after every completed call
        return 1;
    }

    private byte SetPartialSkeletonWithoutBase(
        Skeleton* skeleton,
        ushort partialSkeletonIndex,
        SkeletonResourceHandle* resource)
    {
        var handles = skeleton->SkeletonResourceHandles;
        var previousResource = handles[partialSkeletonIndex];
        if (previousResource != null)
        {
            ((ResourceHandle*)previousResource)->DecRef();
            handles[partialSkeletonIndex] = null;
        }

        handles[partialSkeletonIndex] = resource;
        ((ResourceHandle*)resource)->IncRef();
        _ = _initializePartialSkeleton(
            &skeleton->PartialSkeletons[partialSkeletonIndex],
            resource,
            null);
        return 1;
    }

    internal static bool CanRemoveSkeletonResource(Skeleton* skeleton, ushort partialSkeletonIndex)
        => skeleton != null
        && partialSkeletonIndex < skeleton->PartialSkeletonCount
        && skeleton->SkeletonResourceHandles != null;

    internal static bool HasUsableBasePose(Skeleton* skeleton)
    {
        if (skeleton == null
            || skeleton->PartialSkeletonCount == 0
            || skeleton->PartialSkeletons == null)
        {
            return false;
        }

        var pose = skeleton->PartialSkeletons[0].GetHavokPose(0);
        return pose != null
            && pose->Skeleton != null
            && HasData(pose->LocalPose)
            && HasData(pose->ModelPose)
            && HasData(pose->BoneFlags);
    }

    private static bool HasData<T>(hkArray<T> array)
        where T : unmanaged
        => array.Data != null && array.Length > 0;

    private byte UpdateLookAtGroupDetour(NativeLookAtGroup* group, void* transform)
    {
        if (group != null && HasUsableBasePose(group->Skeleton))
            return _updateLookAtGroupHook!.Original(group, transform);

        LogMissingBasePose(group);
        return 0;
    }

    private void DisposeHooks()
    {
        _setSkeletonResourceHook?.Dispose();
        _updateLookAtGroupHook?.Dispose();
        _setSkeletonResourceHook = null;
        _updateLookAtGroupHook = null;
    }

    private void LogRejection(
        Skeleton* skeleton,
        ushort partialSkeletonIndex,
        SkeletonResourceHandle* resource,
        string failure)
    {
        if (!TryBeginWarning(out var suppressed))
            return;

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

    private void LogMissingBasePose(NativeLookAtGroup* group)
    {
        if (!TryBeginWarning(out var suppressed))
            return;

        var skeleton = group != null ? group->Skeleton : null;
        logger.LogWarning(
            "Skipped a look at update because its base skeleton pose was unavailable "
            + "(group=0x{group:X}, skeleton=0x{skeleton:X}, partialCount={partialCount}, suppressed={suppressed})",
            (nuint)group,
            (nuint)skeleton,
            skeleton != null ? skeleton->PartialSkeletonCount : 0,
            suppressed);
    }

    private bool TryBeginWarning(out int suppressed)
    {
        var now = DateTime.UtcNow;
        lock (_warningLock)
        {
            if (now < _nextWarningUtc)
            {
                _suppressedWarnings++;
                suppressed = 0;
                return false;
            }

            _nextWarningUtc = now + WarningInterval;
            suppressed = _suppressedWarnings;
            _suppressedWarnings = 0;
            return true;
        }
    }
}
