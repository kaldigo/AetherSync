using Dalamud.Plugin.Services;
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
        BgObject = CreateBgObjectBinding();
        Furniture = CreateFurnitureBinding(sigScanner);
    }

    public BgObjectBinding BgObject { get; }
    public FurnitureBinding Furniture { get; }

    private BgObjectBinding CreateBgObjectBinding()
    {
        nint setModelAddress = ObjectSignatures.NativeBgObjectSetModel.Address;
        if (setModelAddress == nint.Zero)
        {
            _logger.LogWarning(
                "{Label} function pointer was zero",
                ObjectSignatures.NativeBgObjectSetModel.Label);
            return default;
        }

        return new BgObjectBinding(setModelAddress);
    }

    private FurnitureBinding CreateFurnitureBinding(ISigScanner sigScanner)
    {
        // builds the descriptor, allocates SharedGroupLayoutInstance, initializes it, then enters native create
        nint createAddress = ObjectNativeAddressResolver.TryResolveJmpCallTarget(
            _logger,
            sigScanner,
            ObjectSignatures.NativeFurnitureCreate);

        // handles helper unregister work, then calls cleanup, destructor, and free
        nint destroyAddress = ObjectNativeAddressResolver.TryResolveJmpCallTarget(
            _logger,
            sigScanner,
            ObjectSignatures.NativeFurnitureDestroy);

        // writes shared group housing state, updates layout world state, and invokes the collider state callback
        nint applyStateAddress = ObjectNativeAddressResolver.TryResolveJmpCallTarget(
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
