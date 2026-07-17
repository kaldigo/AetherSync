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
internal readonly record struct SkeletonMappingOutputShape(int SourceBoneCount, int DestinationBoneCount, int DestinationTrackCount);

internal static unsafe class SkeletonMappingValidator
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

    public static bool TryValidate(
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

        return TryValidate(binding, mapper, out outputShape, out failure);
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

        // direct combiners skip destination ids, but their sample buffers still use skeleton capacity
        if (mapper == null
         && (!TryValidateTrackMap(
                 binding->TransformTrackToBoneIndices,
                 animation->NumberOfTransformTracks,
                 "transform",
                 out failure)
          || !TryValidateSampleCount(animation->NumberOfTransformTracks, boneCount, "transform", out failure)))
        {
            return false;
        }

        return (mapper == null || TryValidate(binding, mapper, out _, out failure))
            && TryValidateTrackMap(
                binding->FloatTrackToFloatSlotIndices,
                animation->NumberOfFloatTracks,
                "float",
                out failure)
            && TryValidateSampleCount(animation->NumberOfFloatTracks, floatSlotCount, "float", out failure)
            && TryValidatePartitions(binding, skeleton, boneCount, out failure);
    }

    internal static bool TryValidate(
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

        if (!TryValidateSkeleton(skeletonA, "source", requireReferencePose: false, out var parentsA, out failure)
         || !TryValidateSkeleton(skeletonB, "destination", requireReferencePose: true, out var parentsB, out failure)
         || !TryValidateBinding(binding, animation, parentsA.Length, out var transformTracks, out failure)
         || !TryValidatePartitions(binding, skeletonB, parentsB.Length, out failure)
         || !TryGetAlignedSpan<hkaSkeletonMapperData.SimpleMapping, NativeSimpleMapping>(mapping->SimpleMappings, out var simpleMappings)
         || !TryGetAlignedSpan<hkaSkeletonMapperData.ChainMapping, NativeChainMapping>(mapping->ChainMappings, out var chainMappings))
        {
            if (string.IsNullOrEmpty(failure.Reason))
                failure = new SkeletonMappingValidationFailure("invalid mapper array");
            return false;
        }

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

        outputShape = new SkeletonMappingOutputShape(parentsA.Length, parentsB.Length, destinationTrackCount);
        return true;
    }

    private static bool TryValidateBinding(
        hkaAnimationBinding* binding,
        hkaAnimation* animation,
        int sourceBoneCount,
        out ReadOnlySpan<short> transformTracks,
        out SkeletonMappingValidationFailure failure)
    {
        transformTracks = default;
        failure = default;
        if (!TryGetTransformTracks(binding, animation, out transformTracks, out failure))
            return false;

        for (var i = 0; i < transformTracks.Length; i++)
        {
            if (transformTracks[i] < 0)
                return Fail("negative transform track bone", i, transformTracks[i], 0, out failure);
            if (transformTracks[i] >= sourceBoneCount)
                return Fail("transform track bone", i, transformTracks[i], sourceBoneCount, out failure);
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

        if (animation->NumberOfTransformTracks == transformTracks.Length
         && transformTracks.Length <= MaxNativeShortCount)
        {
            return true;
        }

        return Fail(
            "transform track count",
            -1,
            transformTracks.Length,
            animation->NumberOfTransformTracks,
            out failure);
    }

    private static bool TryValidateSamplingSkeleton(
        hkaSkeleton* skeleton,
        out int boneCount,
        out int floatSlotCount,
        out SkeletonMappingValidationFailure failure)
    {
        boneCount = skeleton->Bones.Length;
        floatSlotCount = skeleton->FloatSlots.Length;
        failure = default;
        if (!HasValidArrayShape(skeleton->Bones)
         || boneCount is <= 0 or > MaxNativeShortCount)
        {
            return Fail("invalid animation skeleton bones", -1, boneCount, MaxNativeShortCount, out failure);
        }

        if (!HasValidArrayShape(skeleton->ReferencePose)
         || skeleton->ReferencePose.Length < boneCount)
        {
            return Fail("invalid animation reference pose", -1, skeleton->ReferencePose.Length, boneCount, out failure);
        }

        if (!HasValidArrayShape(skeleton->FloatSlots)
         || floatSlotCount > 0
         && (!HasValidArrayShape(skeleton->ReferenceFloats)
          || skeleton->ReferenceFloats.Length < floatSlotCount))
        {
            return Fail("invalid animation reference floats", -1, skeleton->ReferenceFloats.Length, floatSlotCount, out failure);
        }

        return true;
    }

    private static bool TryValidateSampleCount(
        int trackCount,
        int capacity,
        string trackKind,
        out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        return trackCount <= capacity
            || Fail($"{trackKind} sample count", -1, trackCount, capacity, out failure);
    }

    private static bool TryValidateTrackMap(
        hkArray<short> trackMap,
        int trackCount,
        string trackKind,
        out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        if (trackCount < 0 || !HasValidArrayShape(trackMap))
            return Fail($"invalid {trackKind} track map", -1, trackMap.Length, trackCount, out failure);

        // null maps use the native identity path
        if (trackMap.Data == null)
            return trackMap.Length == 0 || Fail($"invalid {trackKind} track map", out failure);

        return trackMap.Length == trackCount
            || Fail($"{trackKind} track count", -1, trackMap.Length, trackCount, out failure);
    }

    private static bool TryValidatePartitions(
        hkaAnimationBinding* binding,
        hkaSkeleton* skeleton,
        int boneCount,
        out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        if (!TryGetSpan(binding->PartitionIndices, out var partitionIndices))
            return Fail("invalid binding partition array", out failure);
        if (partitionIndices.Length == 0)
            return true;
        if (!TryGetSpan(skeleton->Partitions, out var partitions))
            return Fail("invalid skeleton partition array", out failure);

        for (var i = 0; i < partitionIndices.Length; i++)
        {
            var partitionIndex = partitionIndices[i];
            if (!SkeletonMappingValidationUtility.IsValidBoneIndex(partitionIndex, partitions.Length))
                return Fail("binding partition", i, partitionIndex, partitions.Length, out failure);

            ref readonly var partition = ref partitions[partitionIndex];
            var startBone = partition.StartBoneIndex;
            var partitionBoneCount = partition.NumBones;
            if (partitionBoneCount > 0
             && (startBone < 0 || startBone > boneCount - partitionBoneCount))
            {
                return Fail("skeleton partition range", partitionIndex, startBone, boneCount, out failure);
            }
        }

        return true;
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

    private static bool TryGetSpan<T>(hkArray<T> array, out ReadOnlySpan<T> span) where T : unmanaged
    {
        span = default;
        if (!HasValidArrayShape(array))
            return false;
        if (array.Length == 0)
        {
            span = [];
            return true;
        }
        span = new ReadOnlySpan<T>(array.Data, array.Length);
        return true;
    }

    private static bool TryGetAlignedSpan<TSource, TAligned>(hkArray<TSource> array, out ReadOnlySpan<TAligned> span)
        where TSource : unmanaged
        where TAligned : unmanaged
    {
        span = default;
        if (!HasValidArrayShape(array))
            return false;
        if (array.Length == 0)
        {
            span = [];
            return true;
        }

        span = new ReadOnlySpan<TAligned>(array.Data, array.Length);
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
