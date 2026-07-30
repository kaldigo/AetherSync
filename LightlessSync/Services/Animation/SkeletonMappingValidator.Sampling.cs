using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;

namespace LightlessSync.Services.Animation;

internal static unsafe partial class SkeletonMappingValidator
{
    private readonly record struct PartitionSampling(bool IsPresent, int TrackCount);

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

    private static bool TryValidateTrackSampling(
        hkaAnimation.AnimationType animationType,
        hkArray<short> trackMap,
        hkArray<byte> trackWeights,
        int encodedTrackCount,
        int outputCapacity,
        int mappedWriteCapacity,
        int unmappedSampleCount,
        int referenceCount,
        bool fixedOutputUsesMappedSource,
        bool useTrackMap,
        PartitionSampling partitions,
        string trackKind,
        out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        if (encodedTrackCount is < 0 or > MaxNativeShortCount)
            return Fail($"{trackKind} track count", -1, encodedTrackCount, MaxNativeShortCount, out failure);
        if (!TryGetSpan(trackMap, out var mappedDestinations))
            return Fail($"invalid {trackKind} track map", -1, trackMap.Length, trackMap.Capacity, out failure);
        if (!TryGetSpan(trackWeights, out var weights))
            return Fail($"invalid {trackKind} track weights", -1, trackWeights.Length, trackWeights.Capacity, out failure);

        var hasMap = useTrackMap && !mappedDestinations.IsEmpty;
        if (hasMap && mappedDestinations.Length > encodedTrackCount)
        {
            return Fail(
                $"{trackKind} track map count",
                -1,
                mappedDestinations.Length,
                encodedTrackCount,
                out failure);
        }

        if (!SkeletonMappingValidationUtility.TryGetSamplingPath(animationType, out var samplingPath))
            return Fail($"unsupported {trackKind} animation type", -1, (int)animationType, 0, out failure);

        // fixed formats sample into runtime output instead of the mapped source buffer below
        if (samplingPath == AnimationSamplingPath.FixedOutput)
        {
            return TryValidateFixedOutputSampling(
                mappedDestinations,
                weights,
                encodedTrackCount,
                outputCapacity,
                fixedOutputUsesMappedSource,
                hasMap,
                partitions,
                trackKind,
                out failure);
        }

        return TryValidateSourceSampling(
            samplingPath,
            mappedDestinations,
            weights,
            encodedTrackCount,
            outputCapacity,
            mappedWriteCapacity,
            unmappedSampleCount,
            referenceCount,
            hasMap,
            partitions,
            trackKind,
            out failure);
    }

    private static bool TryValidateFixedOutputSampling(
        ReadOnlySpan<short> mappedDestinations,
        ReadOnlySpan<byte> weights,
        int encodedTrackCount,
        int outputCapacity,
        bool usesMappedSource,
        bool hasMap,
        PartitionSampling partitions,
        string trackKind,
        out SkeletonMappingValidationFailure failure)
    {
        if (usesMappedSource)
        {
            if (!SkeletonMappingValidationUtility.IsSourceSampleCountSafe(outputCapacity, encodedTrackCount))
                return Fail($"{trackKind} source sample count", -1, outputCapacity, encodedTrackCount, out failure);
        }
        else if (!SkeletonMappingValidationUtility.IsFixedOutputCapacitySafe(encodedTrackCount, outputCapacity))
        {
            return Fail($"{trackKind} sample capacity", -1, encodedTrackCount, outputCapacity, out failure);
        }

        failure = default;
        if (weights.IsEmpty)
            return true;
        if (partitions.IsPresent)
            return TryValidateMinimumWeightCount(weights, partitions.TrackCount, trackKind, out failure);
        if (!hasMap)
            return TryValidateMinimumWeightCount(weights, outputCapacity, trackKind, out failure);

        if (weights.Length > mappedDestinations.Length)
        {
            return Fail(
                $"{trackKind} track weight count",
                -1,
                weights.Length,
                mappedDestinations.Length,
                out failure);
        }

        for (var i = 0; i < weights.Length; i++)
        {
            if (mappedDestinations[i] >= 0)
                continue;

            return Fail(
                $"{trackKind} weighted destination",
                i,
                mappedDestinations[i],
                outputCapacity,
                out failure);
        }

        return true;
    }

