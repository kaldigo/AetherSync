namespace LightlessSync.PlayerData.Pairs;

public readonly record struct PapBucketBoneInfo(
    int Count,
    ushort MinIdx,
    ushort MaxIdx);

public readonly record struct BlockedPapEntry(
    string Hash,
    List<string> GamePaths,
    string Reason);

public readonly record struct ValidatedPapEntry(
    string Hash,
    bool WasBlocked,
    Dictionary<string, PapBucketBoneInfo> BoneIndexInfo);

/// <summary>Per-partial skeleton data read from the live DrawObject.</summary>
public readonly record struct RenderedPartialSkeleton(
    int PartialIndex,
    string RawFilename,
    string BucketKey,
    int HandleBoneCount,
    int HavokBoneCount,
    bool HandleIsNull = false);

public sealed class AnimationValidationSnapshot
{
    /// <summary>Skeleton buckets from parsed SKLB files in the pair's FileReplacements. Key=bucket (e.g. "c0801"), Value=bone count (-1 if unknown).</summary>
    public required Dictionary<string, int> PairDataSkeletons { get; init; }

    /// <summary>Bone count from the pair's base body SKLB (the /base/b skeleton), or null if not present/parseable.</summary>
    public required int? PairDataBodyBoneCount { get; init; }

    /// <summary>Bucket key for the pair's base body SKLB, or null if not present.</summary>
    public required string? PairDataBodyBucket { get; init; }

    /// <summary>Per-partial skeleton data from the live DrawObject.</summary>
    public required List<RenderedPartialSkeleton> RenderedPartials { get; init; }

    /// <summary>PAPs blocked during this apply cycle.</summary>
    public required List<BlockedPapEntry> BlockedPaps { get; init; }

    /// <summary>All PAPs that went through validation (blocked or not).</summary>
    public required List<ValidatedPapEntry> ValidatedPaps { get; init; }

    public required DateTime CapturedAtUtc { get; init; }
}

/// <summary>Mutable builder used during the apply pipeline to accumulate validation data, then frozen into a snapshot.</summary>
internal sealed class AnimationValidationSnapshotBuilder
{
    private readonly Dictionary<string, int> _pairDataSkeletons = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<BlockedPapEntry> _blockedPaps = [];
    private readonly List<ValidatedPapEntry> _validatedPaps = [];
    private int? _bodyBoneCount;
    private string? _bodyBucket;

    public void AddPairDataSkeleton(string bucket, int boneCount)
    {
        _pairDataSkeletons[bucket] = boneCount;
    }

    public void SetBodySkeleton(string bucket, int boneCount)
    {
        _bodyBucket = bucket;
        _bodyBoneCount = boneCount;
    }

    public void AddBlockedPap(string hash, List<string> gamePaths, string reason,
        Dictionary<string, PapBucketBoneInfo>? boneIndexInfo = null)
    {
        _blockedPaps.Add(new BlockedPapEntry(hash, gamePaths, reason));
        _validatedPaps.Add(new ValidatedPapEntry(hash, true, boneIndexInfo ?? []));
    }

    public void AddValidatedPap(string hash, Dictionary<string, PapBucketBoneInfo> boneIndexInfo)
    {
        _validatedPaps.Add(new ValidatedPapEntry(hash, false, boneIndexInfo));
    }

    public AnimationValidationSnapshot Build(List<RenderedPartialSkeleton> renderedPartials)
    {
        return new AnimationValidationSnapshot
        {
            PairDataSkeletons = new Dictionary<string, int>(_pairDataSkeletons, StringComparer.OrdinalIgnoreCase),
            PairDataBodyBoneCount = _bodyBoneCount,
            PairDataBodyBucket = _bodyBucket,
            RenderedPartials = renderedPartials,
            BlockedPaps = [.. _blockedPaps],
            ValidatedPaps = [.. _validatedPaps],
            CapturedAtUtc = DateTime.UtcNow,
        };
    }
}
