using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.Diagnostics;
using LightlessSync.LightlessConfiguration;
using LightlessSync.FileCache;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.Services.Animation;

/// <summary> owns pap parsing, pap cache access, and skeleton queries for animation filtering </summary>
internal sealed class PapAnimationService
{
    private readonly ILogger<PapAnimationService> _logger;
    private readonly PapHavokRuntimeService _papHavokRuntimeService;
    private readonly AnimationRuntimeCacheManager _animationRuntimeCacheManager;
    private readonly LightlessConfigService _configService;
    private readonly ConcurrentDictionary<string, AnimationInflightOperation<PapMetadataLoadOutcome>> _papMetadataInflight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedPapMetadataEntry> _papMetadataCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedPapParseArtifactEntry> _papParseArtifactCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _papParseArtifactCacheLock = new();
    private long _papParseArtifactCacheBytes;

    private static readonly TimeSpan PapMetadataCacheTtl = TimeSpan.FromHours(4);
    private static readonly TimeSpan PapParseArtifactCacheTtl = TimeSpan.FromMinutes(2);
    private const int MaxPapMetadataCacheEntries = 1337;
    private const int MaxPapParseArtifactCacheEntries = 64;
    private const long MaxPapParseArtifactCacheBytes = 32L * 1024L * 1024L;

    private readonly record struct CachedPapMetadataEntry(
        PapMetadata? Metadata,
        AnimationRejection? Rejection,
        FileGenerationSnapshot? Generation,
        DateTime LastAccessUtc);

    private readonly record struct CachedPapParseArtifactEntry(
        PapMetadata Metadata,
        PreparedPapHavok Payload,
        PapFileLayout Layout,
        DateTime LastAccessUtc);

    public PapAnimationService(
        ILogger<PapAnimationService> logger,
        PapHavokRuntimeService papHavokRuntimeService,
        AnimationRuntimeCacheManager animationRuntimeCacheManager,
        LightlessConfigService configService)
    {
        _logger                       = logger;
        _papHavokRuntimeService       = papHavokRuntimeService;
        _animationRuntimeCacheManager = animationRuntimeCacheManager;
        _configService                = configService;
    }

    public IReadOnlyList<SkeletonDefinition>? GetActiveSkeletonDefinitions(GameObjectHandler handler)
        => AnimationSkeletonUtility.GetActiveSkeletonDefinitions(handler, _logger, _configService.Current.VerboseDiagnosticLogging);

    public void DumpLocalSkeletonIndices(GameObjectHandler handler, string? filter = null)
        => AnimationSkeletonUtility.DumpLocalSkeletonIndices(handler, _logger, filter);

    public Task<string?> ResolveFaceTargetSkeletonGamePathAsync(string? glamourerState, string familyCode,
        CancellationToken cancellationToken)
        => _papHavokRuntimeService.ResolveFaceTargetSkeletonGamePathAsync(glamourerState, familyCode, cancellationToken);

    public async Task<PapHavokParseResult> ParseHavokBytesAsync(
        byte[] havokData,
        string hash,
        CancellationToken cancellationToken)
        => await _papHavokRuntimeService.ParseHavokBytesAsync(havokData, hash, cancellationToken).ConfigureAwait(false);

