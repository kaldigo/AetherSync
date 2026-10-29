using LightlessSync.PlayerData.Factories;
using System.Text.RegularExpressions;

namespace LightlessSync.Services.Animation;

public static partial class PapValidationUtility
{
    private static readonly Regex _bucketPathRegex = BucketRegex();
    private static readonly Regex _bucketSklRegex = SklRegex();
    private static readonly Regex _bucketLooseRegex = LooseBucketRegex();

    public static string CanonicalizeSkeletonKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var normalized = raw.Replace('\\', '/').Trim();

        var underscore = normalized.LastIndexOf('_');
        if (underscore > 0 && underscore + 1 < normalized.Length && char.IsDigit(normalized[underscore + 1]))
            normalized = normalized[..underscore];

        if (normalized.StartsWith("skeleton", StringComparison.OrdinalIgnoreCase))
            return "skeleton";

        var match = _bucketPathRegex.Match(normalized);
        if (match.Success)
            return match.Groups["bucket"].Value.ToLowerInvariant();

        match = _bucketSklRegex.Match(normalized);
        if (match.Success)
            return match.Groups["bucket"].Value.ToLowerInvariant();

        match = _bucketLooseRegex.Match(normalized);
        if (match.Success)
            return match.Groups["bucket"].Value.ToLowerInvariant();

