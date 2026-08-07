using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Mapper;
using FFXIVClientStructs.Havok.Animation.Playback;
using FFXIVClientStructs.Havok.Animation.Playback.Control;
using FFXIVClientStructs.Havok.Animation.Playback.Control.Default;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.Animation;

internal readonly record struct SkeletonMappingValidationFailure(string Reason, int Index = -1, int Value = 0, int Limit = 0);
internal readonly record struct SkeletonMappingOutputShape(
    int SourceBoneCount,
    int SourceCapacity,
    int DestinationBoneCount,
    int DestinationTrackCount);

internal static unsafe partial class SkeletonMappingValidator
{
    [StructLayout(LayoutKind.Explicit, Size = 0x40)]
    private struct NativeSimpleMapping
    {
        [FieldOffset(0x00)] public short BoneA;
        [FieldOffset(0x02)] public short BoneB;
    }

    [StructLayout(LayoutKind.Explicit, Size = 0x70)]
    private struct NativeChainMapping
    {
        [FieldOffset(0x00)] public short StartBoneA;
        [FieldOffset(0x02)] public short EndBoneA;
        [FieldOffset(0x04)] public short StartBoneB;
        [FieldOffset(0x06)] public short EndBoneB;
    }

    [StructLayout(LayoutKind.Explicit, Size = 0x40)]
    private struct NativeMirroredAnimation
    {
        [FieldOffset(0x00)] public hkaAnimation Animation;
        [FieldOffset(0x38)] public hkaAnimation* Child;
    }

