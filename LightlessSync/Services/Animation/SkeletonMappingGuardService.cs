using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Mapper;
using FFXIVClientStructs.Havok.Animation.Playback.Control.Default;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Animation;

internal sealed unsafe class SkeletonMappingGuardService(
    ILogger<SkeletonMappingGuardService> logger,
    IGameInteropProvider gameInteropProvider,
    ISigScanner sigScanner) : IHostedService, IDisposable
{
    private const string SetSkeletonMapperSignature = "48 89 5C 24 ?? 57 48 83 EC ?? 4C 8B 81 ?? ?? ?? ?? 48 8B FA 48 8B D9";
    private const string SetupSkeletonMappingSignature = "4C 89 4C 24 ?? 4C 89 44 24 ?? 55 53 56";
    private const string ReserveArraySignature = "48 89 5C 24 ?? 48 89 74 24 ?? 48 89 7C 24 ?? 41 56 48 83 EC ?? 8B 74 24";
    private const string HavokAllocatorSignature = "48 8D 15 ?? ?? ?? ?? 45 8B CF 48 8D 4D ?? 44 0F 4C C8 4D 8B C4";
    private static readonly TimeSpan WarningInterval = TimeSpan.FromSeconds(30);

    private unsafe delegate nint SetSkeletonMapperDelegate(hkaDefaultAnimationControl* control, hkaSkeletonMapper* mapper);
    private unsafe delegate void SetupSkeletonMappingDelegate(
        hkaSkeletonMapper* mapper,
        hkaAnimationBinding* binding,
        hkArray<short>* sourceBoneToTrackIndices,
        hkArray<short>* destinationBoneToTrackIndices,
        hkArray<short>* destinationTrackToBoneIndices);

    private readonly Lock _warningLock = new();
    private Hook<SetSkeletonMapperDelegate>? _setSkeletonMapperHook;
    private Hook<SetupSkeletonMappingDelegate>? _setupSkeletonMappingHook;
    private delegate* unmanaged<int*, void*, hkArray<short>*, int, int, void> _reserveArray;
    private nint _havokAllocator;
    private DateTime _nextWarningUtc;
    private int _suppressedWarnings;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var setMapperAddress = sigScanner.ScanText(SetSkeletonMapperSignature);
            var setupMappingAddress = sigScanner.ScanText(SetupSkeletonMappingSignature);
            _reserveArray = (delegate* unmanaged<int*, void*, hkArray<short>*, int, int, void>)sigScanner.ScanText(ReserveArraySignature);
            _havokAllocator = sigScanner.GetStaticAddressFromSig(HavokAllocatorSignature);

            _setSkeletonMapperHook = gameInteropProvider.HookFromAddress<SetSkeletonMapperDelegate>(setMapperAddress, SetSkeletonMapperDetour);
            _setupSkeletonMappingHook = gameInteropProvider.HookFromAddress<SetupSkeletonMappingDelegate>(setupMappingAddress, SetupSkeletonMappingDetour);
            // setup may run as soon as the mapper is attached, so hook it first
            _setupSkeletonMappingHook.Enable();
            _setSkeletonMapperHook.Enable();
            logger.LogInformation("Enabled skeleton mapping guard");
        }
        catch (Exception ex)
        {
            _setSkeletonMapperHook?.Disable();
            _setupSkeletonMappingHook?.Disable();
            logger.LogWarning(ex, "Skeleton mapping guard could not be enabled");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _setSkeletonMapperHook?.Disable();
        _setupSkeletonMappingHook?.Disable();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _setSkeletonMapperHook?.Dispose();
        _setupSkeletonMappingHook?.Dispose();
        _setSkeletonMapperHook = null;
        _setupSkeletonMappingHook = null;
    }

    private nint SetSkeletonMapperDetour(hkaDefaultAnimationControl* control, hkaSkeletonMapper* mapper)
    {
        if (control == null)
            return nint.Zero;

        var outputShape = default(SkeletonMappingOutputShape);
        if (mapper != null)
        {
            try
            {
                if (!SkeletonMappingValidator.TryValidate(
                        control,
                        mapper,
                        _setupSkeletonMappingHook?.IsEnabled == true,
                        out outputShape,
                        out var failure))
                {
                    LogRejectedMapping(failure);
                    mapper = null;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Skeleton mapping validation failed; disabling the mapper");
                mapper = null;
            }
        }

        var result = _setSkeletonMapperHook!.Original(control, mapper);
        if (mapper == null || HasExpectedOutputShape(control->Mapper, mapper, outputShape))
            return result;

        // failed setup allocations can leave a half built mapper attached
        LogRejectedMapping(new SkeletonMappingValidationFailure("incomplete mapping setup"));
        return _setSkeletonMapperHook.Original(control, null);
    }

    private void SetupSkeletonMappingDetour(
        hkaSkeletonMapper* mapper,
        hkaAnimationBinding* binding,
        hkArray<short>* sourceBoneToTrackIndices,
        hkArray<short>* destinationBoneToTrackIndices,
        hkArray<short>* destinationTrackToBoneIndices)
    {
        if (!TryPrepareMappingArrays(
                mapper,
                binding,
                sourceBoneToTrackIndices,
                destinationBoneToTrackIndices,
                destinationTrackToBoneIndices,
                out var failure))
        {
            ClearMappingOutputs(sourceBoneToTrackIndices, destinationBoneToTrackIndices, destinationTrackToBoneIndices);
            LogRejectedMapping(failure);
            return;
        }

        _setupSkeletonMappingHook!.Original(
            mapper,
            binding,
            sourceBoneToTrackIndices,
            destinationBoneToTrackIndices,
            destinationTrackToBoneIndices);
    }

    private bool TryPrepareMappingArrays(
        hkaSkeletonMapper* mapper,
        hkaAnimationBinding* binding,
        hkArray<short>* sourceBoneToTrackIndices,
        hkArray<short>* destinationBoneToTrackIndices,
        hkArray<short>* destinationTrackToBoneIndices,
        out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        if (mapper == null
         || binding == null
         || sourceBoneToTrackIndices == null
         || destinationBoneToTrackIndices == null
         || destinationTrackToBoneIndices == null)
        {
            failure = new SkeletonMappingValidationFailure("missing mapping setup input");
            return false;
        }

        if (!SkeletonMappingValidator.TryValidate(
                binding,
                mapper,
                allowExtendedBoneIndices: true,
                out var outputShape,
                out failure))
        {
            return false;
        }

        var tracks = binding->TransformTrackToBoneIndices;
        var trackIndices = new ReadOnlySpan<short>(tracks.Data, tracks.Length);
        if (!SkeletonMappingValidationUtility.TryGetRequiredBoneIndexCapacity(trackIndices, out var requiredCapacity, out var invalidIndex))
        {
            failure = new SkeletonMappingValidationFailure("negative transform track bone", invalidIndex, trackIndices[invalidIndex], 0);
            return false;
        }

        // bindings may use bone ids beyond SkeletonA.Bones
        var sourceCapacity = Math.Max(outputShape.SourceBoneCount, requiredCapacity);
        return TryEnsureCapacity(sourceBoneToTrackIndices, sourceCapacity, "source bone map allocation", out failure)
            && TryEnsureCapacity(destinationBoneToTrackIndices, outputShape.DestinationBoneCount, "destination bone map allocation", out failure)
            && TryEnsureCapacity(destinationTrackToBoneIndices, outputShape.DestinationTrackCount, "destination track map allocation", out failure);
    }

    private bool TryEnsureCapacity(
        hkArray<short>* array,
        int requiredCapacity,
        string failureReason,
        out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        if (!SkeletonMappingValidator.HasValidArrayShape(*array))
        {
            failure = new SkeletonMappingValidationFailure("invalid mapping output array", -1, array->Length, array->Capacity);
            return false;
        }

        if (requiredCapacity == 0
         || (array->Capacity >= requiredCapacity && array->Data != null))
            return true;

        var reserveResult = 1;
        _reserveArray(&reserveResult, (void*)_havokAllocator, array, requiredCapacity, sizeof(short));
        // this Havok helper returns zero on success
        if (reserveResult == 0
         && array->Capacity >= requiredCapacity
         && array->Data != null)
        {
            return true;
        }

        failure = new SkeletonMappingValidationFailure(
            failureReason,
            -1,
            requiredCapacity,
            array->Capacity);
        return false;
    }

    private static bool HasExpectedOutputShape(
        hkaDefaultAnimationControl.hkaDefaultAnimationControlMapperData* mapperData,
        hkaSkeletonMapper* mapper,
        SkeletonMappingOutputShape expected)
        => mapperData != null
        && mapperData->Mapper == mapper
        && HasExpectedLength(mapperData->SrcBoneToTrackIndices, expected.SourceBoneCount)
        && HasExpectedLength(mapperData->DstBoneToTrackIndices, expected.DestinationBoneCount)
        && HasExpectedLength(mapperData->DstTrackToBoneIndices, expected.DestinationTrackCount);

    private static bool HasExpectedLength(hkArray<short> array, int expectedLength)
        => array.Length == expectedLength
        && SkeletonMappingValidator.HasValidArrayShape(array);

    private static void ClearMappingOutputs(
        hkArray<short>* sourceBoneToTrackIndices,
        hkArray<short>* destinationBoneToTrackIndices,
        hkArray<short>* destinationTrackToBoneIndices)
    {
        if (sourceBoneToTrackIndices != null)
            sourceBoneToTrackIndices->Length = 0;
        if (destinationBoneToTrackIndices != null)
            destinationBoneToTrackIndices->Length = 0;
        if (destinationTrackToBoneIndices != null)
            destinationTrackToBoneIndices->Length = 0;
    }

    private void LogRejectedMapping(SkeletonMappingValidationFailure failure)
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

        logger.LogWarning(
            "Rejected unsafe skeleton mapping: {reason} (index={index}, value={value}, limit={limit}, suppressed={suppressed})",
            failure.Reason,
            failure.Index,
            failure.Value,
            failure.Limit,
            suppressed);
    }
}
