using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.UI;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.Services;

public class PlayerPerformanceService
{
    private const int HashListCacheLimit = 2048;

    private readonly FileCacheManager _fileCacheManager;
    private readonly XivDataAnalyzer _xivDataAnalyzer;
    private readonly ILogger<PlayerPerformanceService> _logger;
    private readonly LightlessMediator _mediator;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly TextureDownscaleService _textureDownscaleService;
    private readonly PairPerformanceMetricsCache _performanceMetricsCache;
    private readonly ConcurrentDictionary<string, bool> _warnedForPlayers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string[]> _playerTextureHashesByDataHash = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string[]> _playerModelHashesByDataHash = new(StringComparer.Ordinal);

    public PlayerPerformanceService(ILogger<PlayerPerformanceService> logger, LightlessMediator mediator,
        PlayerPerformanceConfigService playerPerformanceConfigService, FileCacheManager fileCacheManager,
        XivDataAnalyzer xivDataAnalyzer, TextureDownscaleService textureDownscaleService,
        ModelDecimationService modelDecimationService, PairPerformanceMetricsCache performanceMetricsCache)
    {
        _logger = logger;
        _mediator = mediator;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _fileCacheManager = fileCacheManager;
        _xivDataAnalyzer = xivDataAnalyzer;
        _textureDownscaleService = textureDownscaleService;
        _modelDecimationService = modelDecimationService;
        _performanceMetricsCache = performanceMetricsCache;
    }

    public async Task<bool> CheckBothThresholds(IPairPerformanceSubject pairHandler, CharacterData charaData)
    {
        var config = _playerPerformanceConfigService.Current;
        bool notPausedAfterVram = ComputeAndAutoPauseOnVRAMUsageThresholds(pairHandler, charaData, []);
        if (!notPausedAfterVram) return false;
        bool notPausedAfterTris = await CheckTriangleUsageThresholds(pairHandler, charaData).ConfigureAwait(false);
        if (!notPausedAfterTris) return false;

        if (config.UIDsToIgnore
            .Exists(uid => string.Equals(uid, pairHandler.UserData.Alias, StringComparison.Ordinal) || string.Equals(uid, pairHandler.UserData.UID, StringComparison.Ordinal)))
            return true;


        var vramUsage = pairHandler.LastAppliedApproximateVRAMBytes;
        var triUsage = pairHandler.LastAppliedDataTris;

        bool isPrefPerm = pairHandler.HasStickyPermissions;

        bool exceedsTris = CheckForThreshold(config.WarnOnExceedingThresholds, config.TrisWarningThresholdThousands * 1000L,
            triUsage, config.WarnOnPreferredPermissionsExceedingThresholds, isPrefPerm);
        bool exceedsVram = CheckForThreshold(config.WarnOnExceedingThresholds, config.VRAMSizeWarningThresholdMiB * 1024L * 1024L,
            vramUsage, config.WarnOnPreferredPermissionsExceedingThresholds, isPrefPerm);

        if (_warnedForPlayers.TryGetValue(pairHandler.UserData.UID, out bool hadWarning) && hadWarning)
        {
            _warnedForPlayers[pairHandler.UserData.UID] = exceedsTris || exceedsVram;
            return true;
        }

        _warnedForPlayers[pairHandler.UserData.UID] = exceedsTris || exceedsVram;

        if (exceedsVram)
        {
            _mediator.Publish(new EventMessage(new Event(pairHandler.PlayerName, pairHandler.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
                $"Exceeds VRAM threshold: ({UiSharedService.ByteToString(vramUsage, addSuffix: true)}/{config.VRAMSizeWarningThresholdMiB} MiB)")));
        }

        if (exceedsTris)
        {
            _mediator.Publish(new EventMessage(new Event(pairHandler.PlayerName, pairHandler.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
                $"Exceeds triangle threshold: ({triUsage}/{config.TrisAutoPauseThresholdThousands * 1000} triangles)")));
        }

        if (exceedsTris || exceedsVram)
        {
            string warningText = string.Empty;
            if (exceedsTris && !exceedsVram)
            {
                warningText = $"Player {pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeds your configured triangle warning threshold\n" +
                    $"{triUsage}/{config.TrisWarningThresholdThousands * 1000} triangles";
            }
            else if (!exceedsTris)
            {
                warningText = $"Player {pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeds your configured VRAM warning threshold\n" +
                    $"{UiSharedService.ByteToString(vramUsage, true)}/{config.VRAMSizeWarningThresholdMiB} MiB";
            }
            else
            {
                warningText = $"Player {pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeds both VRAM warning threshold and triangle warning threshold\n" +
                    $"{UiSharedService.ByteToString(vramUsage, true)}/{config.VRAMSizeWarningThresholdMiB} MiB and {triUsage}/{config.TrisWarningThresholdThousands * 1000} triangles";
            }

            _mediator.Publish(new PerformanceNotificationMessage(
                $"{pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeds performance threshold(s)",
                warningText,
                pairHandler.UserData,
                pairHandler.IsPaused,
                pairHandler.PlayerName));
        }

        return true;
    }

