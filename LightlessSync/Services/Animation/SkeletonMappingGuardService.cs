using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Mapper;
using FFXIVClientStructs.Havok.Animation.Playback;
using FFXIVClientStructs.Havok.Animation.Playback.Control;
using FFXIVClientStructs.Havok.Animation.Playback.Control.Default;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.Animation;

internal sealed unsafe class SkeletonMappingGuardService(
    ILogger<SkeletonMappingGuardService> logger,
    IGameInteropProvider gameInteropProvider,
    ISigScanner sigScanner) : IHostedService, IDisposable
{
    [StructLayout(LayoutKind.Explicit, Size = 0x90)]
    private struct NativeAnimationControlVTable
    {
        [FieldOffset(0x88)] public delegate* unmanaged<hkaAnimationControl*, hkaSkeletonMapper*> GetSkeletonMapper;
    }

    private const string SetSkeletonMapperSignature = "48 89 5C 24 ?? 57 48 83 EC ?? 4C 8B 81 ?? ?? ?? ?? 48 8B FA 48 8B D9";
    private const string SetupSkeletonMappingSignature = "4C 89 4C 24 ?? 4C 89 44 24 ?? 55 53 56";
    private const string AddAnimationControlSignature = "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC ?? 8B 41 ?? 48 8B DA";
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
    private unsafe delegate void AddAnimationControlDelegate(hkaAnimatedSkeleton* skeleton, hkaAnimationControl* control);

    private readonly Lock _warningLock = new();
    private Hook<SetSkeletonMapperDelegate>? _setSkeletonMapperHook;
    private Hook<SetupSkeletonMappingDelegate>? _setupSkeletonMappingHook;
    private Hook<AddAnimationControlDelegate>? _addAnimationControlHook;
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
            var addAnimationControlAddress = sigScanner.ScanText(AddAnimationControlSignature);
            _reserveArray = (delegate* unmanaged<int*, void*, hkArray<short>*, int, int, void>)sigScanner.ScanText(ReserveArraySignature);
            _havokAllocator = sigScanner.GetStaticAddressFromSig(HavokAllocatorSignature);

            _setSkeletonMapperHook = gameInteropProvider.HookFromAddress<SetSkeletonMapperDelegate>(setMapperAddress, SetSkeletonMapperDetour);
            _setupSkeletonMappingHook = gameInteropProvider.HookFromAddress<SetupSkeletonMappingDelegate>(setupMappingAddress, SetupSkeletonMappingDetour);
            _addAnimationControlHook = gameInteropProvider.HookFromAddress<AddAnimationControlDelegate>(addAnimationControlAddress, AddAnimationControlDetour);
            _addAnimationControlHook.Enable();
            _setupSkeletonMappingHook.Enable();
            // setup may run as soon as the mapper is attached, so hook it first
            _setSkeletonMapperHook.Enable();
            logger.LogInformation("Enabled animation and skeleton compatibility checks");
        }
        catch (Exception ex)
        {
            DisposeHooks();
            logger.LogWarning(ex, "Could not enable animation and skeleton compatibility checks");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        DisableHooks();
        return Task.CompletedTask;
    }

    public void Dispose()
        => DisposeHooks();

    private nint SetSkeletonMapperDetour(hkaDefaultAnimationControl* control, hkaSkeletonMapper* mapper)
    {
        if (control == null)
            return nint.Zero;

        var outputShape = default(SkeletonMappingOutputShape);
        if (mapper != null)
        {
            try
            {
                if (!SkeletonMappingValidator.TryValidateMapper(
                        control,
                        mapper,
                        out outputShape,
                        out var failure))
                {
                    LogRejection("set mapper", failure, control: (hkaAnimationControl*)control, mapper: mapper);
                    mapper = null;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not validate an animation while setting its skeleton mapper; disabling the mapper");
                mapper = null;
            }
        }

        var result = _setSkeletonMapperHook!.Original(control, mapper);
        if (mapper == null)
            return result;
        if (HasExpectedOutputShape(control->Mapper, mapper, outputShape))
            return result;

        // failed setup allocations can leave a half built mapper attached
        LogRejection(
            "set mapper",
            new SkeletonMappingValidationFailure("incomplete mapping setup"),
            control: (hkaAnimationControl*)control,
            mapper: mapper);
        return _setSkeletonMapperHook.Original(control, null);
    }

    private void SetupSkeletonMappingDetour(
        hkaSkeletonMapper* mapper,
        hkaAnimationBinding* binding,
        hkArray<short>* sourceBoneToTrackIndices,
        hkArray<short>* destinationBoneToTrackIndices,
        hkArray<short>* destinationTrackToBoneIndices)
    {
        var failure = default(SkeletonMappingValidationFailure);
        var prepared = false;
        try
        {
            prepared = TryPrepareMappingArrays(
                mapper,
                binding,
                sourceBoneToTrackIndices,
                destinationBoneToTrackIndices,
                destinationTrackToBoneIndices,
                out failure);
        }
        catch (Exception ex)
        {
            failure = new SkeletonMappingValidationFailure("mapping setup validation failed");
            logger.LogError(ex, "Could not validate an animation while setting up its skeleton mapping");
        }

        if (!prepared)
        {
            ClearMappingOutputs(sourceBoneToTrackIndices, destinationBoneToTrackIndices, destinationTrackToBoneIndices);
            LogRejection("setup mapping", failure, binding: binding, mapper: mapper);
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

        if (!SkeletonMappingValidator.TryValidateMapping(binding, mapper, out var outputShape, out failure))
            return false;

        return TryEnsureCapacity(
                sourceBoneToTrackIndices,
                outputShape.SourceCapacity,
                "source bone map allocation",
                out failure)
            && TryEnsureCapacity(
                destinationBoneToTrackIndices,
                outputShape.DestinationBoneCount,
                "destination bone map allocation",
                out failure)
            && TryEnsureCapacity(
                destinationTrackToBoneIndices,
                outputShape.DestinationTrackCount,
                "destination track map allocation",
                out failure);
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
            failure = new SkeletonMappingValidationFailure(
                "invalid mapping output array",
                -1,
                array->Length,
                array->Capacity);
            return false;
        }

        if (requiredCapacity == 0 || array->Capacity >= requiredCapacity)
            return true;

        var reserveResult = 1;
        _reserveArray(&reserveResult, (void*)_havokAllocator, array, requiredCapacity, sizeof(short));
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

    private void AddAnimationControlDetour(hkaAnimatedSkeleton* skeleton, hkaAnimationControl* control)
    {
        hkaSkeletonMapper* mapper = null;
        try
        {
            mapper = GetSkeletonMapper(control);
            if (SkeletonMappingValidator.TryValidateControl(skeleton, control, mapper, out var failure))
            {
                _addAnimationControlHook!.Original(skeleton, control);
                return;
            }

            LogRejection("add control", failure, animatedSkeleton: skeleton, control: control, mapper: mapper);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not validate an animation while adding its control; skipping the animation control");
        }
    }

    private static hkaSkeletonMapper* GetSkeletonMapper(hkaAnimationControl* control)
    {
        if (control == null)
            return null;

        var vtable = *(NativeAnimationControlVTable**)control;
        if (vtable == null || vtable->GetSkeletonMapper == null)
            return null;

        // slot 17 returns the mapper for default controls and null for the base control
        return vtable->GetSkeletonMapper(control);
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

    private void DisableHooks()
    {
        _setSkeletonMapperHook?.Disable();
        _setupSkeletonMappingHook?.Disable();
        _addAnimationControlHook?.Disable();
    }

    private void DisposeHooks()
    {
        DisableHooks();
        _setSkeletonMapperHook?.Dispose();
        _setupSkeletonMappingHook?.Dispose();
        _addAnimationControlHook?.Dispose();
        _setSkeletonMapperHook = null;
        _setupSkeletonMappingHook = null;
        _addAnimationControlHook = null;
    }

    private void LogRejection(
        string stage,
        SkeletonMappingValidationFailure failure,
        hkaAnimatedSkeleton* animatedSkeleton = null,
        hkaAnimationControl* control = null,
        hkaAnimationBinding* binding = null,
        hkaSkeletonMapper* mapper = null)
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

        var skeleton = animatedSkeleton != null ? animatedSkeleton->Skeleton : null;
        if (control != null && binding == null)
            binding = control->Binding.ptr;

        var inspectBinding = !string.Equals(failure.Reason, "missing mapping setup input", StringComparison.Ordinal);
        var animation = inspectBinding && binding != null ? binding->Animation.ptr : null;
        var transformTracks = inspectBinding && binding != null ? binding->TransformTrackToBoneIndices.Length : -1;
        logger.LogWarning(
            "Blocked an animation that is not compatible with the loaded skeleton: {reason} "
            + "(stage={stage}, index={index}, value={value}, limit={limit}, animatedSkeleton=0x{animatedSkeleton:X}, "
            + "skeleton=0x{skeleton:X}, skeletonBones={skeletonBones}, control=0x{control:X}, binding=0x{binding:X}, "
            + "animation=0x{animation:X}, transformTracks={transformTracks}, mapper=0x{mapper:X}, suppressed={suppressed})",
            failure.Reason,
            stage,
            failure.Index,
            failure.Value,
            failure.Limit,
            (nuint)animatedSkeleton,
            (nuint)skeleton,
            skeleton != null ? skeleton->Bones.Length : -1,
            (nuint)control,
            (nuint)binding,
            (nuint)animation,
            transformTracks,
            (nuint)mapper,
            suppressed);
    }
}
