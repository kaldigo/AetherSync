using Dalamud.Plugin.Services;
using LightlessSync.Objects;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LightlessSync.Objects.Interop;

internal static class ObjectNativeUtility
{
    public static nint TryResolveRipRelativeTarget(
        ILogger logger,
        ISigScanner sigScanner,
        ObjectSignatures.RelativeCallHookTarget target)
        => TryScan(logger, sigScanner, target.Signature, target.Label);

    public static nint TryResolveRipRelativeTarget(
        ILogger logger,
        ISigScanner sigScanner,
        ObjectSignatures.RelativeCallAddressTarget target)
        => TryScan(logger, sigScanner, target.Signature, target.Label);

    public static nint TryResolveVtableFunction(
        ILogger logger,
        ObjectSignatures.VtableHookTarget target)
    {
        try
        {
            var moduleBaseAddress = Process.GetCurrentProcess().MainModule?.BaseAddress ?? nint.Zero;
            if (moduleBaseAddress == nint.Zero)
            {
                logger.LogWarning("failed to resolve module base for {Label}", target.Label);
                return nint.Zero;
            }

            var vtableAddress = moduleBaseAddress + target.VtableRva;
            var functionAddress = Marshal.ReadIntPtr(vtableAddress + target.VfunctionIndex * nint.Size);
            if (functionAddress == nint.Zero)
            {
                logger.LogWarning("resolved zero vtable function for {Label}", target.Label);
            }

            return functionAddress;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "failed to resolve vtable function for {Label}", target.Label);
            return nint.Zero;
        }
    }

    public static nint TryResolveRipRelativePointerTarget(
        ILogger logger,
        ISigScanner sigScanner,
        ObjectSignatures.RelativeAddressTarget target)
    {
        nint instructionAddress = TryScan(logger, sigScanner, target.Signature, target.Label);
        return instructionAddress == nint.Zero
            ? nint.Zero
            : TryResolveRipRelativePointerTarget(logger, sigScanner, instructionAddress, target.Offset, target.Label);
    }

    public static nint TryResolveRipRelativePointerTarget(
        ILogger logger,
        ISigScanner sigScanner,
        nint instructionAddress,
        int displacementOffset,
        string label)
    {
        try
        {
            var displacement = Marshal.ReadInt32(instructionAddress + displacementOffset);
            nint pointerAddress = sigScanner.ResolveRelativeAddress(instructionAddress + displacementOffset + sizeof(int), displacement);
            return Marshal.ReadIntPtr(pointerAddress);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "failed to resolve RIP relative pointer target for {Label}", label);
            return nint.Zero;
        }
    }

    private static nint TryScan(
        ILogger logger,
        ISigScanner sigScanner,
        string signature,
        string label)
    {
        try
        {
            return sigScanner.ScanText(signature);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "failed to resolve {Label}", label);
            return nint.Zero;
        }
    }
}
