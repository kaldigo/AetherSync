using System.Runtime.InteropServices;

namespace LightlessSync.Services.Animation;

[StructLayout(LayoutKind.Sequential, Pack = 1, Size = QuantizedAnimationHeader.Size)]
internal struct QuantizedAnimationHeader
{
    internal const int Size = 0x28;

    public ushort HeaderSize;
    public ushort SerializedTransformMaskCount;
    public ushort SerializedFloatMaskCount;
    public ushort FrameCount;
    public ushort Unknown08;
    public ushort Unknown0A;
    public ushort StaticTranslationCount;
    public ushort StaticRotationCount;
    public ushort StaticScaleCount;
    public ushort StaticFloatCount;
    public ushort DynamicTranslationCount;
    public ushort DynamicRotationCount;
    public ushort DynamicScaleCount;
    public ushort DynamicFloatCount;
    public ushort FrameSize;
    public ushort StaticIndicesOffset;
    public ushort DynamicIndicesOffset;
    public ushort StaticValuesOffset;
    public ushort DynamicOffsetsOffset;
    public ushort DynamicScalesOffset;

    internal readonly int StaticTransformCount => StaticTranslationCount + StaticScaleCount;
    internal readonly int DynamicTransformCount => DynamicTranslationCount + DynamicScaleCount;
    internal readonly bool HasDynamicFrames => DynamicTransformCount + DynamicRotationCount + DynamicFloatCount != 0;

    internal readonly int StaticRotationIndicesOffset => StaticIndicesOffset + 2 * StaticTransformCount;
    internal readonly int StaticFloatIndicesOffset => StaticRotationIndicesOffset + 2 * StaticRotationCount;
    internal readonly int StaticRotationValuesOffset => StaticValuesOffset + 4 * StaticTransformCount;
    internal readonly int StaticFloatValuesOffset => Align16(StaticRotationValuesOffset + 6 * StaticRotationCount);

    internal readonly int DynamicRotationIndicesOffset => DynamicIndicesOffset + 2 * DynamicTransformCount;
    internal readonly int DynamicFloatIndicesOffset => DynamicRotationIndicesOffset + 2 * DynamicRotationCount;
    internal readonly int DynamicFloatOffsetsOffset => Align16(DynamicOffsetsOffset + 4 * DynamicTransformCount);
    internal readonly int DynamicFloatScalesOffset => Align16(DynamicScalesOffset + 4 * DynamicTransformCount);

    private static int Align16(int value) => (value + 15) & ~15;
}
