namespace LightlessSync.Utils;

internal static class GposeIndexUtils
{
    public const ushort GposeCameraIndex = 200;
    public const ushort ClientObjectIndexEndExclusive = 449;
    public const ushort GposePlayerIndexStart = 201;
    public const ushort GposePlayerSlots = 42;
    public const ushort GposePlayerIndexEnd = GposePlayerIndexStart + GposePlayerSlots;

    public static bool IsGposePlayerIndex(ushort objectIndex)
        => objectIndex >= GposePlayerIndexStart && objectIndex < GposePlayerIndexEnd;

    public static bool IsGposeReservedIndex(ushort objectIndex)
        => objectIndex >= GposeCameraIndex && objectIndex < GposePlayerIndexEnd;
}