    private static bool TryValidateSourceSampling(
        AnimationSamplingPath samplingPath,
        ReadOnlySpan<short> mappedDestinations,
        ReadOnlySpan<byte> weights,
        int encodedTrackCount,
        int outputCapacity,
        int mappedWriteCapacity,
        int unmappedSampleCount,
        int referenceCount,
        bool hasMap,
        PartitionSampling partitions,
        string trackKind,
        out SkeletonMappingValidationFailure failure)
    {
        var requestedSampleCount = unmappedSampleCount;
        if (hasMap)
        {
            if (!TryValidateMinimumWeightCount(weights, mappedDestinations.Length, trackKind, out failure))
                return false;

            if (!SkeletonMappingValidationUtility.TryGetMappedSourceSampleCount(
                    mappedDestinations,
                    weights,
                    outputCapacity,
                    mappedWriteCapacity,
                    out requestedSampleCount,
                    out var invalidIndex))
            {
                return Fail(
                    $"{trackKind} mapped destination",
                    invalidIndex,
                    mappedDestinations[invalidIndex],
                    mappedWriteCapacity,
                    out failure);
            }
        }

        var availableSourceCount = samplingPath == AnimationSamplingPath.ReferencePose
            ? referenceCount
            : encodedTrackCount;
        if (!SkeletonMappingValidationUtility.IsSourceSampleCountSafe(
                requestedSampleCount,
                availableSourceCount))
        {
            return Fail(
                $"{trackKind} source sample count",
                -1,
                requestedSampleCount,
                availableSourceCount,
                out failure);
        }

        var requiredWeightCount = partitions.IsPresent
            ? partitions.TrackCount
            : hasMap
                ? mappedDestinations.Length
                : requestedSampleCount;
        return TryValidateMinimumWeightCount(weights, requiredWeightCount, trackKind, out failure);
    }

    private static bool TryValidateMinimumWeightCount(
        ReadOnlySpan<byte> weights,
        int requiredCount,
        string trackKind,
        out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        return weights.IsEmpty || weights.Length >= requiredCount
            || Fail($"{trackKind} track weight count", -1, weights.Length, requiredCount, out failure);
    }

    private static bool TryValidatePartitions(
        hkaAnimationBinding* binding,
        hkaSkeleton* skeleton,
        int boneCount,
        int sampleCapacity,
        out PartitionSampling sampling,
        out SkeletonMappingValidationFailure failure)
    {
        sampling = default;
        failure = default;
        if (sampleCapacity is < 0 or > MaxNativeShortCount)
            return Fail("transform track count", -1, sampleCapacity, MaxNativeShortCount, out failure);
        if (!TryGetSpan(binding->PartitionIndices, out var partitionIndices))
            return Fail("invalid binding partition array", out failure);
        if (partitionIndices.Length == 0)
            return true;
        if (!TryGetSpan(skeleton->Partitions, out var partitions))
            return Fail("invalid skeleton partition array", out failure);

        var sampledTrackCount = 0;
        for (var i = 0; i < partitionIndices.Length; i++)
        {
            var partitionIndex = partitionIndices[i];
            if (!SkeletonMappingValidationUtility.IsValidBoneIndex(partitionIndex, partitions.Length))
                return Fail("binding partition", i, partitionIndex, partitions.Length, out failure);

            ref readonly var partition = ref partitions[partitionIndex];
            var startBone = partition.StartBoneIndex;
            var partitionBoneCount = partition.NumBones;
            if (partitionBoneCount > 0
             && (startBone < 0
              || startBone > boneCount - partitionBoneCount
              || startBone > sampleCapacity - partitionBoneCount))
            {
                return Fail("skeleton partition range", partitionIndex, startBone, sampleCapacity, out failure);
            }

            if (partitionBoneCount > sampleCapacity - sampledTrackCount)
            {
                return Fail(
                    "partition sample count",
                    i,
                    sampledTrackCount + partitionBoneCount,
                    sampleCapacity,
                    out failure);
            }

            if (partitionBoneCount > 0)
                sampledTrackCount += partitionBoneCount;
        }

        sampling = new PartitionSampling(true, sampledTrackCount);
        return true;
    }
}
