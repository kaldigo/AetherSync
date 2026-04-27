using System.Runtime.InteropServices;

namespace LightlessSync.Objects.Interop;

internal static class ObjectNativeUtility
{
    public static nint ResolveRipRelativeAddress(nint instructionAddress, int displacementOffset, int instructionLength)
    {
        var displacement = Marshal.ReadInt32(instructionAddress + displacementOffset);
        return instructionAddress + instructionLength + displacement;
    }
}
