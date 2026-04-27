using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.Services.Animation;

/// <summary> owns pap parsing, pap cache access, and skeleton queries for animation filtering </summary>
internal sealed class PapAnimationService
{
    private readonly ILogger<PapAnimationService> _logger;
    private readonly PapHavokRuntimeService _papHavokRuntimeService;
    private readonly AnimationRuntimeCacheManager _animationRuntimeCacheManager;
    private readonly ConcurrentDictionary<string, AnimationInflightOperation<ParsedPapMetadataEntry?>> _papMetadataInflight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedPapMetadataEntry> _papMetadataCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan PapMetadataCacheTtl = TimeSpan.FromHours(4);
    private const int MaxPapMetadataCacheEntries = 1337;

    private readonly record struct CachedPapMetadataEntry(
        PapMetadata Metadata,
        DateTime LastAccessUtc);

    private readonly record struct ParsedPapMetadataEntry(
        PapMetadata Metadata,
        byte[] HavokBytes);

    public PapAnimationService(
        ILogger<PapAnimationService> logger,
        PapHavokRuntimeService papHavokRuntimeService,
        AnimationRuntimeCacheManager animationRuntimeCacheManager)
    {
        _logger                       = logger;
        _papHavokRuntimeService       = papHavokRuntimeService;
        _animationRuntimeCacheManager = animationRuntimeCacheManager;
    }

    public IReadOnlyList<SkeletonDefinition>? GetActiveSkeletonDefinitions(GameObjectHandler handler)
        => AnimationSkeletonUtility.GetActiveSkeletonDefinitions(handler, _logger);

    public void DumpLocalSkeletonIndices(GameObjectHandler handler, string? filter = null)
        => AnimationSkeletonUtility.DumpLocalSkeletonIndices(handler, _logger, filter);

    public async Task<PapHavokParseResult> ParseHavokBytesAsync(
        byte[] havokData,
        string hash,
        CancellationToken cancellationToken)
        => await _papHavokRuntimeService.ParseHavokBytesAsync(havokData, hash, cancellationToken).ConfigureAwait(false);

    public async Task<PapHavokRebuildResult> TryRebuildPapHavokForIncomingSkeletonAsync(
        byte[] papHavokBytes,
        PapMetadata papMetadata,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        string hash,
        bool allowInterleavedTrackStrip,
        int maxHavokBindingIndex,
        CancellationToken cancellationToken)
        => await _papHavokRuntimeService.TryRebuildPapHavokForIncomingSkeletonAsync(
            papHavokBytes,
            papMetadata,
            incomingSklbFiles,
            fallbackVanillaSkeletonGamePaths,
            targetSkeletonSignature,
            hash,
            allowInterleavedTrackStrip,
            maxHavokBindingIndex,
            cancellationToken).ConfigureAwait(false);

