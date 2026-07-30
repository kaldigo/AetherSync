using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Mapper;
using FFXIVClientStructs.Havok.Animation.Playback;
using FFXIVClientStructs.Havok.Animation.Playback.Control;
using FFXIVClientStructs.Havok.Animation.Playback.Control.Default;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using System.Buffers;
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

    private const int MaxNativeShortCount = short.MaxValue;
    private const int StackBoneMapLimit = 512;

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

        if (!TryValidateSamplingSkeleton(skeleton, out var boneCount, out var floatSlotCount, out failure))
            return false;

        var mapperShape = default(SkeletonMappingOutputShape);
        if (mapper != null && !TryValidateMapping(binding, mapper, out mapperShape, out failure))
            return false;

        // Havok samples direct controls into the active skeleton and mapped controls into mapper SkeletonA before retargeting
        var transformSampleCapacity = mapper == null ? boneCount : mapperShape.SourceBoneCount;
        if (!TryValidatePartitions(
                binding,
                skeleton,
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
        return TryValidateTrackSampling(
                animationType: animation->Type,
                trackMap: binding->TransformTrackToBoneIndices,
                trackWeights: control->TransformTrackWeights,
                encodedTrackCount: animation->NumberOfTransformTracks,
                outputCapacity: transformSampleCapacity,
                mappedWriteCapacity: SkeletonMappingValidationUtility.GetTransformScratchWriteCapacity(transformSampleCapacity),
                unmappedSampleCount: transformSampleCount,
                referenceCount: boneCount,
                fixedOutputUsesMappedSource: mapper != null,
                useTrackMap: !partitions.IsPresent,
                partitions: partitions,
                trackKind: "transform",
                out failure)
            && TryValidateTrackSampling(
                animationType: animation->Type,
                trackMap: binding->FloatTrackToFloatSlotIndices,
                trackWeights: control->FloatTrackWeights,
                encodedTrackCount: animation->NumberOfFloatTracks,
                outputCapacity: floatSlotCount,
                mappedWriteCapacity: SkeletonMappingValidationUtility.GetFloatScratchWriteCapacity(floatSlotCount),
                unmappedSampleCount: floatSlotCount,
                referenceCount: floatSlotCount,
                fixedOutputUsesMappedSource: false,
                useTrackMap: true,
                partitions: default,
                trackKind: "float",
                out failure);
    }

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