        return string.Empty;
    }

    public static bool IsPapCompatibleWithTargetSkeletons(
        PapMetadata metadata,
        IReadOnlyList<SkeletonDefinition> targetSkeletons,
        AnimationValidationMode mode,
        out string reason)
        => IsPapCompatibleWithTargetSkeletons(
            metadata,
            AnimationSkeletonUtility.BuildTargetSkeletonDefinitionSet(targetSkeletons),
            mode,
            out reason);

    internal static bool IsPapCompatibleWithTargetSkeletons(
        PapMetadata metadata,
        TargetSkeletonDefinitionSet targetSkeletons,
        AnimationValidationMode mode,
        out string reason)
    {
        reason = string.Empty;

        if (mode == AnimationValidationMode.Off)
            return true;

        if (metadata.RequiresPayloadRepair)
        {
            reason = "PAP payload requires repair before playback";
            return false;
        }

        if (targetSkeletons.Ordered.Count == 0)
        {
            reason = "No target skeletons were available";
            return false;
        }

        if (metadata.Bindings.Count == 0)
        {
            // Empty animation container, trivially fits
            return true;
        }

        foreach (var binding in metadata.Bindings)
        {
            if (!IsBindingCompatibleWithAnyTargetSkeleton(binding, targetSkeletons, out reason))
                return false;
        }

        return true;
    }

    private static bool IsBindingCompatibleWithAnyTargetSkeleton(
        PapBindingMetadata binding,
        TargetSkeletonDefinitionSet targetSkeletons,
        out string reason)
    {
        reason = string.Empty;
        string lastReason = string.Empty;

        foreach (var skeleton in targetSkeletons.Ordered)
        {
            if (IsBindingCompatibleWithSkeleton(binding, skeleton, out lastReason))
                return true;
        }

        reason = $"Binding '{binding.RawSkeletonName}' was not compatible with any of {targetSkeletons.Ordered.Count} target skeleton(s): {lastReason}";
        return false;
    }

    public static bool DoesPapFitTargetSkeletonsAsIs(
        PapMetadata metadata,
        IReadOnlyList<SkeletonDefinition> targetSkeletons,
        out string reason)
        => DoesPapFitTargetSkeletonsAsIs(
            metadata,
            AnimationSkeletonUtility.BuildTargetSkeletonDefinitionSet(targetSkeletons),
            out reason);

    internal static bool DoesPapFitTargetSkeletonsAsIs(
        PapMetadata metadata,
        TargetSkeletonDefinitionSet targetSkeletons,
        out string reason)
    {
        reason = string.Empty;

        if (targetSkeletons.Ordered.Count == 0)
        {
            reason = "No target skeletons were available";
            return false;
        }

        if (metadata.Bindings.Count == 0)
        {
            // Empty animation container, trivially fits
            return true;
        }

        foreach (var binding in metadata.Bindings)
        {
            if (!DoesBindingFitSelectedTargetSkeletonAsIs(binding, targetSkeletons, out reason))
                return false;
        }

        return true;
    }

    private static bool DoesBindingFitSelectedTargetSkeletonAsIs(
        PapBindingMetadata binding,
        TargetSkeletonDefinitionSet targetSkeletons,
        out string reason)
    {
        if (!TryResolveTargetSkeleton(binding, targetSkeletons, out var targetSkeleton, out reason))
            return false;

        return DoesBindingFitTargetSkeletonAsIs(binding, targetSkeleton, out reason);
    }

    internal static bool TryResolveTargetSkeleton(
        PapBindingMetadata binding,
        IReadOnlyList<SkeletonDefinition> targetSkeletons,
        out SkeletonDefinition targetSkeleton,
        out string failureReason)
        => TryResolveTargetSkeleton(
            binding,
            AnimationSkeletonUtility.BuildTargetSkeletonDefinitionSet(targetSkeletons),
            out targetSkeleton,
            out failureReason);

    internal static bool TryResolveTargetSkeleton(
        PapBindingMetadata binding,
        TargetSkeletonDefinitionSet targetSkeletons,
        out SkeletonDefinition targetSkeleton,
        out string failureReason)
    {
        targetSkeleton = null!;
        failureReason = string.Empty;

        if (targetSkeletons.Ordered.Count == 0)
        {
            failureReason = $"No target skeletons were available for PAP binding '{binding.RawSkeletonName}'";
            return false;
        }

        if (!string.IsNullOrEmpty(binding.NormalizedSkeletonName))
        {
            if (targetSkeletons.Exact.TryGetValue(binding.NormalizedSkeletonName, out var exact))
            {
                targetSkeleton = exact;
                return true;
            }
        }

        if (TryResolveKindMatchedTargetSkeleton(binding, targetSkeletons, out targetSkeleton, out failureReason))
            return true;

        if (!string.IsNullOrEmpty(failureReason))
            return false;

        var bucketKey = CanonicalizeSkeletonKey(binding.RawSkeletonName);
        if (!string.IsNullOrEmpty(bucketKey) && !string.Equals(bucketKey, "skeleton", StringComparison.OrdinalIgnoreCase))
        {
            if (targetSkeletons.ByBucket.TryGetValue(bucketKey, out var bucketMatches))
            {
                if (bucketMatches.Count == 1)
                {
                    targetSkeleton = bucketMatches[0];
                    return true;
                }

                if (bucketMatches.Count > 1)
                {
                    failureReason = $"Multiple target skeletons matched PAP binding '{binding.RawSkeletonName}'";
                    return false;
                }
            }
        }

        if (targetSkeletons.Ordered.Count == 1)
        {
            targetSkeleton = targetSkeletons.Ordered[0];
            return true;
        }

        failureReason = $"Multiple target skeletons were available for PAP binding '{binding.RawSkeletonName}'";
        return false;
    }

    private static bool TryResolveKindMatchedTargetSkeleton(
        PapBindingMetadata binding,
        TargetSkeletonDefinitionSet targetSkeletons,
        out SkeletonDefinition targetSkeleton,
        out string failureReason)
    {
        targetSkeleton = null!;
        failureReason = string.Empty;

        var skeletonKind = GetBindingTargetSkeletonKind(binding);
        if (skeletonKind == null)
            return false;

        SkeletonDefinition? match = null;
        for (int i = 0; i < targetSkeletons.Ordered.Count; ++i)
        {
            SkeletonDefinition candidate = targetSkeletons.Ordered[i];
            if (!IsTargetSkeletonKind(candidate, skeletonKind))
                continue;
            if (match != null)
            {
                failureReason = $"Multiple {skeletonKind} target skeletons matched PAP binding '{binding.RawSkeletonName}'";
                return false;
            }

            match = candidate;
        }

        if (match == null)
        {
            failureReason = $"No {skeletonKind} target skeleton was available for PAP binding '{binding.RawSkeletonName}'";
            return false;
        }

        targetSkeleton = match;
        return true;
    }

    private static string? GetBindingTargetSkeletonKind(PapBindingMetadata binding)
    {
        if (AnimationTargetUtility.IsFaceSkeletonName(binding.NormalizedSkeletonName)
            || AnimationTargetUtility.IsFaceSkeletonName(binding.RawSkeletonName))
        {
            return "face";
        }

        if (AnimationTargetUtility.IsBaseSkeletonName(binding.NormalizedSkeletonName)
            || AnimationTargetUtility.IsBaseSkeletonName(binding.RawSkeletonName))
        {
            return "base";
        }

        return null;
    }

    private static bool IsTargetSkeletonKind(SkeletonDefinition definition, string skeletonKind)
    {
        var pathOrName = definition.GamePath ?? definition.RawName;
        return string.Equals(skeletonKind, "face", StringComparison.Ordinal)
            ? AnimationTargetUtility.IsFaceSkeletonName(pathOrName)
            : AnimationTargetUtility.IsBaseSkeletonName(pathOrName);
    }

    private static bool IsBindingCompatibleWithSkeleton(
        PapBindingMetadata binding,
        SkeletonDefinition targetSkeleton,
        out string reason)
    {
        reason = string.Empty;

        if (binding.HasNegativeTransformBoneIndices)
        {
            reason = $"PAP binding '{binding.RawSkeletonName}' contained negative transform track indices";
            return false;
        }

        if (binding.TransformBoneIndices.Count == 0)
            return true;

        foreach (var idx in binding.TransformBoneIndices)
        {
            if (idx >= targetSkeleton.BoneCount)
            {
                reason = $"PAP binding '{binding.RawSkeletonName}' used bone index {idx} (max={binding.MaxTransformBoneIndex}) that did not fit target skeleton '{targetSkeleton.RawName}' (boneCount={targetSkeleton.BoneCount})";
                return false;
            }
        }

        return true;
    }

    private static bool DoesBindingFitTargetSkeletonAsIs(
        PapBindingMetadata binding,
        SkeletonDefinition targetSkeleton,
        out string reason)
    {
        reason = string.Empty;

        if (binding.HasNegativeTransformBoneIndices)
        {
            reason = $"PAP binding '{binding.RawSkeletonName}' contained negative transform track indices";
            return false;
        }

        if (binding.MaxTransformBoneIndex < 0)
            return true;

        if (binding.MaxTransformBoneIndex < targetSkeleton.BoneCount)
            return true;

        reason = $"PAP binding '{binding.RawSkeletonName}' used bone index {binding.MaxTransformBoneIndex} that did not fit target skeleton '{targetSkeleton.RawName}' (boneCount={targetSkeleton.BoneCount})";
        return false;
    }

    [GeneratedRegex(@"(?i)(?:^|/)(?<bucket>[cdmw]\d{4})(?:/|$)", RegexOptions.Compiled, "en-NL")]
    private static partial Regex BucketRegex();

    [GeneratedRegex(@"(?i)\bskl_(?<bucket>[cdmw]\d{4})[a-z]\d{4}\b", RegexOptions.Compiled, "en-NL")]
    private static partial Regex SklRegex();

    [GeneratedRegex(@"(?i)(?<![a-z0-9])(?<bucket>[cdmw]\d{4})(?!\d)", RegexOptions.Compiled, "en-NL")]
    private static partial Regex LooseBucketRegex();
}
