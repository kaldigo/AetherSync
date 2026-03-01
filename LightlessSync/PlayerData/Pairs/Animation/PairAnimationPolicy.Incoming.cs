using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using ApiCharacterData = LightlessSync.API.Data.CharacterData;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairAnimationPolicy
{
    private readonly Func<string>? _getLogIdentifier;
    private readonly ConcurrentDictionary<string, byte> _blockedPapHashes = new(StringComparer.OrdinalIgnoreCase);
    private AnimationValidationMode _lastAnimMode = (AnimationValidationMode)(-1);
    private bool _lastAllowOneBasedShift;
    private bool _lastAllowNeighborTolerance;

    public PairAnimationPolicy(
        ILogger logger,
        DalamudUtilService dalamudUtil,
        XivDataAnalyzer modelAnalyzer,
        LightlessConfigService configService,
        Func<string> getLogIdentifier)
        : this(static (_, _, _, _) => Task.FromResult(0), static (_, _, _) => Task.CompletedTask)
    {
        _logger = logger;
        _dalamudUtil = dalamudUtil;
        _modelAnalyzer = modelAnalyzer;
        _configService = configService;
        _getLogIdentifier = getLogIdentifier;
        _stripIncompatiblePap = StripIncompatiblePapCoreAsync;
    }

    private bool IsBlockedPapHashInternal(string hash)
        => _blockedPapHashes.ContainsKey(hash);

    private string GetLogIdentifierSafe()
        => _getLogIdentifier?.Invoke() ?? "<unknown>";

    private void RefreshPapBlockCacheIfAnimSettingsChanged()
    {
        var configService = _configService ?? throw new InvalidOperationException("Incoming animation policy not configured");
        var logger = _logger ?? throw new InvalidOperationException("Incoming animation policy not configured");

        var cfg = configService.Current;

        if (cfg.AnimationValidationMode != _lastAnimMode
            || cfg.AnimationAllowOneBasedShift != _lastAllowOneBasedShift
            || cfg.AnimationAllowNeighborIndexTolerance != _lastAllowNeighborTolerance)
        {
            _lastAnimMode = cfg.AnimationValidationMode;
            _lastAllowOneBasedShift = cfg.AnimationAllowOneBasedShift;
            _lastAllowNeighborTolerance = cfg.AnimationAllowNeighborIndexTolerance;

            _blockedPapHashes.Clear();

            logger.LogDebug("{handler}: Cleared blocked PAP cache due to animation setting change (mode={mode}, shift={shift}, neigh={neigh})",
                GetLogIdentifierSafe(), _lastAnimMode, _lastAllowOneBasedShift, _lastAllowNeighborTolerance);
        }
    }

    private int RemovePapGroupFromApply(
        IGrouping<string, KeyValuePair<(string GamePath, string? Hash), string>> group,
        Dictionary<(string GamePath, string? Hash), string> papOnly,
        ApiCharacterData charaData)
    {
        var keysToRemove = group.Select(x => x.Key).ToList();
        foreach (var key in keysToRemove)
        {
            papOnly.Remove(key);
        }

        RemovePapHashFromCharacterData(charaData, group.Key);
        return keysToRemove.Count;
    }

    private static void RemovePapHashFromCharacterData(ApiCharacterData charaData, string hash)
    {
        if (!charaData.FileReplacements.TryGetValue(LightlessSync.API.Data.Enum.ObjectKind.Player, out var list))
        {
            return;
        }

        list.RemoveAll(r =>
            string.Equals(r.Hash, hash, StringComparison.OrdinalIgnoreCase)
            && r.GamePaths.Any(AssetPathClassifier.IsPapPath));
    }

    private async Task<int> StripIncompatiblePapCoreAsync(
        GameObjectHandler handlerForApply,
        ApiCharacterData charaData,
        Dictionary<(string GamePath, string? Hash), string> papOnly,
        CancellationToken token)
    {
        var logger = _logger ?? throw new InvalidOperationException("Incoming animation policy not configured");
        var configService = _configService ?? throw new InvalidOperationException("Incoming animation policy not configured");
        var dalamudUtil = _dalamudUtil ?? throw new InvalidOperationException("Incoming animation policy not configured");
        var modelAnalyzer = _modelAnalyzer ?? throw new InvalidOperationException("Incoming animation policy not configured");

        RefreshPapBlockCacheIfAnimSettingsChanged();

        var mode = configService.Current.AnimationValidationMode;
        var allowBasedShift = configService.Current.AnimationAllowOneBasedShift;
        var allowNeighborIndex = configService.Current.AnimationAllowNeighborIndexTolerance;

        // unsafe mode skips pap parsing and bone validation
        if (mode == AnimationValidationMode.Unsafe || papOnly.Count == 0)
            return 0;

        int removed = 0;

        var groups = papOnly
            .Where(kvp => !string.IsNullOrEmpty(kvp.Key.Hash))
            .GroupBy(kvp => kvp.Key.Hash!, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var parsedByHash = new Dictionary<string, Dictionary<string, List<ushort>>>(StringComparer.OrdinalIgnoreCase);

        foreach (var grp in groups)
        {
            token.ThrowIfCancellationRequested();

            var hash = grp.Key;

            void RemoveAndBlock(string reason, string? papPathForLog = null)
            {
                removed += RemovePapGroupFromApply(grp, papOnly, charaData);

                if (_blockedPapHashes.TryAdd(hash, 0))
                    logger.LogWarning("Blocked remote PAP (hash {hash}) for {handler}: {reason} (pap={pap})",
                        hash, GetLogIdentifierSafe(), reason, papPathForLog ?? "<none>");
            }

            var papPath = grp.Select(x => x.Value)
                .FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));

            if (string.IsNullOrEmpty(papPath))
            {
                RemoveAndBlock("PAP file missing on disk");
                continue;
            }

            var fi = new FileInfo(papPath);
            if (fi.Length < 512)
            {
                RemoveAndBlock($"PAP too small ({fi.Length} bytes)", papPath);
                continue;
            }

            (bool Success, byte[]? Bytes, string Reason) havokRead;
            try
            {
                havokRead = await Task.Run(() =>
                {
                    var success = XivDataAnalyzer.TryReadHavokBytesFromPap(papPath, out var bytes, out var failureReason);
                    return (success, bytes, failureReason);
                }, token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RemoveAndBlock($"HKX extract threw: {ex.GetType().Name}", papPath);
                continue;
            }

            if (!havokRead.Success || havokRead.Bytes is not { Length: > 64 })
            {
                var reason = string.IsNullOrWhiteSpace(havokRead.Reason)
                    ? "HKX extract returned empty payload"
                    : havokRead.Reason;
                RemoveAndBlock(reason, papPath);
                continue;
            }

            Dictionary<string, List<ushort>>? papIndices;
            var havokBytes = havokRead.Bytes;

            await _papParseLimiter.WaitAsync(token).ConfigureAwait(false);
            try
            {
                papIndices = await dalamudUtil.RunOnFrameworkThread(
                        () => modelAnalyzer.ParseHavokBytesOnFrameworkThread(havokBytes, hash, persistToConfig: false))
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RemoveAndBlock($"HKX parse threw: {ex.GetType().Name}", papPath);
                continue;
            }
            finally
            {
                _papParseLimiter.Release();
            }

            if (papIndices == null)
            {
                RemoveAndBlock("HKX parse produced no animation container or bone indices", papPath);
                continue;
            }

            if (papIndices.All(k => k.Value == null || k.Value.Count == 0 || k.Value.Max() <= 105))
                continue;

            parsedByHash[hash] = papIndices;
        }

        var boneIndices = await dalamudUtil.RunOnFrameworkThread(() => modelAnalyzer.GetSkeletonBoneIndices(handlerForApply))
            .ConfigureAwait(false);

        if (boneIndices == null || boneIndices.Count == 0)
        {
            if (mode == AnimationValidationMode.Safest)
            {
                logger.LogWarning("No bone indices for {handler}, blocking all {count} remaining PAPs (Safest mode)",
                    GetLogIdentifierSafe(), papOnly.Count);
                removed += papOnly.Count;
                papOnly.Clear();
            }
            else
            {
                logger.LogDebug("No bone indices for {handler}, skipping PAP bone validation for {count} remaining PAPs",
                    GetLogIdentifierSafe(), papOnly.Count);
            }

            return removed;
        }

        var localBoneSets = new Dictionary<string, HashSet<ushort>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawKey, list) in boneIndices)
        {
            var key = XivDataAnalyzer.CanonicalizeSkeletonKey(rawKey);
            if (string.IsNullOrEmpty(key) || list == null || list.Count == 0) continue;
            if (!localBoneSets.TryGetValue(key, out var set))
                localBoneSets[key] = set = [];
            foreach (var v in list) set.Add(v);
        }

        if (localBoneSets.Count == 0)
        {
            if (mode == AnimationValidationMode.Safest)
            {
                logger.LogWarning("No local bone sets for {handler}, blocking all {count} remaining PAPs (Safest mode)",
                    GetLogIdentifierSafe(), papOnly.Count);
                removed += papOnly.Count;
                papOnly.Clear();
            }
            else
            {
                logger.LogDebug("No local bone sets for {handler}, skipping PAP bone validation for {count} remaining PAPs",
                    GetLogIdentifierSafe(), papOnly.Count);
            }

            return removed;
        }

        var remainingGroups = papOnly
            .Where(kvp => !string.IsNullOrEmpty(kvp.Key.Hash))
            .GroupBy(kvp => kvp.Key.Hash!, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var grp in remainingGroups)
        {
            token.ThrowIfCancellationRequested();

            var hash = grp.Key;
            if (!parsedByHash.TryGetValue(hash, out var papIndices))
                continue;

            if (papIndices.All(k => k.Value == null || k.Value.Count == 0 || k.Value.Max() <= 105))
                continue;

            if (XivDataAnalyzer.IsPapCompatible(localBoneSets, papIndices, mode, allowBasedShift, allowNeighborIndex, out var reason))
                continue;

            removed += RemovePapGroupFromApply(grp, papOnly, charaData);

            if (_blockedPapHashes.TryAdd(hash, 0))
                logger.LogWarning("Blocked remote object PAP (hash {hash}) for {handler}: {reason}",
                    hash, GetLogIdentifierSafe(), reason);
        }

        return removed;
    }
}
