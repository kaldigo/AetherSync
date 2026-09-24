namespace LightlessSync.Utils;

internal static class GposeIndexUtils
{
    public const ushort GposeCameraIndex = 200;
    public const ushort GposePlayerIndexStart = 201;
    public const ushort GposePlayerIndexEnd = 440;

    public static bool IsGposePlayerIndex(ushort objectIndex)
        => objectIndex >= GposePlayerIndexStart && objectIndex < GposePlayerIndexEnd;
}
