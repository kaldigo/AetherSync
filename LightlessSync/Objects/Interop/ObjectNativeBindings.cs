using Dalamud.Plugin.Services;
using LightlessSync.Objects.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Objects.Interop;

internal sealed unsafe class ObjectNativeBindings
{
    public readonly struct BgObjectBinding
    {
        public BgObjectBinding(nint setModelAddress)
        {
            SetModelAddress = setModelAddress;
        }

        public nint SetModelAddress { get; }

        public bool IsAvailable
            => SetModelAddress != nint.Zero;
    }

    public readonly struct FurnitureBinding
    {
        public FurnitureBinding(nint createAddress, nint destroyAddress, nint applyStateAddress)
        {
            CreateAddress = createAddress;
            DestroyAddress = destroyAddress;
            ApplyStateAddress = applyStateAddress;
        }

        public nint CreateAddress { get; }
        public nint DestroyAddress { get; }
        public nint ApplyStateAddress { get; }

        public bool IsAvailable
            => CreateAddress != nint.Zero && DestroyAddress != nint.Zero && ApplyStateAddress != nint.Zero;
    }

    private readonly ILogger<ObjectNativeBindings> _logger;

    public ObjectNativeBindings(ILogger<ObjectNativeBindings> logger, ISigScanner sigScanner)
    {
        _logger = logger;
#if DEBUG
        ObjectSignatures.TestSignatures(sigScanner, _logger);
#endif
        BgObject = CreateBgObjectBinding(sigScanner);
        Furniture = CreateFurnitureBinding(sigScanner);
    }

    public BgObjectBinding BgObject { get; }
    public FurnitureBinding Furniture { get; }

    private BgObjectBinding CreateBgObjectBinding(ISigScanner sigScanner)
    {
        // FUN_14043E040(bgObject, resourceCategory, modelPath)
        nint setModelAddress = ObjectInteropHookUtility.TryScan(
            _logger,
            sigScanner,
            ObjectSignatures.NativeBgObjectSetModel.Signature,
            ObjectSignatures.NativeBgObjectSetModel.Label);
        if (setModelAddress == nint.Zero)
        {
            return default;
        }

        return new BgObjectBinding(setModelAddress);
    }

    private FurnitureBinding CreateFurnitureBinding(ISigScanner sigScanner)
    {
        // FUN_140773DA0(...) builds the descriptor on its stack, allocates SharedGroupLayoutInstance, runs FUN_1406D9900, then enters FUN_1406D9D50
        nint createAddress = ObjectNativeUtility.TryResolveRipRelativeTarget(
            _logger,
            sigScanner,
            ObjectSignatures.NativeFurnitureCreate);

        // FUN_140773FC0(&instance, ownerLink) handles helper unregister work, then calls the object's cleanup, destructor, and free path
        nint destroyAddress = ObjectNativeUtility.TryResolveRipRelativeTarget(
            _logger,
            sigScanner,
            ObjectSignatures.NativeFurnitureDestroy);

        // FUN_1406DB5C0(instance, mode) writes the shared group mode byte, updates layout world state, and invokes the instance mode callback
        nint applyStateAddress = ObjectNativeUtility.TryResolveRipRelativeTarget(
            _logger,
            sigScanner,
            ObjectSignatures.NativeFurnitureApplyState);

        if (createAddress == nint.Zero || destroyAddress == nint.Zero || applyStateAddress == nint.Zero)
        {
            return default;
        }

        return new FurnitureBinding(createAddress, destroyAddress, applyStateAddress);
    }
}