    public async Task<PapValidationResult> ValidatePapAgainstTargetSkeletonsAsync(
        PapMetadata papMetadata,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        AnimationValidationMode mode,
        CancellationToken cancellationToken)
        => await _papHavokRuntimeService.ValidatePapAgainstTargetSkeletonsAsync(
            papMetadata,
            incomingSklbFiles,
            fallbackVanillaSkeletonGamePaths,
            targetSkeletonSignature,
            mode,
            cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<PapValidationResult>> ValidatePapsAgainstTargetSkeletonsAsync(
        IReadOnlyList<PapMetadata> papMetadataEntries,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        AnimationValidationMode mode,
        CancellationToken cancellationToken)
        => await _papHavokRuntimeService.ValidatePapsAgainstTargetSkeletonsAsync(
            papMetadataEntries,
            incomingSklbFiles,
            fallbackVanillaSkeletonGamePaths,
            targetSkeletonSignature,
            mode,
            cancellationToken).ConfigureAwait(false);

    public async Task<SkeletonDefinition?> ParseSkeletonDefinitionFromHavokBytesAsync(
        byte[] havokData,
        string rawName,
        string hashTag,
        string? identity,
        string? gamePath,
        string? resolvedPath,
        CancellationToken cancellationToken)
        => await _papHavokRuntimeService.ParseSkeletonDefinitionFromHavokBytesAsync(
            havokData, rawName, hashTag, identity, gamePath, resolvedPath, cancellationToken).ConfigureAwait(false);

    public async Task<PapTargetFitResult> CheckPapFitsTargetSkeletonsAsync(
        PapMetadata papMetadata,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        CancellationToken cancellationToken)
        => await _papHavokRuntimeService.CheckPapFitsTargetSkeletonsAsync(
            papMetadata,
            incomingSklbFiles,
            fallbackVanillaSkeletonGamePaths,
            targetSkeletonSignature,
            cancellationToken).ConfigureAwait(false);

    public static bool IsPapCompatibleWithTargetSkeletons(
        PapMetadata metadata,
        TargetSkeletonDefinitionSet targetSkeletons,
        AnimationValidationMode mode,
        out string reason)
        => PapValidationUtility.IsPapCompatibleWithTargetSkeletons(
            metadata,
            targetSkeletons,
            mode,
            out reason);

    public static bool TryReadHavokBytesFromPap(string papPath, out byte[]? havokBytes, out string failureReason)
        => PapFileUtility.TryReadHavokBytesFromPap(papPath, out havokBytes, out failureReason);

    public static bool TryReadHavokBytesFromPap(string papPath, out byte[]? havokBytes, out PapFileLayout? papFileLayout, out string failureReason)
        => PapFileUtility.TryReadHavokBytesFromPap(papPath, out havokBytes, out papFileLayout, out failureReason);

    public static bool TryReadPapLayout(string papPath, out PapFileLayout papLayout, out string failureReason)
        => PapFileUtility.TryReadPapLayout(papPath, out papLayout, out failureReason);

    public static bool TryRewritePapWithHavokPayload(
        PapFileLayout sourcePapLayout,
        byte[] havokBytes,
        string outputPapPath,
        out string failureReason)
        => PapFileUtility.TryRewritePapWithHavokPayload(sourcePapLayout, havokBytes, outputPapPath, out failureReason);

    public async Task<PapMetadata?> GetOrParsePapMetadataAsync(
        string hash,
        string? papPath,
        CancellationToken cancellationToken)
        => (await GetOrParsePapMetadataCoreAsync(hash, papPath, cancellationToken, includeHavokBytesOnColdMiss: false).ConfigureAwait(false))?.Metadata;

    public async Task<PapMetadataLoadResult?> GetOrParsePapMetadataForRebuildAsync(
        string hash,
        string? papPath,
        CancellationToken cancellationToken)
        => await GetOrParsePapMetadataCoreAsync(hash, papPath, cancellationToken, includeHavokBytesOnColdMiss: true).ConfigureAwait(false);

    private async Task<PapMetadataLoadResult?> GetOrParsePapMetadataCoreAsync(
        string hash,
        string? papPath,
        CancellationToken cancellationToken,
        bool includeHavokBytesOnColdMiss)
    {
        if (string.IsNullOrWhiteSpace(hash))
            return null;

        var normalizedHash = AnimationCacheUtility.NormalizeCacheKey(hash);
        if (string.IsNullOrWhiteSpace(normalizedHash))
            return null;

        if (TryGetCachedPapMetadata(normalizedHash, out var cachedMetadata))
            return new PapMetadataLoadResult(cachedMetadata, null);

        if (TryGetPersistedPapMetadata(normalizedHash, out var persistedMetadata))
        {
            StorePapMetadataInMemory(normalizedHash, persistedMetadata);
            return new PapMetadataLoadResult(persistedMetadata, null);
        }

        var inflightResult = await TryJoinInflightPapMetadataParseAsync(normalizedHash, cancellationToken).ConfigureAwait(false);
        if (inflightResult.Joined)
        {
            if (inflightResult.Result is not { } joinedMetadata)
                return null;

            return new PapMetadataLoadResult(
                joinedMetadata.Metadata,
                includeHavokBytesOnColdMiss ? joinedMetadata.HavokBytes : null);
        }

        if (TryGetCachedPapMetadata(normalizedHash, out cachedMetadata))
            return new PapMetadataLoadResult(cachedMetadata, null);

        if (TryGetPersistedPapMetadata(normalizedHash, out persistedMetadata))
        {
            StorePapMetadataInMemory(normalizedHash, persistedMetadata);
            return new PapMetadataLoadResult(persistedMetadata, null);
        }

        if (string.IsNullOrWhiteSpace(papPath) || !File.Exists(papPath))
            return null;

        var parsedMetadata = await WaitForPapMetadataParseAsync(normalizedHash, papPath, cancellationToken).ConfigureAwait(false);
        if (parsedMetadata is null)
            return null;

        return new PapMetadataLoadResult(
            parsedMetadata.Value.Metadata,
            includeHavokBytesOnColdMiss ? parsedMetadata.Value.HavokBytes : null);
    }

    private async Task<(bool Joined, ParsedPapMetadataEntry? Result)> TryJoinInflightPapMetadataParseAsync(
        string normalizedHash,
        CancellationToken cancellationToken)
        => await AnimationInflightUtility.TryJoinAsync(_papMetadataInflight, normalizedHash, cancellationToken).ConfigureAwait(false);

    private async Task<ParsedPapMetadataEntry?> WaitForPapMetadataParseAsync(
        string normalizedHash,
        string papPath,
        CancellationToken cancellationToken)
        => await AnimationInflightUtility.GetOrStartAsync(
            _papMetadataInflight,
            normalizedHash,
            operationToken => ParsePapMetadataWithHavokAsync(normalizedHash, papPath, operationToken),
            cancellationToken).ConfigureAwait(false);

    private async Task<ParsedPapMetadataEntry?> ParsePapMetadataWithHavokAsync(
        string normalizedHash,
        string papPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var readSuccess = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var success = TryReadHavokBytesFromPap(papPath, out var bytes, out var failureReason);
            return (Success: success, Bytes: bytes, Reason: failureReason);
        }, cancellationToken).ConfigureAwait(false);

