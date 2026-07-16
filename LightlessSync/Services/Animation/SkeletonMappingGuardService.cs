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

namespace LightlessSync.Services.Animation;

internal sealed unsafe class SkeletonMappingGuardService(
    ILogger<SkeletonMappingGuardService> logger,
    IGameInteropProvider gameInteropProvider,
    ISigScanner sigScanner) : IHostedService, IDisposable
{
    private const string SetSkeletonMapperSignature = "48 89 5C 24 ?? 57 48 83 EC ?? 4C 8B 81 ?? ?? ?? ?? 48 8B FA 48 8B D9";
    private const string SetupSkeletonMappingSignature = "4C 89 4C 24 ?? 4C 89 44 24 ?? 55 53 56";
    private const string AddAnimationControlSignature = "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC ?? 8B 41 ?? 48 8B DA";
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

            _setSkeletonMapperHook = gameInteropProvider.HookFromAddress<SetSkeletonMapperDelegate>(setMapperAddress, SetSkeletonMapperDetour);
            _setupSkeletonMappingHook = gameInteropProvider.HookFromAddress<SetupSkeletonMappingDelegate>(setupMappingAddress, SetupSkeletonMappingDetour);
            _addAnimationControlHook = gameInteropProvider.HookFromAddress<AddAnimationControlDelegate>(addAnimationControlAddress, AddAnimationControlDetour);
            _addAnimationControlHook.Enable();
            // setup may run as soon as the mapper is attached, so hook it first
            _setupSkeletonMappingHook.Enable();
            _setSkeletonMapperHook.Enable();
            logger.LogInformation("Enabled animation and skeleton compatibility checks");
        }
        catch (Exception ex)
        {
            _setSkeletonMapperHook?.Disable();
            _setupSkeletonMappingHook?.Disable();
            _addAnimationControlHook?.Disable();
            logger.LogWarning(ex, "Could not enable animation and skeleton compatibility checks");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _setSkeletonMapperHook?.Disable();
        _setupSkeletonMappingHook?.Disable();
        _addAnimationControlHook?.Disable();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _setSkeletonMapperHook?.Dispose();
        _setupSkeletonMappingHook?.Dispose();
        _addAnimationControlHook?.Dispose();
        _setSkeletonMapperHook = null;
        _setupSkeletonMappingHook = null;
        _addAnimationControlHook = null;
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
                        out outputShape,
                        out var failure))
                {
                    LogRejectedSetup(failure);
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
        LogRejectedSetup(new SkeletonMappingValidationFailure("incomplete mapping setup"));
        return _setSkeletonMapperHook.Original(control, null);
    }

    private void SetupSkeletonMappingDetour(
        hkaSkeletonMapper* mapper,
        hkaAnimationBinding* binding,
        hkArray<short>* sourceBoneToTrackIndices,
        hkArray<short>* destinationBoneToTrackIndices,
        hkArray<short>* destinationTrackToBoneIndices)
    {
        if (!TryValidateMappingSetup(
                mapper,
                binding,
                sourceBoneToTrackIndices,
                destinationBoneToTrackIndices,
                destinationTrackToBoneIndices,
                out var failure))
        {
            ClearMappingOutputs(sourceBoneToTrackIndices, destinationBoneToTrackIndices, destinationTrackToBoneIndices);
            LogRejectedSetup(failure);
            return;
        }

        _setupSkeletonMappingHook!.Original(
            mapper,
            binding,
            sourceBoneToTrackIndices,
            destinationBoneToTrackIndices,
            destinationTrackToBoneIndices);
    }

    private static bool TryValidateMappingSetup(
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

        return SkeletonMappingValidator.TryValidate(binding, mapper, out _, out failure);
    }

    private void AddAnimationControlDetour(hkaAnimatedSkeleton* skeleton, hkaAnimationControl* control)
    {
        try
        {
            if (SkeletonMappingValidator.TryValidate(skeleton, (hkaDefaultAnimationControl*)control, out var failure))
            {
                _addAnimationControlHook!.Original(skeleton, control);
                return;
            }

            LogRejectedSetup(failure);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not validate animation compatibility, skipping the animation control");
        }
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

    private void LogRejectedSetup(SkeletonMappingValidationFailure failure)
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
            "Blocked an animation that is not compatible with the loaded skeleton: {reason} (index={index}, value={value}, limit={limit}, suppressed={suppressed})",
            failure.Reason,
            failure.Index,
            failure.Value,
            failure.Limit,
            suppressed);
    }
}
