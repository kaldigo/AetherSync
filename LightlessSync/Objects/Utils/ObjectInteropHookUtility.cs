using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;

namespace LightlessSync.Objects.Utils;

internal static class ObjectInteropHookUtility
{
    public static Hook<TDelegate>? CreateHook<TDelegate>(
        ILogger logger,
        IGameInteropProvider gameInteropProvider,
        ISigScanner sigScanner,
        string signature,
        TDelegate detour,
        string label)
        where TDelegate : Delegate
    {
        nint address = TryScan(logger, sigScanner, signature, label);
        return address == nint.Zero
            ? null
            : CreateHookFromAddress(logger, gameInteropProvider, address, detour, label);
    }

    public static Hook<TDelegate>? CreateHookFromAddress<TDelegate>(
        ILogger logger,
        IGameInteropProvider gameInteropProvider,
        nint address,
        TDelegate detour,
        string label)
        where TDelegate : Delegate
    {
        if (address == nint.Zero)
        {
            return null;
        }

        try
        {
            return gameInteropProvider.HookFromAddress<TDelegate>(address, detour);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "failed to hook {Label}", label);
            return null;
        }
    }

    public static TDelegate? CreateDelegate<TDelegate>(
        ILogger logger,
        ISigScanner sigScanner,
        string signature,
        string label)
        where TDelegate : Delegate
    {
        nint address = TryScan(logger, sigScanner, signature, label);
        if (address == nint.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.GetDelegateForFunctionPointer<TDelegate>(address);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "failed to create delegate for {Label}", label);
            return null;
        }
    }

    public static nint TryScan(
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
