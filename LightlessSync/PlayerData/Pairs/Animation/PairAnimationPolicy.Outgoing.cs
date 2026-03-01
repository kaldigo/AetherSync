using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Factories;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using PlayerCharacterDataFragment = LightlessSync.PlayerData.Data.CharacterDataFragmentPlayer;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairAnimationPolicy
{
    private readonly ILogger? _logger;
    private readonly DalamudUtilService? _dalamudUtil;
    private readonly FileCacheManager? _fileCacheManager;
    private readonly LightlessConfigService? _configService;
    private readonly XivDataStorageService? _xivDataStorageService;
    private readonly XivDataAnalyzer? _modelAnalyzer;
    private readonly LightlessMediator? _lightlessMediator;
    private readonly TransientResourceManager? _transientResourceManager;

    private static readonly SemaphoreSlim _papParseLimiter = new(1, 1);
    private readonly TaskRegistry<string> _papIndicesInflight = new();
    private readonly ConcurrentDictionary<string, PapCompatibilityEntry> _papCompatibilityCache = new(StringComparer.Ordinal);
    private static readonly TimeSpan _papCompatibilityTtl = TimeSpan.FromMinutes(60);
    private const int _maxPapCompatibilityEntries = 1337;

    private readonly record struct PapCompatibilityEntry(bool IsCompatible, string Reason, DateTime CreatedUtc);

    public PairAnimationPolicy(
        ILogger logger,
        DalamudUtilService dalamudUtil,
        FileCacheManager fileCacheManager,
        LightlessConfigService configService,
        XivDataStorageService xivDataStorageService,
        XivDataAnalyzer modelAnalyzer,
        LightlessMediator lightlessMediator,
        TransientResourceManager transientResourceManager)
        : this(static (_, _, _, _) => Task.FromResult(0), static (_, _, _) => Task.CompletedTask)
    {
        _logger = logger;
        _dalamudUtil = dalamudUtil;
        _fileCacheManager = fileCacheManager;
        _configService = configService;
        _xivDataStorageService = xivDataStorageService;
        _modelAnalyzer = modelAnalyzer;
        _lightlessMediator = lightlessMediator;
        _transientResourceManager = transientResourceManager;
        _verifyOutgoingPlayerAnimationBones = VerifyOutgoingPlayerAnimationBonesCoreAsync;
    }

    private async Task VerifyOutgoingPlayerAnimationBonesCoreAsync(
        Dictionary<string, List<ushort>>? playerBoneIndices,
        PlayerCharacterDataFragment fragment,
        CancellationToken ct)
    {
        var logger = _logger ?? throw new InvalidOperationException("Outgoing animation policy not configured");
        var configService = _configService ?? throw new InvalidOperationException("Outgoing animation policy not configured");
        var lightlessMediator = _lightlessMediator ?? throw new InvalidOperationException("Outgoing animation policy not configured");
        var transientResourceManager = _transientResourceManager ?? throw new InvalidOperationException("Outgoing animation policy not configured");

        var mode = configService.Current.AnimationValidationMode;
        var allowBasedShift = configService.Current.AnimationAllowOneBasedShift;
        var allowNeighborIndex = configService.Current.AnimationAllowNeighborIndexTolerance;

        if (mode == AnimationValidationMode.Unsafe)
            return;

        if (playerBoneIndices == null || playerBoneIndices.Count == 0)
            return;

        var localBoneSets = new Dictionary<string, HashSet<ushort>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (rawLocalKey, indices) in playerBoneIndices)
        {
            if (indices is not { Count: > 0 })
                continue;

            var key = XivDataAnalyzer.CanonicalizeSkeletonKey(rawLocalKey);
            if (string.IsNullOrEmpty(key))
                continue;

            if (!localBoneSets.TryGetValue(key, out var set))
                localBoneSets[key] = set = [];

            foreach (var idx in indices)
                set.Add(idx);
        }

        if (localBoneSets.Count == 0)
            return;

        var localSkeletonSignature = BuildLocalSkeletonSignature(localBoneSets);

        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug("SEND local buckets: {b}",
                string.Join(", ", localBoneSets.Keys.Order(StringComparer.Ordinal)));

            foreach (var kvp in localBoneSets.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                var min = kvp.Value.Count > 0 ? kvp.Value.Min() : 0;
                var max = kvp.Value.Count > 0 ? kvp.Value.Max() : 0;
                logger.LogDebug("Local bucket {bucket}: count={count} min={min} max={max}",
                    kvp.Key, kvp.Value.Count, min, max);
            }
        }

        var papGroups = fragment.FileReplacements
            .Where(f => !f.IsFileSwap
                        && !string.IsNullOrEmpty(f.Hash)
                        && f.GamePaths is { Count: > 0 }
                        && f.GamePaths.Any(p => p.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)))
            .GroupBy(f => f.Hash!, StringComparer.OrdinalIgnoreCase)
            .ToList();

        void RemovePapMappingsForHash(string papHash)
        {
            var removedGamePaths = fragment.FileReplacements
                .Where(fr => !fr.IsFileSwap
                             && string.Equals(fr.Hash, papHash, StringComparison.OrdinalIgnoreCase)
                             && fr.GamePaths.Any(p => p.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)))
                .SelectMany(fr => fr.GamePaths.Where(p => p.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            fragment.FileReplacements.RemoveWhere(fr =>
                !fr.IsFileSwap
                && string.Equals(fr.Hash, papHash, StringComparison.OrdinalIgnoreCase)
                && fr.GamePaths.Any(p => p.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)));

            foreach (var gp in removedGamePaths)
                transientResourceManager.RemoveTransientResource(ObjectKind.Player, gp);
        }

        int noValidationFailed = 0;

        foreach (var g in papGroups)
        {
            ct.ThrowIfCancellationRequested();

            var hash = g.Key;

            var resolvedPath = g.Select(f => f.ResolvedPath).Distinct(StringComparer.OrdinalIgnoreCase);
            var papPathSummary = string.Join(", ", resolvedPath);
            if (string.IsNullOrEmpty(papPathSummary))
                papPathSummary = "<unknown pap path>";

            var papIndices = await GetPapIndicesByHashAsync(hash, ct).ConfigureAwait(false);

            if (papIndices == null || papIndices.Count == 0)
            {
                noValidationFailed++;
                logger.LogWarning(
                    "Animation PAP could not be parsed for compatibility check; dropping mappings for {papPath}",
                    papPathSummary);
                RemovePapMappingsForHash(hash);
                continue;
            }

            if (logger.IsEnabled(LogLevel.Debug))
            {
                try
                {
                    var papBuckets = papIndices
                        .Where(kvp => kvp.Value is { Count: > 0 })
                        .Select(kvp => new
                        {
                            Raw = kvp.Key,
                            Key = XivDataAnalyzer.CanonicalizeSkeletonKey(kvp.Key),
                            Indices = kvp.Value
                        })
                        .Where(x => x.Indices is { Count: > 0 })
                        .GroupBy(x => string.IsNullOrEmpty(x.Key) ? x.Raw : x.Key!, StringComparer.OrdinalIgnoreCase)
                        .Select(grp =>
                        {
                            var all = grp.SelectMany(v => v.Indices).ToList();
                            var min = all.Count > 0 ? all.Min() : 0;
                            var max = all.Count > 0 ? all.Max() : 0;
                            var raws = string.Join(',', grp.Select(v => v.Raw).Distinct(StringComparer.OrdinalIgnoreCase));
                            return $"{grp.Key}(min={min},max={max},raw=[{raws}])";
                        })
                        .ToList();

                    logger.LogDebug("SEND pap buckets for hash={hash}: {b}",
                        hash,
                        string.Join(" | ", papBuckets));
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Error logging PAP bucket details for hash={hash}", hash);
                }
            }

            var compatibilityKey = BuildPapCompatibilityCacheKey(
                hash,
                localSkeletonSignature,
                mode,
                allowBasedShift,
                allowNeighborIndex);

            bool isCompatible;
            string reason;
            if (TryGetPapCompatibilityResult(compatibilityKey, out var cachedResult))
            {
                isCompatible = cachedResult.IsCompatible;
                reason = cachedResult.Reason;
            }
            else
            {
                try
                {
                    isCompatible = XivDataAnalyzer.IsPapCompatible(localBoneSets, papIndices, mode, allowBasedShift, allowNeighborIndex, out reason);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Error checking PAP compatibility for hash={hash}, path={path}. Treating as incompatible.", hash, papPathSummary);
                    reason = $"Exception during compatibility check: {ex.Message}";
                    isCompatible = false;
                }

                StorePapCompatibilityResult(compatibilityKey, isCompatible, reason);
            }

            if (isCompatible)
                continue;

            noValidationFailed++;

            logger.LogWarning(
                "Animation PAP is not compatible with local skeletons; dropping mappings for {papPath}. Reason: {reason}",
                papPathSummary,
                reason);
            RemovePapMappingsForHash(hash);
        }

        if (noValidationFailed > 0)
        {
            lightlessMediator.Publish(new NotificationMessage(
                "Invalid Skeleton Setup",
                $"Your client is attempting to send {noValidationFailed} animation files that failed parsing or don't match your current skeleton validation mode ({mode}). " +
                "Please adjust your skeleton/mods or change the validation mode if this is unexpected. " +
                "Those animation files have been removed from your sent (player) data. (Check /xllog for details).",
                NotificationType.Warning,
                TimeSpan.FromSeconds(10)));
        }
    }

    private async Task<Dictionary<string, List<ushort>>?> GetPapIndicesByHashAsync(string hash, CancellationToken ct)
    {
        var xivDataStorageService = _xivDataStorageService ?? throw new InvalidOperationException("Outgoing animation policy not configured");

        if (string.IsNullOrWhiteSpace(hash))
            return null;

        var normalizedHash = hash.ToUpperInvariant();
        if (xivDataStorageService.Current.BonesDictionary.TryGetValue(normalizedHash, out var cached)
            && cached is { Count: > 0 })
        {
            return cached;
        }

        var parseTask = _papIndicesInflight.GetOrStart(normalizedHash, () => ParsePapIndicesByHashAsync(normalizedHash));
        return await parseTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, List<ushort>>?> ParsePapIndicesByHashAsync(string normalizedHash)
    {
        var logger = _logger ?? throw new InvalidOperationException("Outgoing animation policy not configured");
        var fileCacheManager = _fileCacheManager ?? throw new InvalidOperationException("Outgoing animation policy not configured");
        var modelAnalyzer = _modelAnalyzer ?? throw new InvalidOperationException("Outgoing animation policy not configured");
        var dalamudUtil = _dalamudUtil ?? throw new InvalidOperationException("Outgoing animation policy not configured");

        var cacheEntity = fileCacheManager.GetFileCacheByHash(normalizedHash);
        var papPath = cacheEntity?.ResolvedFilepath;
        if (string.IsNullOrEmpty(papPath) || !File.Exists(papPath))
            return null;

        var readSuccess = await Task.Run(() =>
        {
            var success = XivDataAnalyzer.TryReadHavokBytesFromPap(papPath, out var bytes, out var failureReason);
            return (success, bytes, failureReason);
        }).ConfigureAwait(false);
        if (!readSuccess.success || readSuccess.bytes is not { Length: > 8 })
        {
            var reason = string.IsNullOrWhiteSpace(readSuccess.failureReason)
                ? "unknown parse failure"
                : readSuccess.failureReason;
            logger.LogWarning("Could not parse outgoing PAP hash={hash}, path={path}: {reason}", normalizedHash, papPath, reason);
            return null;
        }

        await _papParseLimiter.WaitAsync().ConfigureAwait(false);
        try
        {
            return await dalamudUtil.RunOnFrameworkThread(
                () => modelAnalyzer.ParseHavokBytesOnFrameworkThread(readSuccess.bytes, normalizedHash, persistToConfig: false))
                .ConfigureAwait(false);
        }
        finally
        {
            _papParseLimiter.Release();
        }
    }

    private static string BuildLocalSkeletonSignature(Dictionary<string, HashSet<ushort>> localBoneSets)
    {
        var signatureBuilder = new StringBuilder(localBoneSets.Count * 64);
        foreach (var bucket in localBoneSets.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            signatureBuilder.Append(bucket.Key).Append(':');
            foreach (var index in bucket.Value.OrderBy(v => v))
            {
                signatureBuilder.Append(index).Append(',');
            }

            signatureBuilder.Append('|');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signatureBuilder.ToString())));
    }

    private static string BuildPapCompatibilityCacheKey(
        string papHash,
        string localSkeletonSignature,
        AnimationValidationMode mode,
        bool allowOneBasedShift,
        bool allowNeighborIndexTolerance)
    {
        return string.Concat(
            papHash.ToUpperInvariant(),
            "|",
            localSkeletonSignature,
            "|",
            (int)mode,
            "|",
            allowOneBasedShift ? "1" : "0",
            "|",
            allowNeighborIndexTolerance ? "1" : "0");
    }

    private bool TryGetPapCompatibilityResult(string cacheKey, out PapCompatibilityEntry cachedResult)
    {
        cachedResult = default;
        if (!_papCompatibilityCache.TryGetValue(cacheKey, out var entry))
            return false;

        if ((DateTime.UtcNow - entry.CreatedUtc) > _papCompatibilityTtl)
        {
            _papCompatibilityCache.TryRemove(cacheKey, out _);
            return false;
        }

        cachedResult = entry;
        return true;
    }

    private void StorePapCompatibilityResult(string cacheKey, bool isCompatible, string reason)
    {
        _papCompatibilityCache[cacheKey] = new PapCompatibilityEntry(isCompatible, reason, DateTime.UtcNow);
        PrunePapCompatibilityCacheIfNeeded();
    }

    private void PrunePapCompatibilityCacheIfNeeded()
    {
        if (_papCompatibilityCache.Count <= _maxPapCompatibilityEntries)
            return;

        var now = DateTime.UtcNow;
        foreach (var entry in _papCompatibilityCache)
        {
            if ((now - entry.Value.CreatedUtc) > _papCompatibilityTtl)
            {
                _papCompatibilityCache.TryRemove(entry.Key, out _);
            }
        }

        var overflow = _papCompatibilityCache.Count - _maxPapCompatibilityEntries;
        if (overflow <= 0)
            return;

        var keysToRemove = _papCompatibilityCache
            .OrderBy(kvp => kvp.Value.CreatedUtc)
            .Take(overflow)
            .Select(kvp => kvp.Key)
            .ToArray();
        foreach (var key in keysToRemove)
        {
            _papCompatibilityCache.TryRemove(key, out _);
        }
    }
}
