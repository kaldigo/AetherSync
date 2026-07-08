using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Factories;
using LightlessSync.Services;
using LightlessSync.Services.Animation;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Text;
using ApiCharacterData = LightlessSync.API.Data.CharacterData;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairAnimationPolicy
{
    private static readonly string _papRebuildRootDirectory = Path.Combine(Path.GetTempPath(), "lightlesssync", "pap-rebuild");
    private static readonly ConcurrentDictionary<string, AnimationInflightOperation<PapHavokRebuildResult>> _papRebuildSharedInflight = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, PapSharedRebuildCacheEntry> _papRebuildSharedCache = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim _papRepairSemaphore = new(1, 1);
    private readonly Func<string>? _getLogIdentifier;
    private readonly string _papRebuildPathScope = Guid.NewGuid().ToString("N");
    private readonly ConcurrentDictionary<string, byte> _blockedPapHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PapRebuildCacheEntry> _papRebuildCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PapRebuildUnchangedCacheEntry> _papRebuildUnchangedCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AnimationInflightOperation<PapRebuildWorkResult>> _papRebuildInflight = new(StringComparer.Ordinal);
    private IncomingPapRebuildSnapshot? _lastIncomingPapRebuildSnapshot;
    private AnimationValidationMode _lastAnimMode = (AnimationValidationMode)(-1);

    private static readonly TimeSpan _papRebuildCacheTtl = TimeSpan.FromHours(4);
    private static readonly TimeSpan _papRebuildSharedCacheTtl = TimeSpan.FromMinutes(10);
    private const int MaxPapRebuildSharedCacheEntries = 128;
    private readonly record struct PapRebuildObjectContext(
        string RebuildContextSignature,
        string IncomingSkeletonSignature,
        string TargetSkeletonSignature,
        List<AnimationSkeletonSourceFile> IncomingSklbFiles,
        List<string> FallbackVanillaSkeletonGamePaths);
    private readonly record struct PapGroupInfo(
        ObjectKind ObjectKind,
        string DecisionKey,
        string Hash,
        List<KeyValuePair<(string GamePath, string? Hash), string>> Entries,
        string? PapPath,
        PapRebuildObjectContext RebuildContext);
    private readonly record struct PapRebuildCacheEntry(string Path, DateTime CreatedUtc);
    private readonly record struct PapRebuildUnchangedCacheEntry(string Reason, DateTime CreatedUtc);
    private readonly record struct PapRepairFitCandidate(PapGroupInfo Group, string CacheKey, PapMetadataLoadResult LoadResult);
    private readonly record struct PapRebuildWorkResult(bool Success, string? RebuiltPapPath, string Reason, bool FreshlyRebuilt);
    private readonly record struct IncomingPapRebuildDecision(IncomingPapRebuildDecisionKind Kind, string? CacheKey);
    private readonly record struct IncomingPapRebuildSnapshot(string Fingerprint, Dictionary<string, IncomingPapRebuildDecision> Decisions);

    private sealed class PapSharedRebuildCacheEntry
    {
        public PapSharedRebuildCacheEntry(PapHavokRebuildResult result)
        {
            Result = result;
            CreatedUtc = DateTime.UtcNow;
            LastAccessUtc = CreatedUtc;
        }

        public PapHavokRebuildResult Result { get; }
        public DateTime CreatedUtc { get; }
        public DateTime LastAccessUtc { get; set; }
    }

    private enum IncomingPapRebuildDecisionKind
    {
        Unchanged,
        Rebuilt,
        Blocked,
    }

    public PairAnimationPolicy(
        ILogger logger,
        PapAnimationService papAnimationService,
        LightlessConfigService configService,
        Func<string> getLogIdentifier)
    {
        _logger               = logger;
        _papAnimationService  = papAnimationService;
        _configService        = configService;
        _getLogIdentifier     = getLogIdentifier;
        _papRebuildPathScope  = BuildPapRebuildPathScope(getLogIdentifier());
    }

    private bool IsBlockedPapHashInternal(string hash)
        => _blockedPapHashes.ContainsKey(hash);

    private string GetLogIdentifierSafe()
        => _getLogIdentifier?.Invoke() ?? "<unknown>";

    private void ClearIncomingPapRebuildCache(bool deleteRebuiltFiles)
    {
        if (deleteRebuiltFiles && _papRebuildCache.Count > 0)
        {
            foreach (var rebuiltPapPath in _papRebuildCache.Values
                         .Select(static entry => entry.Path)
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                TryDeletePapRebuildFile(rebuiltPapPath, _logger);
            }

            TryDeletePapRebuildDirectoriesIfEmpty();
        }

        _papRebuildCache.Clear();
        _papRebuildUnchangedCache.Clear();
        _blockedPapHashes.Clear();
        _lastIncomingPapRebuildSnapshot = null;
    }

    private void RefreshPapBlockCacheIfAnimSettingsChanged()
    {
        var configService = _configService ?? throw new InvalidOperationException("Incoming animation policy not configured");
        var logger = _logger ?? throw new InvalidOperationException("Incoming animation policy not configured");

        var cfg = configService.Current;

        if (cfg.AnimationValidationModeV2 != _lastAnimMode)
        {
            _lastAnimMode = cfg.AnimationValidationModeV2;

            ClearIncomingPapRebuildCache(deleteRebuiltFiles: true);

            logger.LogDebug(
                "{handler}: Cleared incoming animation caches due to setting change (mode={mode})",
                GetLogIdentifierSafe(),
                _lastAnimMode);
        }
    }

    private int RemovePapGroupFromApply(
        IEnumerable<KeyValuePair<(string GamePath, string? Hash), string>> group,
        Dictionary<(string GamePath, string? Hash), string> animationMappings,
        PairModApplyState modApplyState)
        => RemoveMappingsFromApply(group, animationMappings, modApplyState);

    private static int RemoveMappingsFromApply(
        IEnumerable<KeyValuePair<(string GamePath, string? Hash), string>> mappings,
        Dictionary<(string GamePath, string? Hash), string> animationMappings,
        PairModApplyState modApplyState)
    {
        var keysToRemove = mappings.Select(static entry => entry.Key).ToList();
        if (keysToRemove.Count == 0)
            return 0;

        foreach (var key in keysToRemove)
            animationMappings.Remove(key);

        RemovePathsFromModState(modApplyState, keysToRemove.Select(static key => key.GamePath));
        return keysToRemove.Count;
    }

    private static void RemovePathsFromModState(PairModApplyState modApplyState, IEnumerable<string> gamePaths)
    {
        var removedPaths = new HashSet<string>(gamePaths.Where(static path => !string.IsNullOrWhiteSpace(path)), StringComparer.OrdinalIgnoreCase);
        if (removedPaths.Count == 0)
            return;

        foreach (var list in modApplyState.FileReplacements.Values)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var replacement = list[i];
                if (replacement.GamePaths.Length == 0)
                    continue;

                var filteredPaths = replacement.GamePaths
                    .Where(path => !removedPaths.Contains(path))
                    .ToArray();

                if (filteredPaths.Length == replacement.GamePaths.Length)
                    continue;

                if (filteredPaths.Length == 0 && string.IsNullOrEmpty(replacement.FileSwapPath))
                {
                    list.RemoveAt(i);
                    continue;
                }

                replacement.GamePaths = filteredPaths;
            }
        }
    }

    private static string BuildPapGroupDecisionKey(ObjectKind objectKind, string hash, string? targetSkeletonKind)
        => AnimationCacheUtility.NormalizeCacheKey(string.IsNullOrWhiteSpace(targetSkeletonKind)
            ? $"{objectKind}:{hash}"
            : $"{objectKind}:{hash}:{targetSkeletonKind}");

    private static bool IsBaseBodySklb(string gamePath)
    {
        var s = gamePath.Replace('\\', '/');
        return s.Contains("/base/b", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetPapAnimationTargetSkeletonKind(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return null;

        var normalized = gamePath.Replace('\\', '/').Trim().TrimStart('/');
        var animationIndex = normalized.IndexOf("/animation/", StringComparison.OrdinalIgnoreCase);
        if (animationIndex < 0)
            return null;

        var animationSegment = normalized[(animationIndex + "/animation/".Length)..];
        if (animationSegment.Length < 5)
            return null;

        if (!char.IsDigit(animationSegment[1])
            || !char.IsDigit(animationSegment[2])
            || !char.IsDigit(animationSegment[3])
            || !char.IsDigit(animationSegment[4]))
        {
            return null;
        }

        return char.ToLowerInvariant(animationSegment[0]) switch
        {
            'a' => "base",
            'f' => "face",
            _ => null,
        };
    }

    private static List<AnimationSkeletonSourceFile> FilterSkeletonSourcesByKind(
        IReadOnlyCollection<AnimationSkeletonSourceFile> sources,
        string targetSkeletonKind)
    {
        if (sources.Count == 0)
            return [];

        return targetSkeletonKind switch
        {
            "base" => sources
                .Where(static source => AnimationTargetUtility.IsBaseSkeletonGamePath(source.GamePath))
                .ToList(),
            "face" => sources
                .Where(static source => AnimationTargetUtility.IsFaceSkeletonGamePath(source.GamePath))
                .ToList(),
            _ => sources.ToList(),
        };
    }

    private static List<string> FilterFallbackSkeletonGamePathsByKind(
        IReadOnlyCollection<string> gamePaths,
        string targetSkeletonKind)
    {
        if (gamePaths.Count == 0)
            return [];

        return targetSkeletonKind switch
        {
            "base" => gamePaths
                .Where(AnimationTargetUtility.IsBaseSkeletonGamePath)
                .ToList(),
            "face" => gamePaths
                .Where(AnimationTargetUtility.IsFaceSkeletonGamePath)
                .ToList(),
            _ => gamePaths.ToList(),
        };
    }

    private static PapRebuildObjectContext BuildPapGroupRebuildContext(
        ObjectKind objectKind,
        PapRebuildObjectContext objectContext,
        IReadOnlyCollection<KeyValuePair<(string GamePath, string? Hash), string>> entries,
        string? papPath,
        string? targetSkeletonKind)
    {
        var entryTargetSkeletonKinds = entries
            .Select(static entry => GetPapAnimationTargetSkeletonKind(entry.Key.GamePath))
            .Where(static kind => !string.IsNullOrWhiteSpace(kind))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (string.IsNullOrWhiteSpace(targetSkeletonKind) && entryTargetSkeletonKinds.Count == 1)
            targetSkeletonKind = entryTargetSkeletonKinds[0];

        targetSkeletonKind ??= GetPapAnimationTargetSkeletonKind(papPath);
        if (string.IsNullOrWhiteSpace(targetSkeletonKind))
            return objectContext;

        var filteredIncomingSklbFiles = FilterSkeletonSourcesByKind(objectContext.IncomingSklbFiles, targetSkeletonKind);
        var filteredFallbackVanillaSkeletonGamePaths = FilterFallbackSkeletonGamePathsByKind(
            objectContext.FallbackVanillaSkeletonGamePaths,
            targetSkeletonKind);

        if (filteredIncomingSklbFiles.Count == 0 && filteredFallbackVanillaSkeletonGamePaths.Count == 0)
            return objectContext;

        var incomingSkeletonSignature = BuildIncomingSkeletonSignature(filteredIncomingSklbFiles);
        var targetSkeletonSignature = BuildTargetSkeletonSignature(
            incomingSkeletonSignature,
            filteredFallbackVanillaSkeletonGamePaths);
        var rebuildContextSignature = BuildIncomingPapRebuildContextSignature(
            objectKind,
            incomingSkeletonSignature,
            targetSkeletonSignature);

        return new PapRebuildObjectContext(
            rebuildContextSignature,
            incomingSkeletonSignature,
            targetSkeletonSignature,
            filteredIncomingSklbFiles,
            filteredFallbackVanillaSkeletonGamePaths);
    }

    private static string? ResolvePrimaryTargetFamilyCode(
        ApiCharacterData desiredData,
        PairModApplyState modApplyState,
        ObjectKind objectKind)
    {
        if (desiredData.GlamourerData.TryGetValue(objectKind, out var glamourerString)
            && AnimationTargetUtility.TryGetPrimaryFamilyCode(glamourerString, out var primaryFamilyCode))
        {
            return primaryFamilyCode;
        }

        if (!modApplyState.FileReplacements.TryGetValue(objectKind, out var replacements))
            return null;

        var familyCodes = AnimationTargetUtility.CollectFamilyCodes(replacements.SelectMany(static replacement => replacement.GamePaths))
            .ToList();
        return familyCodes.Count == 1 ? familyCodes[0] : null;
    }

    private static string? ResolvePrimaryTargetFaceSkeletonGamePath(
        ApiCharacterData desiredData,
        string? primaryFamilyCode,
        ObjectKind objectKind)
    {
        if (string.IsNullOrWhiteSpace(primaryFamilyCode)
            || !primaryFamilyCode.StartsWith("c", StringComparison.OrdinalIgnoreCase)
            || !desiredData.GlamourerData.TryGetValue(objectKind, out var glamourerString)
            || !AnimationTargetUtility.TryGetPrimaryFaceSkeletonGamePath(glamourerString, primaryFamilyCode, out var primaryFaceGamePath))
        {
            return null;
        }

        return primaryFaceGamePath;
    }

    private static List<AnimationSkeletonSourceFile> PreferPrimaryTargetSkeletonSources(
        IReadOnlyCollection<AnimationSkeletonSourceFile> sources,
        string? primaryFamilyCode,
        string? primaryFaceGamePath)
    {
        if (sources.Count == 0)
            return [];

        var orderedSources = sources
            .OrderBy(static source => source.GamePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static source => source.Hash, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!string.IsNullOrWhiteSpace(primaryFamilyCode))
        {
            var primaryFamilySources = orderedSources
                .Where(source => AnimationTargetUtility.PathContainsFamilyCode(source.GamePath, primaryFamilyCode))
                .ToList();

            if (primaryFamilySources.Count > 0)
                orderedSources = primaryFamilySources;
            else
                return [];
        }

        List<AnimationSkeletonSourceFile> preferredSources = [];
        preferredSources.AddRange(orderedSources.Where(static source => AnimationTargetUtility.IsBaseSkeletonGamePath(source.GamePath)));

        var faceSources = orderedSources
            .Where(static source => AnimationTargetUtility.IsFaceSkeletonGamePath(source.GamePath))
            .ToList();
        if (faceSources.Count > 0)
        {
            List<AnimationSkeletonSourceFile> selectedFaceSources = [];
            if (!string.IsNullOrWhiteSpace(primaryFaceGamePath))
            {
                var normalizedPrimaryFaceGamePath = AnimationSkeletonUtility.NormalizeSkeletonName(primaryFaceGamePath);
                selectedFaceSources = faceSources
                    .Where(source => string.Equals(
                        AnimationSkeletonUtility.NormalizeSkeletonName(source.GamePath),
                        normalizedPrimaryFaceGamePath,
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            if (selectedFaceSources.Count == 0)
                selectedFaceSources = faceSources.Count == 1 ? [faceSources[0]] : faceSources;

            preferredSources.AddRange(selectedFaceSources);
        }

        if (preferredSources.Count == 0)
            return orderedSources;

        List<AnimationSkeletonSourceFile> dedupedSources = [];
        HashSet<string> seenGamePaths = new(StringComparer.OrdinalIgnoreCase);
        foreach (var source in preferredSources)
        {
            if (seenGamePaths.Add(source.GamePath))
                dedupedSources.Add(source);
        }

        return dedupedSources;
    }

    private static List<AnimationSkeletonSourceFile> CollectSklbSources(
        ApiCharacterData desiredData,
        PairModApplyState modApplyState,
        Dictionary<(string GamePath, string? Hash), string> animationMappings,
        ObjectKind objectKind)
    {
        if (!modApplyState.FileReplacements.TryGetValue(objectKind, out var replacements))
            return [];

        Dictionary<string, AnimationSkeletonSourceFile> result = new(StringComparer.OrdinalIgnoreCase);
        var primaryFamilyCode = ResolvePrimaryTargetFamilyCode(desiredData, modApplyState, objectKind);
        var primaryFaceGamePath = ResolvePrimaryTargetFaceSkeletonGamePath(desiredData, primaryFamilyCode, objectKind);
        foreach (var replacement in replacements)
        {
            if (string.IsNullOrWhiteSpace(replacement.Hash))
                continue;

            foreach (var gamePath in replacement.GamePaths)
            {
                if (!AssetPathClassifier.IsSklbPath(gamePath))
                {
                    continue;
                }

                if (!animationMappings.TryGetValue((gamePath, replacement.Hash), out var resolvedPath)
                    || string.IsNullOrWhiteSpace(resolvedPath)
                    || !File.Exists(resolvedPath))
                {
                    continue;
                }

                result.TryAdd(gamePath, new AnimationSkeletonSourceFile(gamePath, resolvedPath, replacement.Hash));
            }
        }

        return PreferPrimaryTargetSkeletonSources(result.Values.ToList(), primaryFamilyCode, primaryFaceGamePath);
    }

    private static List<string> CollectFallbackVanillaSkeletonGamePaths(
        ApiCharacterData desiredData,
        PairModApplyState modApplyState,
        ObjectKind objectKind)
    {
        List<string> result = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void AddGamePath(string? gamePath)
        {
            if (!string.IsNullOrWhiteSpace(gamePath) && seen.Add(gamePath))
                result.Add(gamePath);
        }

        void AddFamilyCode(string familyCode)
            => AddGamePath(AnimationTargetUtility.BuildVanillaSkeletonGamePath(familyCode));

        var primaryFamilyCode = ResolvePrimaryTargetFamilyCode(desiredData, modApplyState, objectKind);
        if (!string.IsNullOrWhiteSpace(primaryFamilyCode))
        {
            AddFamilyCode(primaryFamilyCode);
            AddGamePath(ResolvePrimaryTargetFaceSkeletonGamePath(desiredData, primaryFamilyCode, objectKind));
            return result;
        }

        if (!modApplyState.FileReplacements.TryGetValue(objectKind, out var replacements))
            return result;

        var fallbackFamilyCodes = AnimationTargetUtility.CollectFamilyCodes(replacements.SelectMany(static replacement => replacement.GamePaths))
            .ToList();
        if (fallbackFamilyCodes.Count == 1)
            AddFamilyCode(fallbackFamilyCodes[0]);

        return result;
    }

    private static string BuildTargetSkeletonSignature(
        string incomingSkeletonSignature,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths)
    {
        StringBuilder builder = new((fallbackVanillaSkeletonGamePaths.Count + 1) * 64);
        builder.Append(incomingSkeletonSignature).Append('|');

        foreach (var gamePath in fallbackVanillaSkeletonGamePaths
                     .Select(static path => path.Replace('\\', '/').Trim().TrimStart('/'))
                     .Where(static path => !string.IsNullOrWhiteSpace(path))
                     .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
        {
            builder.Append(AnimationCacheUtility.NormalizeCacheKey(gamePath)).Append('|');
        }

        return AnimationCacheUtility.HashSignature(builder);
    }

    private static Dictionary<ObjectKind, PapRebuildObjectContext> BuildPapRebuildObjectContexts(
        ApiCharacterData desiredData,
        PairModApplyState modApplyState,
        Dictionary<(string GamePath, string? Hash), string> animationMappings)
    {
        Dictionary<ObjectKind, PapRebuildObjectContext> result = [];

        foreach (var objectKind in modApplyState.FileReplacements.Keys)
        {
            var incomingSklbFiles = CollectSklbSources(desiredData, modApplyState, animationMappings, objectKind);
            var incomingSkeletonSignature = BuildIncomingSkeletonSignature(incomingSklbFiles);
            var fallbackVanillaSkeletonGamePaths = CollectFallbackVanillaSkeletonGamePaths(desiredData, modApplyState, objectKind);
            var targetSkeletonSignature = BuildTargetSkeletonSignature(
                incomingSkeletonSignature,
                fallbackVanillaSkeletonGamePaths);
            var rebuildContextSignature = BuildIncomingPapRebuildContextSignature(
                objectKind,
                incomingSkeletonSignature,
                targetSkeletonSignature);

            result[objectKind] = new PapRebuildObjectContext(
                rebuildContextSignature,
                incomingSkeletonSignature,
                targetSkeletonSignature,
                incomingSklbFiles,
                fallbackVanillaSkeletonGamePaths);
        }

        return result;
    }

    private static void ReplacePapGroupPath(
        IEnumerable<KeyValuePair<(string GamePath, string? Hash), string>> group,
        Dictionary<(string GamePath, string? Hash), string> animationMappings,
        string rebuiltPapPath)
    {
        foreach (var entry in group)
            animationMappings[entry.Key] = rebuiltPapPath;
    }

    private static List<string> GetPapGroupGamePaths(PapGroupInfo group)
    {
        List<string> paths = new(group.Entries.Count);
        foreach (var entry in group.Entries)
            paths.Add(entry.Key.GamePath);

        return paths;
    }

    private bool TryGetCachedPapRebuildPath(string cacheKey, out string rebuiltPapPath)
    {
        rebuiltPapPath = string.Empty;

        if (!_papRebuildCache.TryGetValue(cacheKey, out var cached))
            return false;

        if ((DateTime.UtcNow - cached.CreatedUtc) > _papRebuildCacheTtl || !File.Exists(cached.Path))
        {
            RemovePapRebuildCacheEntry(cacheKey, cached.Path);
            return false;
        }

        rebuiltPapPath = cached.Path;
        return true;
    }

    private void StorePapRebuildPath(string cacheKey, string rebuiltPapPath)
        => _papRebuildCache[cacheKey] = new PapRebuildCacheEntry(rebuiltPapPath, DateTime.UtcNow);

    private static async Task<(byte[]? Bytes, PapFileLayout? Layout, string? FailureReason)> ReadPapHavokBytesForRebuildAsync(
        string? papPath,
        CancellationToken cancellationToken)
    {
        try
        {
            using (OperationTimingProfile.MeasureCurrent("penumbra.pap_rebuild_hkx_read"))
            {
                return await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var success = PapAnimationService.TryReadHavokBytesFromPap(papPath ?? string.Empty, out var bytes, out var layout, out var failureReason);
                    if (!success || bytes is not { Length: > 64 })
                    {
                        return (
                            Bytes: (byte[]?)null,
                            Layout: (PapFileLayout?)null,
                            FailureReason: string.IsNullOrWhiteSpace(failureReason) ? "HKX extract returned empty payload" : failureReason);
                    }

                    return (Bytes: bytes, Layout: layout, FailureReason: (string?)null);
                }, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, null, $"HKX extract threw: {ex.GetType().Name}");
        }
    }

    private static async Task<(PapFileLayout? Layout, string? FailureReason)> ReadPapLayoutForRebuildAsync(
        string? papPath,
        string unavailableReason,
        CancellationToken cancellationToken)
    {
        try
        {
            using (OperationTimingProfile.MeasureCurrent("penumbra.pap_rebuild_layout_read"))
            {
                return await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var success = PapAnimationService.TryReadPapLayout(papPath ?? string.Empty, out var layout, out var failureReason);
                    if (!success || layout is null)
                    {
                        return (
                            Layout: (PapFileLayout?)null,
                            FailureReason: string.IsNullOrWhiteSpace(failureReason) ? unavailableReason : failureReason);
                    }

                    return (Layout: layout, FailureReason: (string?)null);
                }, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, $"PAP layout read threw: {ex.GetType().Name}");
        }
    }

    private bool TryGetCachedPapUnchangedDecision(string cacheKey, out string reason)
    {
        reason = string.Empty;

        if (!_papRebuildUnchangedCache.TryGetValue(cacheKey, out var cached))
            return false;

        if ((DateTime.UtcNow - cached.CreatedUtc) > _papRebuildCacheTtl)
        {
            _papRebuildUnchangedCache.TryRemove(cacheKey, out _);
            return false;
        }

        reason = cached.Reason;
        return true;
    }

    private void StorePapUnchangedDecision(string cacheKey, string reason)
        => _papRebuildUnchangedCache[cacheKey] = new PapRebuildUnchangedCacheEntry(reason, DateTime.UtcNow);

    private static bool TryGetCachedSharedPapRebuildResult(string cacheKey, out PapHavokRebuildResult rebuildResult)
    {
        rebuildResult = null!;

        if (!_papRebuildSharedCache.TryGetValue(cacheKey, out var cached))
            return false;

        if ((DateTime.UtcNow - cached.CreatedUtc) > _papRebuildSharedCacheTtl)
        {
            _papRebuildSharedCache.TryRemove(cacheKey, out _);
            return false;
        }

        cached.LastAccessUtc = DateTime.UtcNow;
        rebuildResult = cached.Result;
        return true;
    }

    private static void StoreSharedPapRebuildResult(string cacheKey, PapHavokRebuildResult rebuildResult)
    {
        _papRebuildSharedCache[cacheKey] = new PapSharedRebuildCacheEntry(rebuildResult);
        TrimSharedPapRebuildCache();
    }

    private static void TrimSharedPapRebuildCache()
    {
        if (_papRebuildSharedCache.Count <= MaxPapRebuildSharedCacheEntries)
            return;

        var keysToRemove = _papRebuildSharedCache
            .OrderBy(static pair => pair.Value.LastAccessUtc)
            .Take(Math.Max(0, _papRebuildSharedCache.Count - MaxPapRebuildSharedCacheEntries))
            .Select(static pair => pair.Key)
            .ToList();

        foreach (var key in keysToRemove)
            _papRebuildSharedCache.TryRemove(key, out _);
    }

    private static string BuildPapRebuildPathScope(string? logIdentifier)
    {
        if (string.IsNullOrWhiteSpace(logIdentifier)
            || string.Equals(logIdentifier, "<unknown>", StringComparison.OrdinalIgnoreCase))
        {
            return Guid.NewGuid().ToString("N");
        }

        return AnimationCacheUtility.HashSignature(logIdentifier);
    }

    private static string BuildPapRebuildCacheKey(
        string papHash,
        string rebuildContextSignature,
        bool stripUnsupportedInterleavedTracks)
    {
        var builder = new StringBuilder(rebuildContextSignature.Length + papHash.Length + 8);
        builder.Append(AnimationCacheUtility.NormalizeCacheKey(papHash)).Append('|').Append(rebuildContextSignature).Append('|');
        builder.Append(stripUnsupportedInterleavedTracks ? "STRIP1" : "STRIP0").Append('|');

        return AnimationCacheUtility.HashSignature(builder);
    }

    private string GetPapRebuildDirectory()
        => Path.Combine(_papRebuildRootDirectory, _papRebuildPathScope);

    private string GetPapRebuildPath(string cacheKey)
    {
        var rebuildDirectory = GetPapRebuildDirectory();
        Directory.CreateDirectory(rebuildDirectory);
        return Path.Combine(rebuildDirectory, cacheKey + ".pap");
    }

    private void RemovePapRebuildCacheEntry(string cacheKey, string? rebuiltPapPath)
    {
        _papRebuildCache.TryRemove(cacheKey, out _);
        TryDeletePapRebuildFile(rebuiltPapPath, _logger);
        TryDeletePapRebuildDirectoriesIfEmpty();
    }

    private void TryDeletePapRebuildDirectoriesIfEmpty()
    {
        TryDeletePapRebuildDirectoryIfEmpty(GetPapRebuildDirectory(), _logger);
        TryDeletePapRebuildDirectoryIfEmpty(_papRebuildRootDirectory, _logger);
    }

    private static void TryDeletePapRebuildFile(string? path, ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Failed deleting rebuilt PAP temp file {path}", path);
        }
    }

    private static void TryDeletePapRebuildDirectory(string? path, bool recursive, ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return;

        try
        {
            Directory.Delete(path, recursive);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Failed deleting rebuilt PAP temp directory {path}", path);
        }
    }

    private static void TryDeletePapRebuildDirectoryIfEmpty(string? path, ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return;

        try
        {
            if (Directory.EnumerateFileSystemEntries(path).Any())
                return;

            Directory.Delete(path);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Failed deleting empty rebuilt PAP temp directory {path}", path);
        }
    }

    private void DisposeIncomingPapRebuildCache()
    {
        ClearIncomingPapRebuildCache(deleteRebuiltFiles: false);

        TryDeletePapRebuildDirectory(GetPapRebuildDirectory(), recursive: true, _logger);
        TryDeletePapRebuildDirectoriesIfEmpty();
    }

    private static void CleanupPapRebuildTempFiles(ILogger? logger, bool staleOnly)
    {
        if (!Directory.Exists(_papRebuildRootDirectory))
            return;

        var cutoffUtc = DateTime.UtcNow - _papRebuildCacheTtl;
        var deletedFiles = 0;
        var deletedDirectories = 0;

        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(_papRebuildRootDirectory, "*.pap", SearchOption.AllDirectories).ToList();
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Failed enumerating rebuilt PAP temp files under {path}", _papRebuildRootDirectory);
            return;
        }

        foreach (var file in files)
        {
            try
            {
                var info = new FileInfo(file);
                if (staleOnly && info.LastWriteTimeUtc > cutoffUtc)
                    continue;

                info.Delete();
                deletedFiles++;
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "Failed deleting stale rebuilt PAP temp file {path}", file);
            }
        }

        List<string> directories;
        try
        {
            directories = Directory.EnumerateDirectories(_papRebuildRootDirectory, "*", SearchOption.AllDirectories)
                .OrderByDescending(static path => path.Length)
                .ToList();
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Failed enumerating rebuilt PAP temp directories under {path}", _papRebuildRootDirectory);
            directories = [];
        }

        foreach (var directory in directories)
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(directory).Any())
                    continue;

                Directory.Delete(directory);
                deletedDirectories++;
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "Failed deleting stale rebuilt PAP temp directory {path}", directory);
            }
        }

        try
        {
            if (!Directory.EnumerateFileSystemEntries(_papRebuildRootDirectory).Any())
            {
                Directory.Delete(_papRebuildRootDirectory);
                deletedDirectories++;
            }
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Failed deleting rebuilt PAP temp root directory {path}", _papRebuildRootDirectory);
        }

        if (deletedFiles > 0 || deletedDirectories > 0)
        {
            logger?.LogDebug(
                staleOnly
                    ? "Cleaned stale rebuilt PAP temp files (files={files}, directories={directories})"
                    : "Cleaned rebuilt PAP temp files on shutdown (files={files}, directories={directories})",
                deletedFiles,
                deletedDirectories);
        }
    }

    internal static void CleanupStalePapRebuildTempFiles(ILogger? logger)
        => CleanupPapRebuildTempFiles(logger, staleOnly: true);

    internal static void CleanupAllPapRebuildTempFiles(ILogger? logger)
        => CleanupPapRebuildTempFiles(logger, staleOnly: false);

    private static string BuildIncomingSkeletonSignature(
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles)
        => AnimationCacheUtility.BuildIncomingSkeletonSourceSignature(incomingSklbFiles, string.Empty);

    private static string BuildIncomingPapRebuildContextSignature(
        ObjectKind objectKind,
        string incomingSkeletonSignature,
        string targetSkeletonSignature)
    {
        var builder = new StringBuilder(96);
        builder.Append(objectKind).Append('|');
        builder.Append(incomingSkeletonSignature).Append('|');
        builder.Append(targetSkeletonSignature).Append('|');

        return AnimationCacheUtility.HashSignature(builder);
    }

    private static string BuildIncomingPapRebuildFingerprint(
        IReadOnlyCollection<PapGroupInfo> papGroups,
        bool stripUnsupportedInterleavedTracks)
    {
        var builder = new StringBuilder((papGroups.Count + 2) * 96);
        builder.Append("REBUILD2|");
        builder.Append(stripUnsupportedInterleavedTracks ? "STRIP1|" : "STRIP0|");

        foreach (var group in papGroups.OrderBy(static group => group.DecisionKey, StringComparer.OrdinalIgnoreCase))
        {
            builder.Append(group.DecisionKey).Append('|');
            builder.Append(group.RebuildContext.RebuildContextSignature).Append('|');
        }

        return AnimationCacheUtility.HashSignature(builder);
    }

    private static List<PapGroupInfo> CollectPapGroups(
        PairModApplyState modApplyState,
        Dictionary<(string GamePath, string? Hash), string> animationMappings,
        IReadOnlyDictionary<ObjectKind, PapRebuildObjectContext> objectContexts)
    {
        Dictionary<(ObjectKind ObjectKind, string Hash, string TargetSkeletonKind), List<KeyValuePair<(string GamePath, string? Hash), string>>> groupedEntries = [];

        foreach (var (objectKind, replacements) in modApplyState.FileReplacements)
        {
            foreach (var replacement in replacements)
            {
                if (string.IsNullOrWhiteSpace(replacement.Hash))
                    continue;

                foreach (var gamePath in replacement.GamePaths)
                {
                    if (!AssetPathClassifier.IsPapPath(gamePath))
                    {
                        continue;
                    }

                    if (!animationMappings.TryGetValue((gamePath, replacement.Hash), out var resolvedPath))
                        continue;

                    var groupTargetSkeletonKind = GetPapAnimationTargetSkeletonKind(gamePath) ?? string.Empty;
                    var groupKey = (objectKind, replacement.Hash, groupTargetSkeletonKind);
                    if (!groupedEntries.TryGetValue(groupKey, out var entries))
                    {
                        entries = [];
                        groupedEntries[groupKey] = entries;
                    }

                    entries.Add(new KeyValuePair<(string GamePath, string? Hash), string>((gamePath, replacement.Hash), resolvedPath));
                }
            }
        }

        List<PapGroupInfo> result = [];
        foreach (var ((objectKind, hash, targetSkeletonKind), entries) in groupedEntries)
        {
            if (!objectContexts.TryGetValue(objectKind, out var objectContext))
                continue;

            var papPath = entries.Select(static entry => entry.Value)
                .FirstOrDefault(static path => !string.IsNullOrEmpty(path) && File.Exists(path));
            var rebuildContext = BuildPapGroupRebuildContext(
                objectKind,
                objectContext,
                entries,
                papPath,
                string.IsNullOrWhiteSpace(targetSkeletonKind) ? null : targetSkeletonKind);

            result.Add(new PapGroupInfo(
                objectKind,
                BuildPapGroupDecisionKey(objectKind, hash, targetSkeletonKind),
                hash,
                entries,
                papPath,
                rebuildContext));
        }

        return result;
    }

    private static string GetPapGroupGamePathForLog(PapGroupInfo group)
        => group.Entries
            .Select(static entry => entry.Key.GamePath)
            .FirstOrDefault(static path => !string.IsNullOrWhiteSpace(path))
            ?? string.Empty;

    private static string GetPapGroupTargetKindForLog(PapGroupInfo group)
        => GetPapAnimationTargetSkeletonKind(GetPapGroupGamePathForLog(group)) ?? "unknown";

    private void LogPapRebuildDecision(
        ILogger logger,
        LogLevel level,
        PapGroupInfo group,
        string outcome,
        string reason,
        string? rebuiltPapPath = null,
        string? papPathOverride = null)
    {
        var gamePath = GetPapGroupGamePathForLog(group);
        var papPathForLog = !string.IsNullOrWhiteSpace(papPathOverride) ? papPathOverride : group.PapPath;
        logger.Log(
            level,
            "{handler}: Incoming PAP rebuild {outcome} for hash {hash} (object={objectKind}, target={targetKind}, entries={entryCount}, gamePath={gamePath}, pap={pap}, rebuilt={rebuilt}): {reason}",
            GetLogIdentifierSafe(),
            outcome,
            group.Hash,
            group.ObjectKind,
            GetPapGroupTargetKindForLog(group),
            group.Entries.Count,
            string.IsNullOrWhiteSpace(gamePath) ? "<none>" : gamePath,
            string.IsNullOrWhiteSpace(papPathForLog) ? "<none>" : papPathForLog,
            string.IsNullOrWhiteSpace(rebuiltPapPath) ? "<none>" : rebuiltPapPath,
            reason);
    }

    private void LogBlockedPap(
        ILogger logger,
        PapGroupInfo group,
        string reason,
        string? papPathForLog = null,
        bool detailedRebuildLog = false)
    {
        if (!_blockedPapHashes.TryAdd(group.Hash, 0))
            return;

        if (detailedRebuildLog)
        {
            LogPapRebuildDecision(logger, LogLevel.Warning, group, "blocked", reason, papPathOverride: papPathForLog);
            return;
        }

        logger.LogWarning(
            "Blocked remote PAP (hash {hash}) for {handler}: {reason} (pap={pap})",
            group.Hash,
            GetLogIdentifierSafe(),
            reason,
            papPathForLog ?? "<none>");
    }

    private int BlockPapGroupFromApply(
        ILogger logger,
        PapGroupInfo group,
        Dictionary<(string GamePath, string? Hash), string> animationMappings,
        PairModApplyState modApplyState,
        string reason,
        string? papPathForLog = null,
        bool detailedRebuildLog = false)
    {
        var removedCount = RemovePapGroupFromApply(group.Entries, animationMappings, modApplyState);
        LogBlockedPap(logger, group, reason, papPathForLog, detailedRebuildLog);
        return removedCount;
    }

    private bool TryApplyIncomingPapRebuildSnapshot(
        string fingerprint,
        IReadOnlyList<PapGroupInfo> papGroups,
        Dictionary<(string GamePath, string? Hash), string> animationMappings,
        PairModApplyState modApplyState,
        out int removedCount,
        out int reusedRebuiltPapCount,
        out int blockedPapCount)
    {
        removedCount = 0;
        reusedRebuiltPapCount = 0;
        blockedPapCount = 0;

        var snapshot = _lastIncomingPapRebuildSnapshot;
        if (snapshot is null || !string.Equals(snapshot.Value.Fingerprint, fingerprint, StringComparison.Ordinal))
            return false;

        if (snapshot.Value.Decisions.Count != papGroups.Count)
        {
            _lastIncomingPapRebuildSnapshot = null;
            return false;
        }

        List<PapGroupInfo> blockedGroups = [];
        List<(PapGroupInfo Group, string RebuiltPapPath)> rebuiltGroups = [];

        foreach (var group in papGroups)
        {
            if (!snapshot.Value.Decisions.TryGetValue(group.DecisionKey, out var decision))
            {
                _lastIncomingPapRebuildSnapshot = null;
                return false;
            }

            switch (decision.Kind)
            {
                case IncomingPapRebuildDecisionKind.Unchanged:
                    if (string.IsNullOrEmpty(group.PapPath))
                    {
                        _lastIncomingPapRebuildSnapshot = null;
                        return false;
                    }

                    break;
                case IncomingPapRebuildDecisionKind.Blocked:
                    blockedGroups.Add(group);
                    break;
                case IncomingPapRebuildDecisionKind.Rebuilt:
                    if (string.IsNullOrWhiteSpace(decision.CacheKey)
                        || !TryGetCachedPapRebuildPath(decision.CacheKey, out var rebuiltPapPath))
                    {
                        _lastIncomingPapRebuildSnapshot = null;
                        return false;
                    }

                    rebuiltGroups.Add((group, rebuiltPapPath));
                    break;
                default:
                    _lastIncomingPapRebuildSnapshot = null;
                    return false;
            }
        }

        foreach (var blockedGroup in blockedGroups)
            removedCount += RemovePapGroupFromApply(blockedGroup.Entries, animationMappings, modApplyState);

        foreach (var (group, rebuiltPapPath) in rebuiltGroups)
            ReplacePapGroupPath(group.Entries, animationMappings, rebuiltPapPath);

        reusedRebuiltPapCount = rebuiltGroups.Count;
        blockedPapCount = blockedGroups.Count;
        return true;
    }

    private void StoreIncomingPapRebuildSnapshot(
        string fingerprint,
        Dictionary<string, IncomingPapRebuildDecision> decisions)
    {
        _lastIncomingPapRebuildSnapshot = new IncomingPapRebuildSnapshot(
            fingerprint,
            new Dictionary<string, IncomingPapRebuildDecision>(decisions, StringComparer.OrdinalIgnoreCase));
    }

    private async Task<int> StripIncompatiblePapCoreAsync(
        ApiCharacterData desiredData,
        PairModApplyState modApplyState,
        Dictionary<(string GamePath, string? Hash), string> animationMappings,
        CancellationToken token)
    {
        var logger = _logger ?? throw new InvalidOperationException("Incoming animation policy not configured");
        var configService = _configService ?? throw new InvalidOperationException("Incoming animation policy not configured");
        var papAnimationService = _papAnimationService ?? throw new InvalidOperationException("Incoming animation policy not configured");

        RefreshPapBlockCacheIfAnimSettingsChanged();

        var snapshotBuilder = new AnimationValidationSnapshotBuilder();

        var config = configService.Current;
        var mode = config.AnimationValidationModeV2;

        if (mode == AnimationValidationMode.Off)
        {
            _lastSnapshotBuilder = snapshotBuilder;
            return 0;
        }

        var objectContexts = BuildPapRebuildObjectContexts(desiredData, modApplyState, animationMappings);
        var papGroups = CollectPapGroups(modApplyState, animationMappings, objectContexts);

        if (papGroups.Count == 0)
        {
            _lastSnapshotBuilder = snapshotBuilder;
            return 0;
        }

        // Parse incoming SKLB files early so the snapshot always has bone counts,
        // even on early-return paths in validate or repair mode.
        // The result is reused later in the standard validation path.
        Dictionary<string, List<ushort>>? earlyParsedBoneIndices;
        using (OperationTimingProfile.MeasureCurrent("penumbra.sklb_parse"))
        {
            earlyParsedBoneIndices = await TryBuildBoneIndicesFromIncomingSklbAsync(
                objectContexts, papAnimationService).ConfigureAwait(false);
        }
        if (earlyParsedBoneIndices != null)
        {
            foreach (var (bucket, indices) in earlyParsedBoneIndices)
            {
                snapshotBuilder.AddPairDataSkeleton(bucket, indices.Count);

                // Check if this bucket came from a base body SKLB
                foreach (var (_, ctx) in objectContexts)
                {
                    var matchingSklb = ctx.IncomingSklbFiles.FirstOrDefault(
                        f => string.Equals(PapValidationUtility.CanonicalizeSkeletonKey(f.GamePath), bucket, StringComparison.OrdinalIgnoreCase));
                    if (matchingSklb != null && IsBaseBodySklb(matchingSklb.GamePath))
                    {
                        snapshotBuilder.SetBodySkeleton(bucket, indices.Count);
                        break;
                    }
                }
            }
        }
        else
        {
            // No SKLB files in pair data
            foreach (var (_, ctx) in objectContexts)
            {
                foreach (var sklb in ctx.IncomingSklbFiles)
                {
                    var bucket = PapValidationUtility.CanonicalizeSkeletonKey(sklb.GamePath);
                    if (!string.IsNullOrEmpty(bucket))
                        snapshotBuilder.AddPairDataSkeleton(bucket, -1);
                }
            }
        }

        if (mode == AnimationValidationMode.Repair)
        {
            var removedCount = 0;
            var freshlyRebuiltPapCount = 0;
            var reusedRebuiltPapCount = 0;
            var unchangedPapCount = 0;
            var blockedPapCount = 0;
            var incomingPapFingerprint = BuildIncomingPapRebuildFingerprint(
                papGroups,
                stripUnsupportedInterleavedTracks: true);

            if (TryApplyIncomingPapRebuildSnapshot(
                    incomingPapFingerprint,
                    papGroups,
                    animationMappings,
                    modApplyState,
                    out var snapshotRemovedCount,
                    out var snapshotReusedRebuiltPapCount,
                    out var snapshotBlockedPapCount))
            {
                var snapshotUnchangedPapCount = Math.Max(0, papGroups.Count - snapshotReusedRebuiltPapCount - snapshotBlockedPapCount);
                logger.LogDebug(
                    "{handler}: Reused previous incoming PAP rebuild decisions for {papCount} PAP group(s) (rebuilt={rebuilt}, unchanged={unchanged}, blocked={blocked}, removed={removed})",
                    GetLogIdentifierSafe(),
                    papGroups.Count,
                    snapshotReusedRebuiltPapCount,
                    snapshotUnchangedPapCount,
                    snapshotBlockedPapCount,
                    snapshotRemovedCount);

                _lastSnapshotBuilder = snapshotBuilder;
                return snapshotRemovedCount;
            }

            Dictionary<string, IncomingPapRebuildDecision> rebuildDecisions = new(StringComparer.OrdinalIgnoreCase);

            void BlockPapRepairGroup(PapGroupInfo group, string cacheKey, string reason)
            {
                rebuildDecisions[group.DecisionKey] = new IncomingPapRebuildDecision(IncomingPapRebuildDecisionKind.Blocked, cacheKey);
                removedCount += BlockPapGroupFromApply(
                    logger,
                    group,
                    animationMappings,
                    modApplyState,
                    reason,
                    group.PapPath,
                    detailedRebuildLog: true);
                snapshotBuilder.AddBlockedPap(group.Hash, GetPapGroupGamePaths(group), reason);
                blockedPapCount++;
            }

            void MarkPapUnchanged(PapGroupInfo group, string cacheKey, string reason, bool logDecision)
            {
                StorePapUnchangedDecision(cacheKey, reason);
                rebuildDecisions[group.DecisionKey] = new IncomingPapRebuildDecision(IncomingPapRebuildDecisionKind.Unchanged, cacheKey);
                unchangedPapCount++;

                if (logDecision)
                    LogPapRebuildDecision(logger, LogLevel.Debug, group, "left unchanged", reason);
            }

            async Task<(PapMetadataLoadResult? Result, string? FailureReason)> LoadPapMetadataForRebuildAsync(
                PapGroupInfo group,
                CancellationToken cancellationToken)
            {
                try
                {
                    using (OperationTimingProfile.MeasureCurrent("penumbra.pap_metadata"))
                    {
                        return (await papAnimationService
                                .GetOrParsePapMetadataForRebuildAsync(group.Hash, group.PapPath, cancellationToken)
                                .ConfigureAwait(false),
                            null);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return (null, $"PAP metadata parse threw: {ex.GetType().Name}");
                }
            }

            bool TryApplyCachedRebuiltPapGroup(PapGroupInfo group, string cacheKey)
            {
                if (!TryGetCachedPapRebuildPath(cacheKey, out var cachedPapPath))
                    return false;

                ReplacePapGroupPath(group.Entries, animationMappings, cachedPapPath);
                rebuildDecisions[group.DecisionKey] = new IncomingPapRebuildDecision(IncomingPapRebuildDecisionKind.Rebuilt, cacheKey);
                reusedRebuiltPapCount++;
                LogPapRebuildDecision(logger, LogLevel.Debug, group, "reused cached temp file", "Reused rebuilt PAP from cache", cachedPapPath);
                return true;
            }

            void ApplyRebuiltPapGroup(
                PapGroupInfo group,
                string cacheKey,
                string rebuiltPapPath,
                string reason,
                bool freshlyRebuilt)
            {
                ReplacePapGroupPath(group.Entries, animationMappings, rebuiltPapPath);
                rebuildDecisions[group.DecisionKey] = new IncomingPapRebuildDecision(IncomingPapRebuildDecisionKind.Rebuilt, cacheKey);
                if (freshlyRebuilt)
                {
                    freshlyRebuiltPapCount++;
                    LogPapRebuildDecision(logger, LogLevel.Information, group, "freshly rebuilt", reason, rebuiltPapPath);
                    return;
                }

                reusedRebuiltPapCount++;
                LogPapRebuildDecision(logger, LogLevel.Debug, group, "reused rebuild result", reason, rebuiltPapPath);
            }

            Task<PapHavokRebuildResult> GetOrStartSharedPapRebuildAsync(
                PapGroupInfo group,
                string cacheKey,
                byte[] papHavokBytes,
                PapMetadata papMetadata,
                int maxHavokBindingIndex,
                CancellationToken cancellationToken)
                => AnimationInflightUtility.GetOrStartAsync(
                    _papRebuildSharedInflight,
                    cacheKey,
                    async operationToken =>
                    {
                        if (TryGetCachedSharedPapRebuildResult(cacheKey, out var cachedSharedRebuild))
                            return cachedSharedRebuild;

                        var rebuildResult = await papAnimationService
                            .TryRebuildPapHavokForIncomingSkeletonAsync(
                                papHavokBytes,
                                papMetadata,
                                group.RebuildContext.IncomingSklbFiles,
                                group.RebuildContext.FallbackVanillaSkeletonGamePaths,
                                group.RebuildContext.TargetSkeletonSignature,
                                group.Hash,
                                allowInterleavedTrackStrip: true,
                                maxHavokBindingIndex,
                                operationToken)
                            .ConfigureAwait(false);

                        StoreSharedPapRebuildResult(cacheKey, rebuildResult);
                        return rebuildResult;
                    },
                    cancellationToken);

            static PapRebuildWorkResult RebuildFailed(string reason)
                => new(false, null, reason, false);

            static PapRebuildWorkResult PapLeftUnchanged(string reason)
                => new(true, null, reason, false);

            static PapRebuildWorkResult PapRebuilt(string path, string reason, bool freshlyRebuilt)
                => new(true, path, reason, freshlyRebuilt);

            Task<PapRebuildWorkResult> GetOrStartPapRebuildAsync(
                PapGroupInfo group,
                string cacheKey,
                PapMetadataLoadResult? knownLoadResult,
                CancellationToken cancellationToken)
                => AnimationInflightUtility.GetOrStartAsync(
                    _papRebuildInflight,
                    cacheKey,
                    async operationToken =>
                    {
                        if (TryGetCachedPapRebuildPath(cacheKey, out var cachedPapPath))
                            return PapRebuilt(cachedPapPath, "Reused rebuilt PAP from cache", false);

                        PapHavokRebuildResult rebuildResult;
                        PapFileLayout? papFileLayout = knownLoadResult?.Layout;
                        var freshlyRebuilt = false;
                        if (TryGetCachedSharedPapRebuildResult(cacheKey, out var cachedSharedRebuild))
                        {
                            rebuildResult = cachedSharedRebuild;
                        }
                        else
                        {
                            if (string.IsNullOrEmpty(group.PapPath))
                                return RebuildFailed("PAP file missing on disk");

                            var papLoadResult = knownLoadResult;
                            if (papLoadResult is null)
                            {
                                var load = await LoadPapMetadataForRebuildAsync(group, operationToken).ConfigureAwait(false);
                                if (load.FailureReason is not null)
                                    return RebuildFailed(load.FailureReason);

                                papLoadResult = load.Result;
                            }

                            if (papLoadResult is null)
                                return RebuildFailed("PAP metadata parse failed");

                            papFileLayout ??= papLoadResult.Layout;
                            var papMetadata = papLoadResult.Metadata;

                            PapTargetFitResult fitResult;
                            try
                            {
                                using (OperationTimingProfile.MeasureCurrent("penumbra.pap_validate"))
                                {
                                    fitResult = await papAnimationService
                                        .CheckPapFitsTargetSkeletonsAsync(
                                            papMetadata,
                                            group.RebuildContext.IncomingSklbFiles,
                                            group.RebuildContext.FallbackVanillaSkeletonGamePaths,
                                            group.RebuildContext.TargetSkeletonSignature,
                                            operationToken)
                                        .ConfigureAwait(false);
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                return RebuildFailed($"PAP target fit check threw: {ex.GetType().Name}");
                            }

                            if (fitResult.Fits)
                                return PapLeftUnchanged(fitResult.Reason);

                            var havokBytes = papLoadResult.HavokBytes;
                            if (havokBytes is not { Length: > 64 })
                            {
                                var havokRead = await ReadPapHavokBytesForRebuildAsync(group.PapPath, operationToken).ConfigureAwait(false);
                                if (havokRead.FailureReason is not null || havokRead.Bytes is not { Length: > 64 })
                                    return RebuildFailed(havokRead.FailureReason ?? "HKX extract returned empty payload");

                                havokBytes = havokRead.Bytes;
                                papFileLayout = havokRead.Layout;
                            }

                            if (papFileLayout is null)
                            {
                                var layoutRead = await ReadPapLayoutForRebuildAsync(
                                        group.PapPath,
                                        "PAP layout was unavailable for binding truncation",
                                        operationToken)
                                    .ConfigureAwait(false);
                                if (layoutRead.FailureReason is not null || layoutRead.Layout is null)
                                    return RebuildFailed(layoutRead.FailureReason ?? "PAP layout was unavailable for binding truncation");

                                papFileLayout = layoutRead.Layout;
                            }

                            var maxHavokBindingIndex = papFileLayout.MaxHavokBindingIndex;

                            try
                            {
                                freshlyRebuilt = !_papRebuildSharedInflight.TryGetValue(cacheKey, out _);
                                rebuildResult = await GetOrStartSharedPapRebuildAsync(
                                        group,
                                        cacheKey,
                                        havokBytes,
                                        papMetadata,
                                        maxHavokBindingIndex,
                                        operationToken)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                return RebuildFailed($"HKX rebuild threw: {ex.GetType().Name}");
                            }
                        }

                        if (!rebuildResult.Success
                            || (rebuildResult.Changed && rebuildResult.HavokBytes is not { Length: > 8 }))
                        {
                            return RebuildFailed(rebuildResult.Reason);
                        }

                        if (!rebuildResult.Changed)
                            return PapLeftUnchanged(rebuildResult.Reason);

                        if (string.IsNullOrEmpty(group.PapPath))
                            return RebuildFailed("PAP file missing on disk");

                        if (papFileLayout is null)
                        {
                            var papRead = await ReadPapLayoutForRebuildAsync(
                                    group.PapPath,
                                    "PAP source layout was unavailable for rebuild write",
                                    operationToken)
                                .ConfigureAwait(false);
                            if (papRead.FailureReason is not null || papRead.Layout is null)
                                return RebuildFailed(papRead.FailureReason ?? "PAP source layout was unavailable for rebuild write");

                            papFileLayout = papRead.Layout;
                        }

                        operationToken.ThrowIfCancellationRequested();

                        var rebuiltPapPath = GetPapRebuildPath(cacheKey);
                        if (!PapAnimationService.TryRewritePapWithHavokPayload(
                                papFileLayout,
                                rebuildResult.HavokBytes!,
                                rebuiltPapPath,
                                out var writeFailureReason))
                        {
                            return RebuildFailed(writeFailureReason);
                        }

                        StorePapRebuildPath(cacheKey, rebuiltPapPath);
                        return PapRebuilt(rebuiltPapPath, rebuildResult.Reason, freshlyRebuilt);
                    },
                    cancellationToken);

            Dictionary<string, List<PapRepairFitCandidate>> fitCandidatesByContext = new(StringComparer.Ordinal);
            List<PapRepairFitCandidate> rebuildCandidates = [];

            void AddFitCandidate(PapRepairFitCandidate candidate)
            {
                var signature = candidate.Group.RebuildContext.RebuildContextSignature;
                if (!fitCandidatesByContext.TryGetValue(signature, out var candidates))
                {
                    candidates = [];
                    fitCandidatesByContext[signature] = candidates;
                }

                candidates.Add(candidate);
            }

            foreach (var group in papGroups)
            {
                token.ThrowIfCancellationRequested();

                var cacheKey = BuildPapRebuildCacheKey(
                    group.Hash,
                    group.RebuildContext.RebuildContextSignature,
                    true);

                if (TryApplyCachedRebuiltPapGroup(group, cacheKey))
                    continue;

                if (string.IsNullOrEmpty(group.PapPath))
                {
                    const string missingReason = "PAP file missing on disk";
                    BlockPapRepairGroup(group, cacheKey, missingReason);
                    continue;
                }

                if (TryGetCachedPapUnchangedDecision(cacheKey, out var cachedUnchangedReason))
                {
                    MarkPapUnchanged(group, cacheKey, cachedUnchangedReason, logDecision: false);
                    continue;
                }

                var load = await LoadPapMetadataForRebuildAsync(group, token).ConfigureAwait(false);
                if (load.FailureReason is not null)
                {
                    BlockPapRepairGroup(group, cacheKey, load.FailureReason);
                    continue;
                }

                if (load.Result is null)
                {
                    const string reason = "PAP metadata parse failed";
                    BlockPapRepairGroup(group, cacheKey, reason);
                    continue;
                }

                AddFitCandidate(new PapRepairFitCandidate(group, cacheKey, load.Result));
            }

            foreach (var contextCandidates in fitCandidatesByContext.Values)
            {
                token.ThrowIfCancellationRequested();

                var context = contextCandidates[0].Group.RebuildContext;
                var metadataEntries = new PapMetadata[contextCandidates.Count];
                for (var i = 0; i < contextCandidates.Count; i++)
                    metadataEntries[i] = contextCandidates[i].LoadResult.Metadata;

                IReadOnlyList<PapTargetFitResult> fitResults;
                try
                {
                    using (OperationTimingProfile.MeasureCurrent("penumbra.pap_validate"))
                    {
                        fitResults = await papAnimationService
                            .CheckPapsFitTargetSkeletonsAsync(
                                metadataEntries,
                                context.IncomingSklbFiles,
                                context.FallbackVanillaSkeletonGamePaths,
                                context.TargetSkeletonSignature,
                                token)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var failedResults = new PapTargetFitResult[contextCandidates.Count];
                    Array.Fill(failedResults, new PapTargetFitResult(false, $"PAP target fit batch threw: {ex.GetType().Name}"));
                    fitResults = failedResults;
                }

                for (var i = 0; i < contextCandidates.Count; i++)
                {
                    var candidate = contextCandidates[i];
                    var fitResult = i < fitResults.Count
                        ? fitResults[i]
                        : new PapTargetFitResult(false, "PAP target fit batch returned incomplete results");

                    if (!fitResult.Fits)
                    {
                        rebuildCandidates.Add(candidate);
                        continue;
                    }

                    MarkPapUnchanged(candidate.Group, candidate.CacheKey, fitResult.Reason, logDecision: true);
                }
            }

            foreach (var candidate in rebuildCandidates)
            {
                token.ThrowIfCancellationRequested();

                var group = candidate.Group;
                var cacheKey = candidate.CacheKey;
                if (TryApplyCachedRebuiltPapGroup(group, cacheKey))
                    continue;

                PapRebuildWorkResult rebuildWork;
                try
                {
                    using (OperationTimingProfile.MeasureCurrent("penumbra.pap_rebuild"))
                    {
                        await _papRepairSemaphore.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            rebuildWork = await GetOrStartPapRebuildAsync(group, cacheKey, candidate.LoadResult, token)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            _papRepairSemaphore.Release();
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    rebuildWork = RebuildFailed($"HKX rebuild task threw: {ex.GetType().Name}");
                }

                if (!rebuildWork.Success)
                {
                    BlockPapRepairGroup(group, cacheKey, rebuildWork.Reason);
                    continue;
                }

                if (string.IsNullOrEmpty(rebuildWork.RebuiltPapPath))
                {
                    MarkPapUnchanged(group, cacheKey, rebuildWork.Reason, logDecision: true);
                    continue;
                }

                ApplyRebuiltPapGroup(
                    group,
                    cacheKey,
                    rebuildWork.RebuiltPapPath,
                    rebuildWork.Reason,
                    rebuildWork.FreshlyRebuilt);
            }

            StoreIncomingPapRebuildSnapshot(incomingPapFingerprint, rebuildDecisions);

            logger.Log(
                freshlyRebuiltPapCount > 0 ? LogLevel.Information : LogLevel.Debug,
                "{handler}: Incoming PAP rebuild evaluation completed for {papCount} group(s) (fresh={fresh}, reused={reused}, unchanged={unchanged}, blocked={blocked}, removed={removed})",
                GetLogIdentifierSafe(),
                papGroups.Count,
                freshlyRebuiltPapCount,
                reusedRebuiltPapCount,
                unchangedPapCount,
                blockedPapCount,
                removedCount);

            _lastSnapshotBuilder = snapshotBuilder;
            return removedCount;
        }

        var removed = 0;
        var parsedByHash = new Dictionary<string, PapMetadata>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in papGroups)
        {
            token.ThrowIfCancellationRequested();

            var hash = group.Hash;
            var papPath = group.PapPath;
            if (string.IsNullOrEmpty(papPath))
            {
                const string missingReason = "PAP file missing on disk";
                removed += BlockPapGroupFromApply(logger, group, animationMappings, modApplyState, missingReason);
                snapshotBuilder.AddBlockedPap(hash, GetPapGroupGamePaths(group), missingReason);
                continue;
            }

            long papLength;
            try
            {
                papLength = new FileInfo(papPath).Length;
            }
            catch (Exception ex)
            {
                var sizeCheckReason = $"PAP file size check threw: {ex.GetType().Name}";
                removed += BlockPapGroupFromApply(
                    logger,
                    group,
                    animationMappings,
                    modApplyState,
                    sizeCheckReason,
                    papPath);
                snapshotBuilder.AddBlockedPap(hash, GetPapGroupGamePaths(group), sizeCheckReason);
                continue;
            }

            if (papLength < 512)
            {
                var tooSmallReason = $"PAP too small ({papLength} bytes)";
                removed += BlockPapGroupFromApply(logger, group, animationMappings, modApplyState, tooSmallReason, papPath);
                snapshotBuilder.AddBlockedPap(hash, GetPapGroupGamePaths(group), tooSmallReason);
                continue;
            }

            PapMetadata? papMetadata;
            try
            {
                using (OperationTimingProfile.MeasureCurrent("penumbra.pap_metadata"))
                {
                    papMetadata = await papAnimationService
                        .GetOrParsePapMetadataAsync(hash, papPath, token)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                var parseThrowReason = $"PAP metadata parse threw: {ex.GetType().Name}";
                removed += BlockPapGroupFromApply(
                    logger,
                    group,
                    animationMappings,
                    modApplyState,
                    parseThrowReason,
                    papPath);
                snapshotBuilder.AddBlockedPap(hash, GetPapGroupGamePaths(group), parseThrowReason);
                continue;
            }

            if (papMetadata == null)
            {
                const string parseFailedReason = "PAP metadata parse failed";
                removed += BlockPapGroupFromApply(logger, group, animationMappings, modApplyState, parseFailedReason, papPath);
                snapshotBuilder.AddBlockedPap(hash, GetPapGroupGamePaths(group), parseFailedReason);
                continue;
            }

            parsedByHash[hash] = papMetadata;
        }

        Dictionary<string, List<PapGroupInfo>> validationGroupsByContext = new(StringComparer.Ordinal);
        foreach (var group in papGroups)
        {
            if (!parsedByHash.ContainsKey(group.Hash))
                continue;

            var signature = group.RebuildContext.RebuildContextSignature;
            if (!validationGroupsByContext.TryGetValue(signature, out var groupsForContext))
            {
                groupsForContext = [];
                validationGroupsByContext[signature] = groupsForContext;
            }

            groupsForContext.Add(group);
        }

        foreach (var groupsForContext in validationGroupsByContext.Values)
        {
            token.ThrowIfCancellationRequested();

            if (groupsForContext.Count == 0)
                continue;

            var rebuildContext = groupsForContext[0].RebuildContext;
            var papMetadataBatch = new PapMetadata[groupsForContext.Count];
            for (var i = 0; i < groupsForContext.Count; i++)
                papMetadataBatch[i] = parsedByHash[groupsForContext[i].Hash];

            IReadOnlyList<PapValidationResult> validationResults;
            try
            {
                using (OperationTimingProfile.MeasureCurrent("penumbra.pap_validate"))
                {
                    validationResults = await papAnimationService
                        .ValidatePapsAgainstTargetSkeletonsAsync(
                            papMetadataBatch,
                            rebuildContext.IncomingSklbFiles,
                            rebuildContext.FallbackVanillaSkeletonGamePaths,
                            rebuildContext.TargetSkeletonSignature,
                            mode,
                            token)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                var failedResults = new PapValidationResult[groupsForContext.Count];
                Array.Fill(failedResults, new PapValidationResult(false, $"PAP validation threw: {ex.GetType().Name}"));
                validationResults = failedResults;
            }

            for (var i = 0; i < groupsForContext.Count; i++)
            {
                var group = groupsForContext[i];
                var validationResult = i < validationResults.Count
                    ? validationResults[i]
                    : new PapValidationResult(false, "PAP validation batch returned incomplete results");

                if (validationResult.Success)
                {
                    snapshotBuilder.AddValidatedPap(group.Hash, []);
                    continue;
                }

                var gamePaths = GetPapGroupGamePaths(group);
                snapshotBuilder.AddBlockedPap(group.Hash, gamePaths, validationResult.Reason);
                removed += RemovePapGroupFromApply(group.Entries, animationMappings, modApplyState);

                if (_blockedPapHashes.TryAdd(group.Hash, 0))
                {
                    logger.LogWarning("Blocked remote object PAP (hash {hash}) for {handler} (objectKind={objectKind}): {reason}",
                        group.Hash, GetLogIdentifierSafe(), group.ObjectKind, validationResult.Reason);
                }
            }
        }

        _lastSnapshotBuilder = snapshotBuilder;
        return removed;
    }

    private static async Task<Dictionary<string, List<ushort>>?> TryBuildBoneIndicesFromIncomingSklbAsync(
        Dictionary<ObjectKind, PapRebuildObjectContext> objectContexts,
        PapAnimationService papAnimationService)
    {
        // Collect all incoming SKLB files across all object kinds, preferring base/b0001 skeletons
        var sklbFiles = objectContexts.Values
            .SelectMany(static ctx => ctx.IncomingSklbFiles)
            .Where(static f => !string.IsNullOrWhiteSpace(f.ResolvedPath) && File.Exists(f.ResolvedPath))
            .ToList();

        if (sklbFiles.Count == 0)
            return null;

        // Prefer base body skeletons
        var baseSklbs = sklbFiles
            .Where(static f =>
                f.GamePath.Contains("/base/b", StringComparison.OrdinalIgnoreCase)
                || f.GamePath.Contains("\\base\\b", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var filesToParse = baseSklbs.Count > 0 ? baseSklbs : sklbFiles;

        Dictionary<string, HashSet<ushort>> sets = new(StringComparer.OrdinalIgnoreCase);

        foreach (var sklb in filesToParse)
        {
            if (!PapHavokRuntimeService.TryReadHavokBytesFromSklb(sklb.ResolvedPath, out var havokBytes, out _)
                || havokBytes is not { Length: > 8 })
                continue;

            var skeletonKey = PapValidationUtility.CanonicalizeSkeletonKey(sklb.GamePath);
            if (string.IsNullOrEmpty(skeletonKey))
                continue;

            var definition = await papAnimationService
                .ParseSkeletonDefinitionFromHavokBytesAsync(
                    havokBytes, sklb.GamePath, sklb.Hash ?? "unknown",
                    identity: null, gamePath: sklb.GamePath, resolvedPath: sklb.ResolvedPath,
                    cancellationToken: default)
                .ConfigureAwait(false);

            if (definition == null)
                continue;

            if (!sets.TryGetValue(skeletonKey, out var set))
            {
                set = [];
                sets[skeletonKey] = set;
            }

            foreach (var idx in definition.BoneNameToIndex.Values)
                set.Add(idx);
        }

        if (sets.Count == 0)
            return null;

        var output = new Dictionary<string, List<ushort>>(sets.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, set) in sets)
        {
            if (set.Count == 0)
                continue;
            var list = set.ToList();
            list.Sort();
            output[key] = list;
        }

        return output.Count > 0 ? output : null;
    }
}