    [StructLayout(LayoutKind.Explicit, Size = 0x58)]
    private struct NativeQuantizedAnimation
    {
        [FieldOffset(0x00)] public hkaAnimation Animation;
        [FieldOffset(0x38)] public hkArray<byte> Data;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = 0x28)]
    private struct NativeQuantizedHeader
    {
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
    }

    private readonly record struct SamplingContract(
        AnimationSamplingPath Path,
        int TransformCapacity,
        int FloatCapacity,
        bool UsesSourcePrefix);

    private const int MaxNativeShortCount = short.MaxValue;
    private const int StackBoneMapLimit = 512;
    private const int MinimumDynamicQuantizedFrameCount = 2;

    public static bool TryValidateMapper(
        hkaDefaultAnimationControl* control,
        hkaSkeletonMapper* mapper,
        out SkeletonMappingOutputShape outputShape,
        out SkeletonMappingValidationFailure failure)
    {
        outputShape = default;
        failure = default;
        if (control == null)
            return Fail("missing animation control", out failure);

        var binding = ((hkaAnimationControl*)control)->Binding.ptr;
        if (binding == null)
            return Fail("missing animation binding", out failure);

        return TryValidateMapping(binding, mapper, out outputShape, out failure);
    }

    public static bool TryValidateControl(
        hkaAnimatedSkeleton* animatedSkeleton,
        hkaAnimationControl* control,
        hkaSkeletonMapper* mapper,
        out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        if (animatedSkeleton == null)
            return Fail("missing animated skeleton", out failure);
        if (control == null)
            return Fail("missing animation control", out failure);

        var binding = control->Binding.ptr;
        if (binding == null)
            return true;

        var animation = binding->Animation.ptr;
        if (animation == null)
            return Fail("missing animation", out failure);

        var skeleton = animatedSkeleton->Skeleton;
        if (skeleton == null)
            return Fail("missing animation skeleton", out failure);

        if (mapper != null && !TryValidateMapping(binding, mapper, out _, out failure))
            return false;

        // havok samples direct controls into the active skeleton and mapped controls into mapper SkeletonA before retargeting
        var transformSkeleton = mapper == null ? skeleton : mapper->Mapping.SkeletonA.ptr;
        if (transformSkeleton == null
         || !TryValidateTransformSkeleton(transformSkeleton, out var boneCount, out failure)
         || !TryValidateFloatSkeleton(skeleton, out var floatSlotCount, out failure)
         || !TryGetSamplingContract(animation, out var sampledAnimation, out var sampling, out failure))
        {
            return false;
        }

        var transformSampleCapacity = boneCount;
        if (!TryValidatePartitions(
                binding,
                transformSkeleton,
                boneCount,
                transformSampleCapacity,
                out var partitions,
                out failure))
        {
            return false;
        }

        var transformSampleCount = mapper != null || !partitions.IsPresent
            ? transformSampleCapacity
            : partitions.TrackCount;
        if (!TryValidateTrackSampling(
                sampling: sampling,
                trackMap: binding->TransformTrackToBoneIndices,
                trackWeights: control->TransformTrackWeights,
                bindingTrackCount: animation->NumberOfTransformTracks,
                sampleCapacity: sampling.TransformCapacity,
                outputCapacity: transformSampleCapacity,
                mappedWriteCapacity: SkeletonMappingValidationUtility.GetTransformScratchWriteCapacity(transformSampleCapacity),
                unmappedSampleCount: transformSampleCount,
                referenceCount: boneCount,
                useTrackMap: !partitions.IsPresent,
                partitions: partitions,
                trackKind: "transform",
                out var transformRequest,
                out failure)
         || !TryValidateTrackSampling(
                sampling: sampling,
                trackMap: binding->FloatTrackToFloatSlotIndices,
                trackWeights: control->FloatTrackWeights,
                bindingTrackCount: animation->NumberOfFloatTracks,
                sampleCapacity: sampling.FloatCapacity,
                outputCapacity: floatSlotCount,
                mappedWriteCapacity: SkeletonMappingValidationUtility.GetFloatScratchWriteCapacity(floatSlotCount),
                unmappedSampleCount: floatSlotCount,
                referenceCount: floatSlotCount,
                useTrackMap: true,
                partitions: default,
                trackKind: "float",
                out var floatRequest,
                out failure))
        {
            return false;
        }

        return sampling.Path != AnimationSamplingPath.QuantizedPacked
            || TryValidateQuantizedData(
                (NativeQuantizedAnimation*)sampledAnimation,
                transformRequest,
                floatRequest,
                out failure);
    }

    private static bool TryGetSamplingContract(
        hkaAnimation* animation,
        out hkaAnimation* sampledAnimation,
        out SamplingContract contract,
        out SkeletonMappingValidationFailure failure)
    {
        sampledAnimation = animation;
        contract = default;
        failure = default;
        if (!SkeletonMappingValidationUtility.TryGetSamplingPath(animation->Type, out var path))
            return Fail("unsupported animation type", -1, (int)animation->Type, 0, out failure);

        var usesSourcePrefix = path == AnimationSamplingPath.Mirrored;
        if (usesSourcePrefix)
        {
            sampledAnimation = ((NativeMirroredAnimation*)animation)->Child;
            if (sampledAnimation == null
             || !SkeletonMappingValidationUtility.TryGetSamplingPath(sampledAnimation->Type, out path)
             || path is AnimationSamplingPath.Mirrored or AnimationSamplingPath.Unsupported)
            {
                return Fail(
                    "invalid mirrored animation child",
                    -1,
                    sampledAnimation == null ? -1 : (int)sampledAnimation->Type,
                    0,
                    out failure);
            }
        }

        contract = new SamplingContract(
            path,
            sampledAnimation->NumberOfTransformTracks,
            sampledAnimation->NumberOfFloatTracks,
            usesSourcePrefix);
        return true;
    }

    private static bool TryValidateQuantizedData(
        NativeQuantizedAnimation* animation,
        int transformRequest,
        int floatRequest,
        out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        if (!TryGetSpan(animation->Data, out var data)
         || data.Length < sizeof(NativeQuantizedHeader))
        {
            return Fail(
                "invalid quantized data",
                -1,
                animation->Data.Length,
                sizeof(NativeQuantizedHeader),
                out failure);
        }

        var header = MemoryMarshal.Read<NativeQuantizedHeader>(data);
        if (transformRequest < 0)
            return Fail("invalid quantized transform request", -1, transformRequest, 0, out failure);
        if (floatRequest < 0)
            return Fail("invalid quantized float request", -1, floatRequest, 0, out failure);

        var headerSize = header.HeaderSize;
        if (headerSize < sizeof(NativeQuantizedHeader)
         || headerSize > data.Length)
        {
            return Fail(
                "invalid quantized data range",
                -1,
                headerSize,
                data.Length,
                out failure);
        }

        var hasDynamicFrames = header.DynamicTranslationCount != 0
                            || header.DynamicRotationCount != 0
                            || header.DynamicScaleCount != 0
                            || header.DynamicFloatCount != 0;
        var minimumFrameCount = hasDynamicFrames ? MinimumDynamicQuantizedFrameCount : 1;
        if (header.FrameCount < minimumFrameCount)
        {
            return Fail(
                "invalid quantized frame count",
                -1,
                header.FrameCount,
                minimumFrameCount,
                out failure);
        }

        var requiredLength = (long)headerSize + (long)header.FrameCount * header.FrameSize;
        if (requiredLength > data.Length)
        {
            return Fail(
                "invalid quantized data range",
                -1,
                requiredLength > int.MaxValue ? int.MaxValue : (int)requiredLength,
                data.Length,
                out failure);
        }

        if (!TryValidateQuantizedMaskRange(
                "transform",
                sizeof(NativeQuantizedHeader),
                transformRequest,
                data.Length,
                out failure)
         || !TryValidateQuantizedMaskRange(
                "float",
                sizeof(NativeQuantizedHeader) + (long)transformRequest,
                floatRequest,
                data.Length,
                out failure))
        {
            return false;
        }

        var staticTransformCount = (long)header.StaticTranslationCount + header.StaticScaleCount;
        var dynamicTransformCount = (long)header.DynamicTranslationCount + header.DynamicScaleCount;
        var staticRotationIndices = (long)header.StaticIndicesOffset + 2 * staticTransformCount;
        var staticFloatIndices = staticRotationIndices + 2L * header.StaticRotationCount;
        var staticRotationValues = (long)header.StaticValuesOffset + 4 * staticTransformCount;
        var staticFloatValues = Align16(staticRotationValues + 6L * header.StaticRotationCount);
        var dynamicRotationIndices = (long)header.DynamicIndicesOffset + 2 * dynamicTransformCount;
        var dynamicFloatIndices = dynamicRotationIndices + 2L * header.DynamicRotationCount;
        var dynamicFloatOffsets = Align16((long)header.DynamicOffsetsOffset + 4 * dynamicTransformCount);
        var dynamicFloatScales = Align16((long)header.DynamicScalesOffset + 4 * dynamicTransformCount);
        var frameDataSize = 2 * dynamicTransformCount
            + 6L * header.DynamicRotationCount
            + 2L * header.DynamicFloatCount;

        if (!HasRange(
                sizeof(NativeQuantizedHeader),
                (long)header.SerializedTransformMaskCount + header.SerializedFloatMaskCount,
                headerSize)
         || !HasRange(header.StaticIndicesOffset, 2 * staticTransformCount, headerSize)
         || !HasRange(staticRotationIndices, 2L * header.StaticRotationCount, headerSize)
         || !HasRange(staticFloatIndices, 2L * header.StaticFloatCount, headerSize)
         || !HasRange(header.StaticValuesOffset, 4 * staticTransformCount, headerSize)
         || !HasRange(staticRotationValues, 6L * header.StaticRotationCount, headerSize)
         || !HasRange(staticFloatValues, 4L * header.StaticFloatCount, headerSize)
         || !HasRange(header.DynamicIndicesOffset, 2 * dynamicTransformCount, headerSize)
         || !HasRange(dynamicRotationIndices, 2L * header.DynamicRotationCount, headerSize)
         || !HasRange(dynamicFloatIndices, 2L * header.DynamicFloatCount, headerSize)
         || !HasRange(header.DynamicOffsetsOffset, 4 * dynamicTransformCount, headerSize)
         || !HasRange(header.DynamicScalesOffset, 4 * dynamicTransformCount, headerSize)
         || !HasRange(dynamicFloatOffsets, 4L * header.DynamicFloatCount, headerSize)
         || !HasRange(dynamicFloatScales, 4L * header.DynamicFloatCount, headerSize)
         || frameDataSize > header.FrameSize)
        {
            return Fail("invalid quantized table range", -1, headerSize, data.Length, out failure);
        }

        // dynamic scalar channels are the quantized paths that write packed component indices without a native bounds check
        return TryValidateQuantizedIndices(
                data,
                header.DynamicIndicesOffset,
                dynamicTransformCount,
                12L * transformRequest,
                "quantized transform component",
                out failure)
            && TryValidateQuantizedIndices(
                data,
                dynamicFloatIndices,
                header.DynamicFloatCount,
                floatRequest,
                "quantized float component",
                out failure);
    }

    private static bool TryValidateQuantizedIndices(
        ReadOnlySpan<byte> data,
        long offset,
        long count,
        long limit,
        string reason,
        out SkeletonMappingValidationFailure failure)
    {
        for (var i = 0L; i < count; i++)
        {
            var value = BinaryPrimitives.ReadUInt16LittleEndian(data[(int)(offset + 2 * i)..]);
            if (value >= limit)
                return Fail(reason, (int)i, value, (int)Math.Min(limit, int.MaxValue), out failure);
        }

        failure = default;
        return true;
    }

    private static bool TryValidateQuantizedMaskRange(
        string kind,
        long offset,
        int request,
        int dataLength,
        out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        var length = Math.Max(sizeof(uint), Align4((long)request));
        return HasRange(offset, length, dataLength) || Fail(
            $"invalid quantized {kind} mask range",
            -1,
            (int)Math.Min(offset + length, int.MaxValue),
            dataLength,
            out failure);
    }

    private static long Align16(long value)
        => (value + 15) & ~15L;

    private static long Align4(long value)
        => (value + 3) & ~3L;

    private static bool HasRange(long offset, long length, long containerLength)
        => length == 0 || offset >= 0 && length > 0 && offset <= containerLength - length;

    internal static bool TryValidateMapping(
        hkaAnimationBinding* binding,
        hkaSkeletonMapper* mapper,
        out SkeletonMappingOutputShape outputShape,
        out SkeletonMappingValidationFailure failure)
    {
        outputShape = default;
        failure = default;
        if (binding == null)
            return Fail("missing animation binding", out failure);
        if (mapper == null)
            return Fail("missing skeleton mapper", out failure);

        var animation = binding->Animation.ptr;
        if (animation == null)
            return Fail("missing animation", out failure);

        var mapping = &mapper->Mapping;
        var skeletonA = mapping->SkeletonA.ptr;
        var skeletonB = mapping->SkeletonB.ptr;
        if (skeletonA == null)
            return Fail("missing source skeleton", out failure);
        if (skeletonB == null)
            return Fail("missing destination skeleton", out failure);

        var additive = binding->BlendHint.Storage is 1 or 2;
        if (!TryValidateSkeleton(skeletonA, "source", requireReferencePose: additive, out var parentsA, out failure)
         || !TryValidateSkeleton(skeletonB, "destination", requireReferencePose: true, out var parentsB, out failure)
         || !TryValidateBinding(
                binding,
                animation,
                parentsA.Length,
                out var transformTracks,
                out var sourceCapacity,
                out failure))
        {
            return false;
        }

        if (!TryGetPaddedNativeSpan<hkaSkeletonMapperData.SimpleMapping, NativeSimpleMapping>(
                mapping->SimpleMappings,
                out var simpleMappings)
         || !TryGetPaddedNativeSpan<hkaSkeletonMapperData.ChainMapping, NativeChainMapping>(
                mapping->ChainMappings,
                out var chainMappings))
        {
            return Fail("invalid mapper array", out failure);
        }

        if (simpleMappings.Length > MaxNativeShortCount)
            return Fail("simple mapping count", -1, simpleMappings.Length, MaxNativeShortCount, out failure);
        if (chainMappings.Length > MaxNativeShortCount)
            return Fail("chain mapping count", -1, chainMappings.Length, MaxNativeShortCount, out failure);

        if (!TryValidateMappings(
                simpleMappings,
                chainMappings,
                parentsA,
                parentsB,
                transformTracks,
                out var destinationTrackCount,
                out failure))
        {
            return false;
        }

        if (mapping->KeepUnmappedLocal != 0)
        {
            if (!TryGetSpan(mapping->UnmappedBones, out var unmappedBones))
                return Fail("invalid unmapped bone array", out failure);

            for (var i = 0; i < unmappedBones.Length; i++)
            {
                if (!SkeletonMappingValidationUtility.IsValidBoneIndex(unmappedBones[i], parentsB.Length))
                    return Fail("unmapped destination bone", i, unmappedBones[i], parentsB.Length, out failure);
            }
        }

        outputShape = new SkeletonMappingOutputShape(
            parentsA.Length,
            sourceCapacity,
            parentsB.Length,
            destinationTrackCount);
        return true;
    }

    private static bool TryValidateBinding(
        hkaAnimationBinding* binding,
        hkaAnimation* animation,
        int sourceBoneCount,
        out ReadOnlySpan<short> transformTracks,
        out int sourceCapacity,
        out SkeletonMappingValidationFailure failure)
    {
        transformTracks = default;
        sourceCapacity = 0;
        failure = default;
        if (!TryGetTransformTracks(binding, animation, out transformTracks, out failure))
            return false;

        if (!SkeletonMappingValidationUtility.TryGetRequiredBoneIndexCapacity(
                transformTracks,
                sourceBoneCount,
                out sourceCapacity,
                out var invalidIndex))
        {
            return Fail(
                "negative transform track bone",
                invalidIndex,
                transformTracks[invalidIndex],
                0,
                out failure);
        }

        return true;
    }

    private static bool TryGetTransformTracks(
        hkaAnimationBinding* binding,
        hkaAnimation* animation,
        out ReadOnlySpan<short> transformTracks,
        out SkeletonMappingValidationFailure failure)
    {
        transformTracks = default;
        failure = default;
        if (!TryGetSpan(binding->TransformTrackToBoneIndices, out transformTracks))
            return Fail("invalid binding array", out failure);

        var trackCount = animation->NumberOfTransformTracks;
        if (trackCount is >= 0 and <= MaxNativeShortCount
         && transformTracks.Length <= trackCount)
        {
            return true;
        }

        return Fail(
            "transform track count",
            -1,
            transformTracks.Length,
            trackCount,
            out failure);
    }

    private static bool TryValidateMappings(
        ReadOnlySpan<NativeSimpleMapping> simpleMappings,
        ReadOnlySpan<NativeChainMapping> chainMappings,
        ReadOnlySpan<short> parentsA,
        ReadOnlySpan<short> parentsB,
        ReadOnlySpan<short> transformTracks,
        out int destinationTrackCount,
        out SkeletonMappingValidationFailure failure)
    {
        if (parentsA.Length <= StackBoneMapLimit)
        {
            Span<byte> mappedSourceBones = stackalloc byte[parentsA.Length];
            return TryValidateMappingsCore(
                simpleMappings,
                chainMappings,
                parentsA,
                parentsB,
                transformTracks,
                mappedSourceBones,
                out destinationTrackCount,
                out failure);
        }

        var rented = ArrayPool<byte>.Shared.Rent(parentsA.Length);
        try
        {
            return TryValidateMappingsCore(
                simpleMappings,
                chainMappings,
                parentsA,
                parentsB,
                transformTracks,
                rented.AsSpan(0, parentsA.Length),
                out destinationTrackCount,
                out failure);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool TryValidateMappingsCore(
        ReadOnlySpan<NativeSimpleMapping> simpleMappings,
        ReadOnlySpan<NativeChainMapping> chainMappings,
        ReadOnlySpan<short> parentsA,
        ReadOnlySpan<short> parentsB,
        ReadOnlySpan<short> transformTracks,
        Span<byte> mappedSourceBones,
        out int destinationTrackCount,
        out SkeletonMappingValidationFailure failure)
    {
        destinationTrackCount = 0;
        // the game only emits mappings whose full source path has tracks
        mappedSourceBones.Clear();
        foreach (var boneIndex in transformTracks)
        {
            if (SkeletonMappingValidationUtility.IsValidBoneIndex(boneIndex, mappedSourceBones.Length))
                mappedSourceBones[boneIndex] = 1;
        }

        for (var i = 0; i < simpleMappings.Length; i++)
        {
            ref readonly var simple = ref simpleMappings[i];
            if (!SkeletonMappingValidationUtility.IsValidBoneIndex(simple.BoneA, parentsA.Length))
                return Fail("source simple mapping bone", i, simple.BoneA, parentsA.Length, out failure);
            if (!SkeletonMappingValidationUtility.IsValidBoneIndex(simple.BoneB, parentsB.Length))
                return Fail("destination simple mapping bone", i, simple.BoneB, parentsB.Length, out failure);

            if (mappedSourceBones[simple.BoneA] != 0
             && ++destinationTrackCount > MaxNativeShortCount)
            {
                return Fail("mapped track count", i, destinationTrackCount, MaxNativeShortCount, out failure);
            }
        }

        for (var i = 0; i < chainMappings.Length; i++)
        {
            ref readonly var chain = ref chainMappings[i];
            if (!IsValidChain(chain, parentsA.Length, parentsB.Length, i, out failure))
                return false;

            if (!SkeletonMappingValidationUtility.TryGetAncestorPathLength(
                    parentsA,
                    chain.StartBoneA,
                    chain.EndBoneA,
                    out _))
            {
                return Fail("source chain hierarchy", i, chain.StartBoneA, chain.EndBoneA, out failure);
            }

            if (!SkeletonMappingValidationUtility.TryGetAncestorPathLength(
                    parentsB,
                    chain.StartBoneB,
                    chain.EndBoneB,
                    out var destinationPathLength))
            {
                return Fail("destination chain hierarchy", i, chain.StartBoneB, chain.EndBoneB, out failure);
            }

            if (!SkeletonMappingValidationUtility.IsAncestorPathMapped(
                    parentsA,
                    mappedSourceBones,
                    chain.StartBoneA,
                    chain.EndBoneA))
            {
                // missing tracks are valid here, the game skips the whole chain
                continue;
            }

            destinationTrackCount += destinationPathLength;
            if (destinationTrackCount > MaxNativeShortCount)
                return Fail("mapped track count", i, destinationTrackCount, MaxNativeShortCount, out failure);
        }

        failure = default;
        return true;
    }

    private static bool TryValidateSkeleton(
        hkaSkeleton* skeleton,
        string role,
        bool requireReferencePose,
        out ReadOnlySpan<short> parents,
        out SkeletonMappingValidationFailure failure)
    {
        parents = default;
        failure = default;
        if (!TryGetSpan(skeleton->Bones, out var bones)
         || !TryGetSpan(skeleton->ParentIndices, out parents)
         || bones.Length is <= 0 or > MaxNativeShortCount
         || parents.Length < bones.Length)
        {
            return Fail($"invalid {role} skeleton arrays", -1, parents.Length, bones.Length, out failure);
        }

        parents = parents[..bones.Length];
        if (!SkeletonMappingValidationUtility.TryValidateHierarchy(parents, out var invalidIndex, out var invalidValue))
            return Fail($"invalid {role} skeleton hierarchy", invalidIndex, invalidValue, parents.Length, out failure);

        if (requireReferencePose
         && (!TryGetSpan(skeleton->ReferencePose, out var referencePose)
          || referencePose.Length < bones.Length))
        {
            // evaluation uses these bone ids to index ReferencePose
            return Fail($"invalid {role} reference pose", -1, skeleton->ReferencePose.Length, bones.Length, out failure);
        }

        return true;
    }

    private static bool IsValidChain(
        NativeChainMapping chain,
        int sourceBoneCount,
        int destinationBoneCount,
        int index,
        out SkeletonMappingValidationFailure failure)
    {
        if (!SkeletonMappingValidationUtility.IsValidBoneIndex(chain.StartBoneA, sourceBoneCount))
            return Fail("source chain start bone", index, chain.StartBoneA, sourceBoneCount, out failure);
        if (!SkeletonMappingValidationUtility.IsValidBoneIndex(chain.EndBoneA, sourceBoneCount))
            return Fail("source chain end bone", index, chain.EndBoneA, sourceBoneCount, out failure);
        if (!SkeletonMappingValidationUtility.IsValidBoneIndex(chain.StartBoneB, destinationBoneCount))
            return Fail("destination chain start bone", index, chain.StartBoneB, destinationBoneCount, out failure);
        if (!SkeletonMappingValidationUtility.IsValidBoneIndex(chain.EndBoneB, destinationBoneCount))
            return Fail("destination chain end bone", index, chain.EndBoneB, destinationBoneCount, out failure);

        failure = default;
        return true;
    }

    private static bool TryGetPaddedNativeSpan<TSource, TNative>(
        hkArray<TSource> array,
        out ReadOnlySpan<TNative> span)
        where TSource : unmanaged
        where TNative : unmanaged
    {
        span = default;
        if (sizeof(TNative) < sizeof(TSource) || !HasValidArrayShape(array))
            return false;

        // the game spaces these structs 0x40 and 0x70 bytes apart, but actually I guess CS is not using the correct sizes
        span = array.Length == 0 ? [] : new ReadOnlySpan<TNative>(array.Data, array.Length);
        return true;
    }

    private static bool TryGetSpan<T>(hkArray<T> array, out ReadOnlySpan<T> span) where T : unmanaged
    {
        span = default;
        if (!HasValidArrayShape(array))
            return false;

        span = array.Length == 0 ? [] : new ReadOnlySpan<T>(array.Data, array.Length);
        return true;
    }

    internal static bool HasValidArrayShape<T>(hkArray<T> array) where T : unmanaged
        => array.Length >= 0
        && array.Capacity >= array.Length
        && (array.Capacity == 0 || array.Data != null);

    private static bool Fail(string reason, out SkeletonMappingValidationFailure failure)
        => Fail(reason, -1, 0, 0, out failure);

    private static bool Fail(
        string reason,
        int index,
        int value,
        int limit,
        out SkeletonMappingValidationFailure failure)
    {
        failure = new SkeletonMappingValidationFailure(reason, index, value, limit);
        return false;
    }
}