    public async Task<bool> CheckTriangleUsageThresholds(IPairPerformanceSubject pairHandler, CharacterData charaData)
    {
        var config = _playerPerformanceConfigService.Current;

        long triUsage = 0;
        long effectiveTriUsage = 0;

        if (!charaData.FileReplacements.TryGetValue(API.Data.Enum.ObjectKind.Player, out List<FileReplacementData>? playerReplacements))
        {
            pairHandler.LastAppliedDataTris = 0;
            pairHandler.LastAppliedApproximateEffectiveTris = 0;
            return true;
        }

        var moddedModelHashes = GetPlayerModelHashes(charaData, playerReplacements);

        foreach (var hash in moddedModelHashes)
        {
            var (originalTris, effectiveTris) = await ResolveModelTriangleMetricsAsync(hash).ConfigureAwait(false);
            if (originalTris < 0)
            {
                continue;
            }

            triUsage += originalTris;
            effectiveTriUsage += pairHandler.ShouldUseOriginalModel(hash) ? originalTris : effectiveTris;
        }

        pairHandler.LastAppliedDataTris = triUsage;
        pairHandler.LastAppliedApproximateEffectiveTris = effectiveTriUsage;

        _logger.LogDebug("Calculated triangle usage for {p}", pairHandler);

        // no warning of any kind on ignored pairs
        if (config.UIDsToIgnore
            .Exists(uid => string.Equals(uid, pairHandler.UserData.Alias, StringComparison.Ordinal) || string.Equals(uid, pairHandler.UserData.UID, StringComparison.Ordinal)))
            return true;

        bool isPrefPerm = pairHandler.HasStickyPermissions;

        // now check auto pause
        if (CheckForThreshold(config.AutoPausePlayersExceedingThresholds, config.TrisAutoPauseThresholdThousands * 1000L,
            triUsage, config.AutoPausePlayersWithPreferredPermissionsExceedingThresholds, isPrefPerm))
        {
            var message = $"Player {pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeded your configured triangle auto pause threshold and has been automatically paused\n" +
                $"{triUsage}/{config.TrisAutoPauseThresholdThousands * 1000} triangles";
            
            _mediator.Publish(new PerformanceNotificationMessage(
                $"{pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) automatically paused",
                message,
                pairHandler.UserData,
                true,
                pairHandler.PlayerName));

            _mediator.Publish(new EventMessage(new Event(pairHandler.PlayerName, pairHandler.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
                $"Exceeds triangle threshold: automatically paused ({triUsage}/{config.TrisAutoPauseThresholdThousands * 1000} triangles)")));

            _mediator.Publish(new PauseMessage(pairHandler.UserData));

            return false;
        }

        return true;
    }