    public async Task<PapHavokRebuildResult> TryRebuildPapHavokForIncomingSkeletonAsync(
        PreparedPapHavok payload,
        PapMetadata papMetadata,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        string hash,
        bool allowInterleavedTrackStrip,
        CancellationToken cancellationToken)
        => await _papHavokRuntimeService.TryRebuildPapHavokForIncomingSkeletonAsync(
            payload,
            papMetadata,
            incomingSklbFiles,
            fallbackVanillaSkeletonGamePaths,
            targetSkeletonSignature,
            hash,
            allowInterleavedTrackStrip,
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

    public async Task<IReadOnlyList<PapTargetFitResult>> CheckPapsFitTargetSkeletonsAsync(
        IReadOnlyList<PapMetadata> papMetadataEntries,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        CancellationToken cancellationToken)
        => await _papHavokRuntimeService.CheckPapsFitTargetSkeletonsAsync(
            papMetadataEntries,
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

    public async Task<PapMetadataLoadOutcome> GetOrParsePapMetadataAsync(
        string hash,
        string? papPath,
        CancellationToken cancellationToken)
        => await GetOrParsePapMetadataCoreAsync(hash, papPath, cancellationToken, includeParseArtifacts: false).ConfigureAwait(false);

    public async Task<PapMetadataLoadOutcome> GetOrParsePapMetadataForRebuildAsync(
        string hash,
        string? papPath,
        CancellationToken cancellationToken)
    {
        PapMetadataLoadOutcome outcome = await GetOrParsePapMetadataCoreAsync(hash, papPath, cancellationToken,
            includeParseArtifacts: true).ConfigureAwait(false);
        PapMetadataLoadResult? result = outcome.Result;
        if (result?.Layout is not { } layout || string.Equals(layout.SourcePath, papPath, StringComparison.Ordinal))
            return outcome;

        return outcome with { Result = result with { Layout = string.IsNullOrWhiteSpace(papPath) ? null : layout with { SourcePath = papPath } } };
    }

    private async Task<PapMetadataLoadOutcome> GetOrParsePapMetadataCoreAsync(
        string hash,
        string? papPath,
        CancellationToken cancellationToken,
        bool includeParseArtifacts)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(hash))
            return new(null, Error: "PAP content hash is missing");

        var normalizedHash = AnimationCacheUtility.NormalizeCacheKey(hash);
        if (string.IsNullOrWhiteSpace(normalizedHash))
            return new(null, Error: "PAP content hash is missing");

        if (TryGetCachedPapMetadataLoadResult(normalizedHash, papPath, includeParseArtifacts, out var cachedResult))
            return cachedResult;

        if (TryGetPersistedPapMetadata(normalizedHash, out var storedMetadata))
        {
            OperationTimingProfile.CountCurrent("penumbra.pap_metadata.persisted_hit");
            StorePapMetadataInMemory(normalizedHash, storedMetadata);
            return new(new(storedMetadata, null, null));
        }

        var inflightResult = await TryJoinInflightPapMetadataParseAsync(normalizedHash, cancellationToken).ConfigureAwait(false);
        if (inflightResult.Joined)
        {
            OperationTimingProfile.CountCurrent("penumbra.pap_metadata.inflight_join");
            return ToLoadOutcome(inflightResult.Result, includeParseArtifacts);
        }

        if (TryGetCachedPapMetadataLoadResult(normalizedHash, papPath, includeParseArtifacts, out cachedResult))
            return cachedResult;

        if (TryGetPersistedPapMetadata(normalizedHash, out storedMetadata))
        {
            OperationTimingProfile.CountCurrent("penumbra.pap_metadata.persisted_hit");
            StorePapMetadataInMemory(normalizedHash, storedMetadata);
            return new(new(storedMetadata, null, null));
        }

        if (string.IsNullOrWhiteSpace(papPath) || !File.Exists(papPath))
        {
            OperationTimingProfile.CountCurrent("penumbra.pap_metadata.missing_file");
            return new(null, Error: "PAP file missing on disk");
        }

        OperationTimingProfile.CountCurrent("penumbra.pap_metadata.fresh_parse");
        var parsedMetadata = await WaitForPapMetadataParseAsync(normalizedHash, papPath, cancellationToken).ConfigureAwait(false);
        return ToLoadOutcome(parsedMetadata, includeParseArtifacts);
    }

    private static PapMetadataLoadOutcome ToLoadOutcome(PapMetadataLoadOutcome outcome, bool includeParseArtifacts)
        => includeParseArtifacts || outcome.Result is not { } result
            ? outcome
            : outcome with { Result = result with { Payload = null, Layout = null } };

    private async Task<(bool Joined, PapMetadataLoadOutcome Result)> TryJoinInflightPapMetadataParseAsync(
        string normalizedHash,
        CancellationToken cancellationToken)
        => await AnimationInflightUtility.TryJoinAsync(_papMetadataInflight, normalizedHash, cancellationToken).ConfigureAwait(false);

    private async Task<PapMetadataLoadOutcome> WaitForPapMetadataParseAsync(
        string normalizedHash,
        string papPath,
        CancellationToken cancellationToken)
        => await AnimationInflightUtility.GetOrStartAsync(
            _papMetadataInflight,
            normalizedHash,
            operationToken => ParsePapMetadataWithHavokAsync(normalizedHash, papPath, operationToken),
            cancellationToken).ConfigureAwait(false);