        if (!readSuccess.Success || readSuccess.Bytes is not { Length: > 8 })
        {
            var reason = string.IsNullOrWhiteSpace(readSuccess.Reason) ? "unknown parse failure" : readSuccess.Reason;
            _logger.LogWarning("Could not parse PAP hash={hash}, path={path}: {reason}", normalizedHash, papPath, reason);
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var parseResult = await ParseHavokBytesAsync(readSuccess.Bytes, normalizedHash, cancellationToken).ConfigureAwait(false);
        if (!parseResult.Success || parseResult.Metadata is null)
        {
            var reason = string.IsNullOrWhiteSpace(parseResult.Reason) ? "unknown havok parse failure" : parseResult.Reason;
            _logger.LogWarning("Could not build PAP metadata hash={hash}, path={path}: {reason}", normalizedHash, papPath, reason);
            return null;
        }

        var storedMetadata = StorePapMetadata(normalizedHash, parseResult.Metadata, saveToDisk: true);
        return new ParsedPapMetadataEntry(storedMetadata, readSuccess.Bytes);
    }

    private bool TryGetCachedPapMetadata(string normalizedHash, out PapMetadata metadata)
    {
        metadata = null!;

        if (!_papMetadataCache.TryGetValue(normalizedHash, out var cached))
            return false;

        var now = DateTime.UtcNow;
        if ((now - cached.LastAccessUtc) > PapMetadataCacheTtl)
        {
            _papMetadataCache.TryRemove(normalizedHash, out _);
            return false;
        }

        var refreshed = cached with { LastAccessUtc = now };
        _papMetadataCache[normalizedHash] = refreshed;
        metadata = refreshed.Metadata;
        return true;
    }

    private bool TryGetPersistedPapMetadata(string normalizedHash, out PapMetadata metadata)
    {
        metadata = null!;

        if (_animationRuntimeCacheManager.TryGetPapMetadata(normalizedHash, out metadata))
            return true;
        
        return false;
    }

    private PapMetadata StorePapMetadata(string normalizedHash, PapMetadata papMetadata, bool saveToDisk)
    {
        var normalizedMetadata = NormalizePapMetadata(papMetadata);
        StorePapMetadataInMemory(normalizedHash, normalizedMetadata);
        _animationRuntimeCacheManager.UpsertPapMetadata(normalizedHash, ToCacheEntry(normalizedMetadata), persistMutation: saveToDisk);
        return normalizedMetadata;
    }

    private void StorePapMetadataInMemory(string normalizedHash, PapMetadata papMetadata)
    {
        _papMetadataCache[normalizedHash] = new CachedPapMetadataEntry(papMetadata, DateTime.UtcNow);
        TrimPapMetadataCache();
    }

    private void TrimPapMetadataCache()
    {
        if (_papMetadataCache.Count <= MaxPapMetadataCacheEntries)
            return;

        var keysToRemove = _papMetadataCache
            .OrderBy(static pair => pair.Value.LastAccessUtc)
            .Take(Math.Max(0, _papMetadataCache.Count - MaxPapMetadataCacheEntries))
            .Select(static pair => pair.Key)
            .ToList();

        foreach (var key in keysToRemove)
            _papMetadataCache.TryRemove(key, out _);
    }

    private static PapMetadata NormalizePapMetadata(PapMetadata papMetadata)
        => new(
            papMetadata.Bindings
                .Select(static binding => binding with { TransformBoneIndices = [.. binding.TransformBoneIndices] })
                .ToArray(),
            papMetadata.MaxTransformBoneIndex,
            papMetadata.HasCompressedBindings,
            papMetadata.HasAnnotationTracks,
            papMetadata.HasPartitionIndices);

    private static CachedPapMetadataCacheEntry ToCacheEntry(PapMetadata papMetadata)
        => new()
        {
            Bindings =
            [
                .. papMetadata.Bindings.Select(static binding => new CachedPapBindingMetadataCacheEntry
                {
                    RawSkeletonName = binding.RawSkeletonName,
                    NormalizedSkeletonName = binding.NormalizedSkeletonName,
                    TransformTrackCount = binding.TransformTrackCount,
                    MaxTransformBoneIndex = binding.MaxTransformBoneIndex,
                    TransformBoneIndices = [.. binding.TransformBoneIndices],
                    HasNegativeTransformBoneIndices = binding.HasNegativeTransformBoneIndices,
                    HasPartitionIndices = binding.HasPartitionIndices,
                    HasAnnotationTracks = binding.HasAnnotationTracks,
                    AnimationType = binding.AnimationType,
                    IsCompressed = binding.IsCompressed,
                }),
            ],
            MaxTransformBoneIndex = papMetadata.MaxTransformBoneIndex,
            HasCompressedBindings = papMetadata.HasCompressedBindings,
            HasAnnotationTracks = papMetadata.HasAnnotationTracks,
            HasPartitionIndices = papMetadata.HasPartitionIndices,
        };

}