    public bool ComputeAndAutoPauseOnVRAMUsageThresholds(
        IPairPerformanceSubject pairHandler,
        CharacterData charaData,
        List<DownloadFileTransfer> toDownloadFiles,
        bool commitMetrics = true)
    {
        var config = _playerPerformanceConfigService.Current;

        if (!charaData.FileReplacements.TryGetValue(API.Data.Enum.ObjectKind.Player, out List<FileReplacementData>? playerReplacements))
        {
            if (commitMetrics)
            {
                pairHandler.LastAppliedApproximateVRAMBytes = 0;
                pairHandler.LastAppliedApproximateEffectiveVRAMBytes = 0;
            }

            return true;
        }

        var moddedTextureHashes = GetPlayerTextureHashes(charaData, playerReplacements);

        var pendingRawSizes = BuildDownloadRawSizeLookup(toDownloadFiles);
        var (vramUsage, effectiveVramUsage) = CalculateVramUsage(pairHandler, moddedTextureHashes, pendingRawSizes, allowDiskFallback: commitMetrics);

        if (commitMetrics)
        {
            pairHandler.LastAppliedApproximateVRAMBytes = vramUsage;
            pairHandler.LastAppliedApproximateEffectiveVRAMBytes = effectiveVramUsage;
        }

        _logger.LogDebug("{mode} VRAM usage for {p}", commitMetrics ? "Calculated" : "Estimated", pairHandler);

        // no warning of any kind on ignored pairs
        if (config.UIDsToIgnore
            .Exists(uid => string.Equals(uid, pairHandler.UserData.Alias, StringComparison.Ordinal) || string.Equals(uid, pairHandler.UserData.UID, StringComparison.Ordinal)))
            return true;

        bool isPrefPerm = pairHandler.HasStickyPermissions;

        // now check auto pause
        if (CheckForThreshold(config.AutoPausePlayersExceedingThresholds, config.VRAMSizeAutoPauseThresholdMiB * 1024L * 1024L,
            vramUsage, config.AutoPausePlayersWithPreferredPermissionsExceedingThresholds, isPrefPerm))
        {
            var message = $"Player {pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeded your configured VRAM auto pause threshold and has been automatically paused\n" +
                $"{UiSharedService.ByteToString(vramUsage, addSuffix: true)}/{config.VRAMSizeAutoPauseThresholdMiB}MiB";

            _mediator.Publish(new PerformanceNotificationMessage(
                $"{pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) automatically paused",
                message,
                pairHandler.UserData,
                true,
                pairHandler.PlayerName));

            _mediator.Publish(new PauseMessage(pairHandler.UserData));

            _mediator.Publish(new EventMessage(new Event(pairHandler.PlayerName, pairHandler.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
                $"Exceeds VRAM threshold: automatically paused ({UiSharedService.ByteToString(vramUsage, addSuffix: true)}/{config.VRAMSizeAutoPauseThresholdMiB} MiB)")));

            return false;
        }

        return true;
    }