    private async Task<PapMetadataLoadOutcome> ParsePapMetadataWithHavokAsync(
        string normalizedHash,
        string papPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (TryGetCachedPapMetadataLoadResult(normalizedHash, papPath, true, out var cachedResult))
            return cachedResult;

        (bool Success, byte[]? Bytes, PapFileLayout? Layout, string Reason, FileGenerationSnapshot? Generation) readSuccess;
        using (OperationTimingProfile.MeasureCurrent("penumbra.pap_file_read"))
        {
            readSuccess = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileGenerationSnapshot? generation = FileGenerationIdentityReader.TryRead(papPath, out var snapshot) ? snapshot : null;
                var success = TryReadHavokBytesFromPap(papPath, out var bytes, out var layout, out var failureReason);
                return (Success: success, Bytes: bytes, Layout: layout, Reason: failureReason, Generation: generation);
            }, cancellationToken).ConfigureAwait(false);
        }

        if (!readSuccess.Success || readSuccess.Bytes is not { Length: > 8 } || readSuccess.Layout is null)
        {
            var reason = string.IsNullOrWhiteSpace(readSuccess.Reason) ? "unknown parse failure" : readSuccess.Reason;
            _logger.LogWarning("Could not parse PAP hash={hash}, path={path}: {reason}", normalizedHash, papPath, reason);
            return new(null, Error: reason);
        }

        cancellationToken.ThrowIfCancellationRequested();

        PapHavokParseResult parseResult;
        PreparedPapHavok? payload;
        using (OperationTimingProfile.MeasureCurrent("penumbra.pap_hkx_parse"))
        {
            AnimationRejection? rejection;
            (payload, rejection) = await PreparedPapHavok.CreateAsync(
                readSuccess.Bytes, cancellationToken, readSuccess.Layout.MaxHavokBindingIndex).ConfigureAwait(false);
            if (rejection != null)
            {
                if (readSuccess.Generation is { } generation
                    && FileGenerationIdentityReader.TryRead(papPath, out var current) && generation == current)
                {
                    _papMetadataCache[normalizedHash] = new(null, rejection, generation, DateTime.UtcNow);
                    TrimPapMetadataCache();
                }

                _logger.LogWarning("Could not build PAP metadata hash={hash}, path={path}: {reason}", normalizedHash, papPath, rejection.Reason);
                return new(null, rejection);
            }

            parseResult = await _papHavokRuntimeService.ParsePreparedHavokAsync(payload!, normalizedHash,
                cancellationToken).ConfigureAwait(false);
        }
        if (!parseResult.Success || parseResult.Metadata is null)
        {
            var reason = string.IsNullOrWhiteSpace(parseResult.Reason) ? "unknown havok parse failure" : parseResult.Reason;
            _logger.LogWarning("Could not build PAP metadata hash={hash}, path={path}: {reason}", normalizedHash, papPath, reason);
            return new(null, Error: reason);
        }

        PapMetadata storedMetadata;
        using (OperationTimingProfile.MeasureCurrent("penumbra.pap_metadata_store"))
        {
            storedMetadata = StorePapMetadata(normalizedHash, parseResult.Metadata, saveToDisk: true);
            StorePapParseArtifact(normalizedHash, storedMetadata, payload!, readSuccess.Layout);
        }
        return new(new(storedMetadata, payload!, readSuccess.Layout));
    }

    private bool TryGetCachedPapMetadataLoadResult(
        string normalizedHash,
        string? papPath,
        bool includeParseArtifacts,
        out PapMetadataLoadOutcome result)
    {
        if (includeParseArtifacts && TryGetCachedPapParseArtifact(normalizedHash, out var artifact))
        {
            OperationTimingProfile.CountCurrent("penumbra.pap_metadata.artifact_hit");
            result = new(artifact);
            return true;
        }

        if (TryGetCachedPapMetadata(normalizedHash, papPath, out result))
        {
            OperationTimingProfile.CountCurrent("penumbra.pap_metadata.memory_hit");
            return true;
        }

        result = null!;
        return false;
    }

    private bool TryGetCachedPapMetadata(string normalizedHash, string? papPath, out PapMetadataLoadOutcome result)
    {
        result = null!;

        if (!_papMetadataCache.TryGetValue(normalizedHash, out var cached))
            return false;

        var now = DateTime.UtcNow;
        if ((now - cached.LastAccessUtc) > PapMetadataCacheTtl
            || cached.Metadata == null && (string.IsNullOrWhiteSpace(papPath)
                || !FileGenerationIdentityReader.TryRead(papPath, out var generation) || cached.Generation != generation))
        {
            _papMetadataCache.TryRemove(new KeyValuePair<string, CachedPapMetadataEntry>(normalizedHash, cached));
            return false;
        }

        var refreshed = cached with { LastAccessUtc = now };
        _papMetadataCache.TryUpdate(normalizedHash, refreshed, cached);
        result = cached.Metadata is { } metadata ? new(new(metadata, null, null)) : new(null, cached.Rejection);
        return true;
    }

    private bool TryGetPersistedPapMetadata(string normalizedHash, out PapMetadata metadata)
    {
        metadata = null!;
        return _animationRuntimeCacheManager.TryGetPapMetadata(normalizedHash, out metadata);
    }

    internal bool TryGetCachedPapParseArtifact(string normalizedHash, out PapMetadataLoadResult result)
    {
        result = null!;
        var now = DateTime.UtcNow;

        lock (_papParseArtifactCacheLock)
        {
            if (!_papParseArtifactCache.TryGetValue(normalizedHash, out var cached))
                return false;

            if ((now - cached.LastAccessUtc) > PapParseArtifactCacheTtl)
            {
                RemovePapParseArtifactNoLock(normalizedHash);
                return false;
            }

            var refreshed = cached with { LastAccessUtc = now };
            _papParseArtifactCache[normalizedHash] = refreshed;
            result = new PapMetadataLoadResult(refreshed.Metadata, refreshed.Payload, refreshed.Layout);
            return true;
        }
    }

    private PapMetadata StorePapMetadata(string normalizedHash, PapMetadata papMetadata, bool saveToDisk)
    {
        var normalizedMetadata = NormalizePapMetadata(papMetadata);
        StorePapMetadataInMemory(normalizedHash, normalizedMetadata);
        _animationRuntimeCacheManager.UpsertPapMetadata(normalizedHash, CachedPapMetadataCacheEntry.FromMetadata(normalizedMetadata), persistMutation: saveToDisk);
        return normalizedMetadata;
    }

    private void StorePapMetadataInMemory(string normalizedHash, PapMetadata papMetadata)
    {
        _papMetadataCache[normalizedHash] = new CachedPapMetadataEntry(papMetadata, null, null, DateTime.UtcNow);
        TrimPapMetadataCache();
    }

    internal void StorePapParseArtifact(
        string normalizedHash,
        PapMetadata papMetadata,
        PreparedPapHavok payload,
        PapFileLayout layout)
    {
        if (payload.Bytes.Length > MaxPapParseArtifactCacheBytes)
            return;

        var now = DateTime.UtcNow;
        var entry = new CachedPapParseArtifactEntry(papMetadata, payload, layout, now);

        lock (_papParseArtifactCacheLock)
        {
            RemovePapParseArtifactNoLock(normalizedHash);
            _papParseArtifactCache[normalizedHash] = entry;
            _papParseArtifactCacheBytes += payload.Bytes.Length;
            TrimPapParseArtifactCacheNoLock(now);
        }
    }

    private void TrimPapMetadataCache()
    {
        if (_papMetadataCache.Count <= MaxPapMetadataCacheEntries)
            return;

        var entriesToRemove = _papMetadataCache
            .OrderBy(static pair => pair.Value.LastAccessUtc)
            .Take(Math.Max(0, _papMetadataCache.Count - MaxPapMetadataCacheEntries))
            .ToList();

        foreach (var entry in entriesToRemove)
            _papMetadataCache.TryRemove(entry);
    }

    private void TrimPapParseArtifactCacheNoLock(DateTime now)
    {
        while (TryGetPapParseArtifactToRemoveNoLock(now, out var key))
            RemovePapParseArtifactNoLock(key);
    }

    private bool TryGetPapParseArtifactToRemoveNoLock(DateTime now, out string keyToRemove)
    {
        keyToRemove = string.Empty;
        var trimForSize = _papParseArtifactCache.Count > MaxPapParseArtifactCacheEntries
            || _papParseArtifactCacheBytes > MaxPapParseArtifactCacheBytes;
        var oldestAccessUtc = DateTime.MaxValue;

        foreach (var (key, entry) in _papParseArtifactCache)
        {
            if ((now - entry.LastAccessUtc) > PapParseArtifactCacheTtl)
            {
                keyToRemove = key;
                return true;
            }

            if (trimForSize && entry.LastAccessUtc < oldestAccessUtc)
            {
                keyToRemove = key;
                oldestAccessUtc = entry.LastAccessUtc;
            }
        }

        return trimForSize && keyToRemove.Length > 0;
    }

    private void RemovePapParseArtifactNoLock(string normalizedHash)
    {
        if (_papParseArtifactCache.Remove(normalizedHash, out var entry))
            _papParseArtifactCacheBytes = Math.Max(0, _papParseArtifactCacheBytes - entry.Payload.Bytes.Length);
    }

    private static PapMetadata NormalizePapMetadata(PapMetadata papMetadata)
        => papMetadata with
        {
            Bindings = papMetadata.Bindings
                .Select(static binding => binding with { TransformBoneIndices = [.. binding.TransformBoneIndices] })
                .ToArray(),
        };

}