    private static Dictionary<string, long> BuildDownloadRawSizeLookup(List<DownloadFileTransfer> toDownloadFiles)
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var download in toDownloadFiles)
        {
            if (string.IsNullOrWhiteSpace(download.Hash))
            {
                continue;
            }

            if (download.TotalRaw > 0)
            {
                result[download.Hash] = download.TotalRaw;
            }
        }

        return result;
    }

    public void InvalidateEffectiveTextureSizes(IEnumerable<string> hashes)
    {
        _performanceMetricsCache.InvalidateTextureMetrics(hashes);
    }

    public void InvalidateEffectiveModelMetrics(IEnumerable<string> hashes)
    {
        _performanceMetricsCache.InvalidateModelMetrics(hashes);
    }

    private static string? TryGetDataHash(CharacterData charaData)
    {
        try
        {
            return charaData.DataHash.Value;
        }
        catch
        {
            return null;
        }
    }

    private static void StoreHashListCache(ConcurrentDictionary<string, string[]> cache, string key, string[] values)
    {
        if (cache.Count >= HashListCacheLimit)
        {
            cache.Clear();
        }

        cache[key] = values;
    }

    private string[] GetPlayerTextureHashes(CharacterData charaData, List<FileReplacementData> playerReplacements)
    {
        var dataHash = TryGetDataHash(charaData);
        if (!string.IsNullOrWhiteSpace(dataHash) && _playerTextureHashesByDataHash.TryGetValue(dataHash, out var cached))
        {
            return cached;
        }

        var computed = playerReplacements
            .Where(static replacement => string.IsNullOrEmpty(replacement.FileSwapPath) && replacement.GamePaths.Any(path => path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)))
            .Select(static replacement => replacement.Hash)
            .Where(static hash => !string.IsNullOrWhiteSpace(hash))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (!string.IsNullOrWhiteSpace(dataHash))
        {
            StoreHashListCache(_playerTextureHashesByDataHash, dataHash, computed);
        }

        return computed;
    }

    private string[] GetPlayerModelHashes(CharacterData charaData, List<FileReplacementData> playerReplacements)
    {
        var dataHash = TryGetDataHash(charaData);
        if (!string.IsNullOrWhiteSpace(dataHash) && _playerModelHashesByDataHash.TryGetValue(dataHash, out var cached))
        {
            return cached;
        }

        var computed = playerReplacements
            .Where(static replacement => string.IsNullOrEmpty(replacement.FileSwapPath) && replacement.GamePaths.Any(path => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)))
            .Select(static replacement => replacement.Hash)
            .Where(static hash => !string.IsNullOrWhiteSpace(hash))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (!string.IsNullOrWhiteSpace(dataHash))
        {
            StoreHashListCache(_playerModelHashesByDataHash, dataHash, computed);
        }

        return computed;
    }

    private (long Original, long Effective) CalculateVramUsage(
        IPairPerformanceSubject pairHandler,
        IReadOnlyList<string> textureHashes,
        IReadOnlyDictionary<string, long> pendingRawSizes,
        bool allowDiskFallback)
    {
        long originalTotal = 0;
        long effectiveTotal = 0;

        foreach (var hash in textureHashes)
        {
            var (fileSize, effectiveSize) = ResolveTextureSizeMetrics(
                pairHandler,
                hash,
                pendingRawSizes,
                allowDiskFallback);

            if (fileSize <= 0)
            {
                continue;
            }

            originalTotal += fileSize;
            effectiveTotal += effectiveSize;
        }

        return (originalTotal, effectiveTotal);
    }

    private (long Original, long Effective) ResolveTextureSizeMetrics(
        IPairPerformanceSubject pairHandler,
        string hash,
        IReadOnlyDictionary<string, long> pendingRawSizes,
        bool allowDiskFallback)
    {
        long originalSize = 0;
        if (pendingRawSizes.TryGetValue(hash, out var rawSize) && rawSize > 0)
        {
            originalSize = rawSize;
        }

        if (_fileCacheManager.TryGetSizeInfo(hash, out var sizeInfo) && sizeInfo.Original > 0)
        {
            originalSize = sizeInfo.Original;
        }

        var fileEntry = _fileCacheManager.GetFileCacheByHash(hash);
        if (fileEntry is null)
        {
            return (originalSize, originalSize);
        }

        if (originalSize <= 0 && fileEntry.Size > 0)
        {
            originalSize = fileEntry.Size.Value;
        }

        if (originalSize <= 0 && allowDiskFallback && File.Exists(fileEntry.ResolvedFilepath))
        {
            originalSize = new FileInfo(fileEntry.ResolvedFilepath).Length;
            _fileCacheManager.UpdateSizeInfo(hash, original: originalSize);
        }

        if (originalSize <= 0)
        {
            return (0, 0);
        }

        var preferredPath = _textureDownscaleService.GetPreferredPath(hash, fileEntry.ResolvedFilepath);
        var effectiveStamp = BuildPathStamp(fileEntry, preferredPath, allowDiskFallback);

        long effectiveSize;
        if (_performanceMetricsCache.TryGetTextureMetrics(hash, effectiveStamp, out var cachedOriginal, out var cachedEffective))
        {
            if (cachedOriginal > 0)
            {
                originalSize = cachedOriginal;
            }

            effectiveSize = cachedEffective > 0 ? cachedEffective : originalSize;
        }
        else
        {
            effectiveSize = ResolveEffectiveTextureSize(preferredPath, originalSize, allowDiskFallback);
            var canPersistTextureMetrics = allowDiskFallback
                || string.Equals(preferredPath, fileEntry.ResolvedFilepath, StringComparison.OrdinalIgnoreCase);
            if (canPersistTextureMetrics)
            {
                _performanceMetricsCache.StoreTextureMetrics(hash, effectiveStamp, originalSize, effectiveSize);
            }
        }

        if (pairHandler.ShouldUseOriginalTexture(hash))
        {
            effectiveSize = originalSize;
        }

        if (effectiveSize <= 0)
        {
            effectiveSize = originalSize;
        }

        return (originalSize, effectiveSize);
    }

    private async Task<(long Original, long Effective)> ResolveModelTriangleMetricsAsync(string hash)
    {
        var fileEntry = _fileCacheManager.GetFileCacheByHash(hash);
        if (fileEntry is null)
        {
            var triangles = await _xivDataAnalyzer.GetTrianglesByHash(hash).ConfigureAwait(false);
            _performanceMetricsCache.StoreModelMetrics(hash, string.Empty, triangles, triangles);
            return (triangles, triangles);
        }

        var preferredPath = _modelDecimationService.GetPreferredPath(hash, fileEntry.ResolvedFilepath);
        var effectiveStamp = BuildPathStamp(fileEntry, preferredPath, allowDiskProbe: true);
        if (_performanceMetricsCache.TryGetModelMetrics(hash, effectiveStamp, out var cachedOriginal, out var cachedEffective))
        {
            var original = cachedOriginal < 0 ? 0 : cachedOriginal;
            var effective = cachedEffective < 0 ? original : cachedEffective;
            return (original, effective);
        }

        var tris = await _xivDataAnalyzer.GetTrianglesByHash(hash).ConfigureAwait(false);
        var effectiveTris = tris;
        if (!string.IsNullOrWhiteSpace(preferredPath)
            && !string.Equals(preferredPath, fileEntry.ResolvedFilepath, StringComparison.OrdinalIgnoreCase))
        {
            var decimatedTris = await _xivDataAnalyzer.GetEffectiveTrianglesByHash(hash, preferredPath).ConfigureAwait(false);
            if (decimatedTris > 0)
            {
                effectiveTris = decimatedTris;
            }
        }

        _performanceMetricsCache.StoreModelMetrics(hash, effectiveStamp, tris, effectiveTris);
        return (tris, effectiveTris);
    }

    private long ResolveEffectiveTextureSize(string preferredPath, long fallbackSize, bool allowDiskProbe)
    {
        if (string.IsNullOrWhiteSpace(preferredPath))
        {
            return fallbackSize;
        }

        if (!allowDiskProbe || !File.Exists(preferredPath))
        {
            return fallbackSize;
        }

        try
        {
            var size = new FileInfo(preferredPath).Length;
            return size > 0 ? size : fallbackSize;
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Failed to read size for preferred texture path {Path}", preferredPath);
        }

        return fallbackSize;
    }

    private static string BuildPathStamp(FileCacheEntity fileEntry, string preferredPath, bool allowDiskProbe)
    {
        if (string.IsNullOrWhiteSpace(preferredPath))
        {
            return string.Empty;
        }

        var normalizedPath = preferredPath.ToUpperInvariant();
        if (string.Equals(preferredPath, fileEntry.ResolvedFilepath, StringComparison.OrdinalIgnoreCase))
        {
            var contentHash = string.IsNullOrWhiteSpace(fileEntry.ContentHash) ? fileEntry.Hash : fileEntry.ContentHash;
            return $"{normalizedPath}|{contentHash}|{fileEntry.LastModifiedDateTicks}";
        }

        if (!allowDiskProbe || !File.Exists(preferredPath))
        {
            return normalizedPath;
        }

        try
        {
            var info = new FileInfo(preferredPath);
            return $"{normalizedPath}|{info.LastWriteTimeUtc.Ticks}|{info.Length}";
        }
        catch
        {
            return normalizedPath;
        }
    }

    private static bool CheckForThreshold(bool thresholdEnabled, long threshold, long value, bool checkForPrefPerm, bool isPrefPerm) =>
        thresholdEnabled && threshold > 0 && threshold < value && ((checkForPrefPerm && isPrefPerm) || !isPrefPerm);
}
