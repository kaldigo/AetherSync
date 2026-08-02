using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.UI;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;

namespace LightlessSync.Services;

public class PlayerPerformanceService : DisposableMediatorSubscriberBase, IHostedService
{
    private CancellationTokenSource? _bgTaskCts;
    private Task? _bgTask;
    private const int HashListCacheLimit = 2048;

    private readonly FileCacheManager _fileCacheManager;
    private readonly XivDataAnalyzer _xivDataAnalyzer;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly PlayerHeightThresholdService _playerHeightThresholdService;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly TextureDownscaleService _textureDownscaleService;
    private readonly PairPerformanceMetricsCache _performanceMetricsCache;
    private readonly ConcurrentDictionary<string, bool> _warnedForPlayers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _warnedForHeightPlayers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _heightThresholdWarnings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _autoPauseGraceUntil = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string[]> _playerTextureHashesByDataHash = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string[]> _playerModelHashesByDataHash = new(StringComparer.Ordinal);

    public PlayerPerformanceService(ILogger<PlayerPerformanceService> logger, LightlessMediator mediator,
        PlayerPerformanceConfigService playerPerformanceConfigService, FileCacheManager fileCacheManager,
        PlayerHeightThresholdService playerHeightThresholdService, XivDataAnalyzer xivDataAnalyzer, TextureDownscaleService textureDownscaleService,
        ModelDecimationService modelDecimationService, PairPerformanceMetricsCache performanceMetricsCache)
        : base(logger, mediator)
    {
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _playerHeightThresholdService = playerHeightThresholdService;
        _fileCacheManager = fileCacheManager;
        _xivDataAnalyzer = xivDataAnalyzer;
        _textureDownscaleService = textureDownscaleService;
        _modelDecimationService = modelDecimationService;
        _performanceMetricsCache = performanceMetricsCache;

        Mediator.Subscribe<UnpauseMessage>(this, msg => RemoveTrackedPlayer(msg.UserData.UID));
        Mediator.Subscribe<CyclePauseMessage>(this, msg => RemoveTrackedPlayer(msg.UserData.UID));
    }

    private void RemoveTrackedPlayer(string uid)
    {
        var graceMinutes = _playerPerformanceConfigService.Current.AutoPauseGracePeriodMinutes;
        if (graceMinutes > 0)
        {
            _autoPauseGraceUntil[uid] = DateTime.UtcNow.AddMinutes(graceMinutes);
            Logger.LogDebug("Auto-pause grace period started for UID {uid} ({minutes} minute(s))", uid, graceMinutes);
        }

        if (_playerPerformanceConfigService.Current.AutoPausedPlayers.Remove(uid))
        {
            _playerPerformanceConfigService.Save();
        }
    }

    private bool IsWithinAutoPauseGracePeriod(string uid)
    {
        if (!_autoPauseGraceUntil.TryGetValue(uid, out var until))
        {
            return false;
        }

        if (DateTime.UtcNow < until)
        {
            return true;
        }

        _autoPauseGraceUntil.TryRemove(uid, out _);
        return false;
    }

    private readonly record struct CharacterDataPerformanceDataView(CharacterData CharacterData) : IPlayerPerformanceDataView
    {
        public string? ReplacementSetCacheKey => TryGetDataHash(CharacterData);

        public bool TryGetFileReplacements(API.Data.Enum.ObjectKind objectKind, out IReadOnlyList<FileReplacementData>? replacements)
        {
            if (CharacterData.FileReplacements.TryGetValue(objectKind, out var list))
            {
                replacements = list;
                return true;
            }

            replacements = null;
            return false;
        }
    }

    public async Task<bool> CheckPerformanceThresholds(IPairPerformanceSubject pairHandler, CharacterData charaData)
    {
        if (!CheckHeightUsageThresholds(pairHandler, charaData))
        {
            return false;
        }

        return await CheckPerformanceThresholds(pairHandler, new CharacterDataPerformanceDataView(charaData)).ConfigureAwait(false);
    }

    internal async Task<bool> CheckPerformanceThresholds(IPairPerformanceSubject pairHandler, IPlayerPerformanceDataView dataView)
    {
        var config = _playerPerformanceConfigService.Current;
        bool notPausedAfterVram = ComputeAndAutoPauseOnVRAMUsageThresholds(pairHandler, dataView, []);
        if (!notPausedAfterVram) return false;
        bool notPausedAfterTris = await CheckTriangleUsageThresholds(pairHandler, dataView).ConfigureAwait(false);
        if (!notPausedAfterTris) return false;

        if (IsIgnoredPlayer(config, pairHandler))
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
            Mediator.Publish(new EventMessage(new Event(pairHandler.PlayerName, pairHandler.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
                $"Exceeds VRAM threshold: ({UiSharedService.ByteToString(vramUsage, addSuffix: true)}/{config.VRAMSizeWarningThresholdMiB} MiB)")));
        }

        if (exceedsTris)
        {
            Mediator.Publish(new EventMessage(new Event(pairHandler.PlayerName, pairHandler.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
                $"Exceeds triangle threshold: ({triUsage}/{config.TrisWarningThresholdThousands * 1000} triangles)")));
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

            Mediator.Publish(new PerformanceNotificationMessage(
                $"{pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeds performance threshold(s)",
                warningText,
                pairHandler.UserData,
                pairHandler.IsPaused,
                pairHandler.PlayerName));
        }

        return true;
    }

    public bool CheckHeightUsageThresholds(IPairPerformanceSubject pairHandler, CharacterData charaData)
    {
        var config = _playerPerformanceConfigService.Current;
        if (!ShouldCheckHeightThresholds(config, pairHandler)
            || IsHeightIgnoredPlayer(config, pairHandler))
        {
            ClearHeightThresholdWarning(pairHandler);
            return true;
        }

        if (!TryEvaluateExceededHeightThreshold(config, charaData, out var evaluation))
        {
            ClearHeightThresholdWarning(pairHandler);
            _warnedForHeightPlayers[pairHandler.UserData.UID] = false;
            return true;
        }

        var details = FormatHeightThresholdDetails(evaluation, config.HeightAutoPauseFixedHeightUnit);
        _heightThresholdWarnings[pairHandler.UserData.UID] = details;
        if (!CanAutoPauseForHeightThreshold(config, pairHandler))
        {
            WarnOnHeightThresholdIfNeeded(config, pairHandler, details);
            return true;
        }

        return AutoPauseForHeightThreshold(config, pairHandler, details);
    }

    public bool TryGetHeightThresholdWarning(string uid, out string details)
    {
        if (_heightThresholdWarnings.TryGetValue(uid, out var cachedDetails))
        {
            details = cachedDetails;
            return true;
        }

        details = string.Empty;
        return false;
    }

    public async Task<bool> CheckTriangleUsageThresholds(IPairPerformanceSubject pairHandler, CharacterData charaData)
    {
        return await CheckTriangleUsageThresholds(pairHandler, new CharacterDataPerformanceDataView(charaData)).ConfigureAwait(false);
    }

    internal async Task<bool> CheckTriangleUsageThresholds(IPairPerformanceSubject pairHandler, IPlayerPerformanceDataView dataView)
    {
        var config = _playerPerformanceConfigService.Current;

        long triUsage = 0;
        long effectiveTriUsage = 0;

        if (!TryGetPlayerReplacements(dataView, out var playerReplacements))
        {
            pairHandler.LastAppliedDataTris = 0;
            pairHandler.LastAppliedApproximateEffectiveTris = 0;
            return true;
        }

        var moddedModelHashes = GetPlayerModelHashes(dataView, playerReplacements);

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

        Logger.LogDebug("Calculated triangle usage for {p}", pairHandler);

        // no warning of any kind on ignored pairs
        if (IsIgnoredPlayer(config, pairHandler))
            return true;

        // skip auto pause while the player is within their post-unpause grace period
        if (IsWithinAutoPauseGracePeriod(pairHandler.UserData.UID))
            return true;

        bool isPrefPerm = pairHandler.HasStickyPermissions;

        // now check auto pause
        if (CheckForThreshold(config.AutoPausePlayersExceedingThresholds, config.TrisAutoPauseThresholdThousands * 1000L,
            triUsage, config.AutoPausePlayersWithPreferredPermissionsExceedingThresholds, isPrefPerm))
        {
            var message = $"Player {pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeded your configured triangle auto pause threshold and has been automatically paused\n" +
                $"{triUsage}/{config.TrisAutoPauseThresholdThousands * 1000} triangles";
            
            Mediator.Publish(new PerformanceNotificationMessage(
                $"{pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) automatically paused",
                message,
                pairHandler.UserData,
                true,
                pairHandler.PlayerName));

            Mediator.Publish(new EventMessage(new Event(pairHandler.PlayerName, pairHandler.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
                $"Exceeds triangle threshold: automatically paused ({triUsage}/{config.TrisAutoPauseThresholdThousands * 1000} triangles)")));

            Mediator.Publish(new PauseMessage(pairHandler.UserData));

            Logger.LogInformation("AUTO-PAUSE: Player {name} ({uid}) exceeded triangle threshold ({tris}/{limit})",
                pairHandler.PlayerName, pairHandler.UserData.AliasOrUID, triUsage, config.TrisAutoPauseThresholdThousands * 1000);

            RecordAutoPause(pairHandler.PlayerName, pairHandler.UserData, $"Triangle threshold exceeded: {triUsage}/{config.TrisAutoPauseThresholdThousands * 1000} triangles");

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
        return ComputeAndAutoPauseOnVRAMUsageThresholds(
            pairHandler,
            new CharacterDataPerformanceDataView(charaData),
            toDownloadFiles,
            commitMetrics);
    }

    internal bool ComputeAndAutoPauseOnVRAMUsageThresholds(
        IPairPerformanceSubject pairHandler,
        IPlayerPerformanceDataView dataView,
        List<DownloadFileTransfer> toDownloadFiles,
        bool commitMetrics = true)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairPerformanceVram);
        var config = _playerPerformanceConfigService.Current;

        if (!TryGetPlayerReplacements(dataView, out var playerReplacements))
        {
            if (commitMetrics)
            {
                pairHandler.LastAppliedApproximateVRAMBytes = 0;
                pairHandler.LastAppliedApproximateEffectiveVRAMBytes = 0;
            }

            return true;
        }

        var moddedTextureHashes = GetPlayerTextureHashes(dataView, playerReplacements);

        var pendingRawSizes = BuildDownloadRawSizeLookup(toDownloadFiles);
        var (vramUsage, effectiveVramUsage) = CalculateVramUsage(pairHandler, moddedTextureHashes, pendingRawSizes, allowDiskFallback: commitMetrics);

        if (commitMetrics)
        {
            pairHandler.LastAppliedApproximateVRAMBytes = vramUsage;
            pairHandler.LastAppliedApproximateEffectiveVRAMBytes = effectiveVramUsage;
        }

        Logger.LogDebug("{mode} VRAM usage for {p}", commitMetrics ? "Calculated" : "Estimated", pairHandler);

        // no warning of any kind on ignored pairs
        if (IsIgnoredPlayer(config, pairHandler))
            return true;

        // skip auto pause while the player is within their post-unpause grace period
        if (IsWithinAutoPauseGracePeriod(pairHandler.UserData.UID))
            return true;

        bool isPrefPerm = pairHandler.HasStickyPermissions;

        // now check auto pause
        if (CheckForThreshold(config.AutoPausePlayersExceedingThresholds, config.VRAMSizeAutoPauseThresholdMiB * 1024L * 1024L,
            vramUsage, config.AutoPausePlayersWithPreferredPermissionsExceedingThresholds, isPrefPerm))
        {
            var message = $"Player {pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeded your configured VRAM auto pause threshold and has been automatically paused\n" +
                $"{UiSharedService.ByteToString(vramUsage, addSuffix: true)}/{config.VRAMSizeAutoPauseThresholdMiB}MiB";

            Mediator.Publish(new PerformanceNotificationMessage(
                $"{pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) automatically paused",
                message,
                pairHandler.UserData,
                true,
                pairHandler.PlayerName));

            Mediator.Publish(new PauseMessage(pairHandler.UserData));

            Mediator.Publish(new EventMessage(new Event(pairHandler.PlayerName, pairHandler.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
                $"Exceeds VRAM threshold: automatically paused ({UiSharedService.ByteToString(vramUsage, addSuffix: true)}/{config.VRAMSizeAutoPauseThresholdMiB} MiB)")));

            Logger.LogInformation("AUTO-PAUSE: Player {name} ({uid}) exceeded VRAM threshold ({vram}/{limit} MiB)",
                pairHandler.PlayerName, pairHandler.UserData.AliasOrUID, UiSharedService.ByteToString(vramUsage, addSuffix: true), config.VRAMSizeAutoPauseThresholdMiB);

            RecordAutoPause(pairHandler.PlayerName, pairHandler.UserData, $"VRAM threshold exceeded: {UiSharedService.ByteToString(vramUsage, addSuffix: true)}/{config.VRAMSizeAutoPauseThresholdMiB} MiB");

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

    private static bool TryGetPlayerReplacements(IPlayerPerformanceDataView dataView, out IReadOnlyList<FileReplacementData> playerReplacements)
    {
        if (dataView.TryGetFileReplacements(API.Data.Enum.ObjectKind.Player, out var replacements)
            && replacements is not null)
        {
            playerReplacements = replacements;
            return true;
        }

        playerReplacements = Array.Empty<FileReplacementData>();
        return false;
    }

    private string[] GetPlayerTextureHashes(IPlayerPerformanceDataView dataView, IReadOnlyList<FileReplacementData> playerReplacements)
    {
        var dataHash = dataView.ReplacementSetCacheKey;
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

    private string[] GetPlayerModelHashes(IPlayerPerformanceDataView dataView, IReadOnlyList<FileReplacementData> playerReplacements)
    {
        var dataHash = dataView.ReplacementSetCacheKey;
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
            Logger.LogTrace(ex, "Failed to read size for preferred texture path {Path}", preferredPath);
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

    private static bool IsIgnoredPlayer(PlayerPerformanceConfig config, IPairPerformanceSubject pairHandler)
        => IsIgnoredPlayer(config.UIDsToIgnore, pairHandler);

    private static bool IsHeightIgnoredPlayer(PlayerPerformanceConfig config, IPairPerformanceSubject pairHandler)
        => IsIgnoredPlayer(config.HeightAutoPauseIgnoredUIDs, pairHandler);

    private void ClearHeightThresholdWarning(IPairPerformanceSubject pairHandler)
        => _heightThresholdWarnings.TryRemove(pairHandler.UserData.UID, out _);

    private static bool ShouldCheckHeightThresholds(PlayerPerformanceConfig config, IPairPerformanceSubject pairHandler)
        => ShouldWarnOnHeightThreshold(config, pairHandler)
            || config.AutoPausePlayersExceedingHeightThresholds;

    private bool TryEvaluateExceededHeightThreshold(
        PlayerPerformanceConfig config,
        CharacterData charaData,
        out PlayerHeightThresholdEvaluation evaluation)
        => _playerHeightThresholdService.TryEvaluate(
               charaData,
               config.HeightAutoPauseThresholdPercentV2,
               config.HeightAutoPauseUseFixedHeightThreshold,
               config.HeightAutoPauseFixedHeightCentimetersV2,
               out evaluation)
           && evaluation.ExceedsThreshold;

    private bool CanAutoPauseForHeightThreshold(PlayerPerformanceConfig config, IPairPerformanceSubject pairHandler)
        => config.AutoPausePlayersExceedingHeightThresholds
            && !IsWithinAutoPauseGracePeriod(pairHandler.UserData.UID)
            && ShouldCheckPreferredPermissionsThreshold(
                config.AutoPausePlayersWithPreferredPermissionsExceedingHeightThresholds,
                pairHandler.HasStickyPermissions);

    private void WarnOnHeightThresholdIfNeeded(PlayerPerformanceConfig config, IPairPerformanceSubject pairHandler, string details)
    {
        if (!ShouldWarnOnHeightThreshold(config, pairHandler)
            || !ShouldSendHeightWarning(pairHandler.UserData.UID))
        {
            return;
        }

        var warningMessage = $"Player {pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeded your configured height threshold\n{details}";

        Mediator.Publish(new PerformanceNotificationMessage(
            $"{pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeds height threshold",
            warningMessage,
            pairHandler.UserData,
            pairHandler.IsPaused,
            pairHandler.PlayerName));

        Mediator.Publish(new EventMessage(new Event(pairHandler.PlayerName, pairHandler.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
            $"Exceeds height threshold: {details}")));
    }

    private bool AutoPauseForHeightThreshold(PlayerPerformanceConfig config, IPairPerformanceSubject pairHandler, string details)
    {
        _warnedForHeightPlayers[pairHandler.UserData.UID] = true;
        if (pairHandler.IsPaused)
        {
            return false;
        }

        var message = $"Player {pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeded your configured height auto pause threshold and has been automatically paused\n" +
            details;

        if (config.NotifyOnHeightAutoPause)
        {
            Mediator.Publish(new PerformanceNotificationMessage(
                $"{pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) automatically paused",
                message,
                pairHandler.UserData,
                true,
                pairHandler.PlayerName));
        }

        Mediator.Publish(new PauseMessage(pairHandler.UserData));

        Mediator.Publish(new EventMessage(new Event(pairHandler.PlayerName, pairHandler.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
            $"Exceeds height threshold: automatically paused ({details})")));

        Logger.LogInformation("AUTO-PAUSE: Player {name} ({uid}) exceeded height threshold ({details})",
            pairHandler.PlayerName, pairHandler.UserData.AliasOrUID, details);

        RecordAutoPause(pairHandler.PlayerName, pairHandler.UserData, $"Height threshold exceeded: {details}");

        return false;
    }

    private static bool IsIgnoredPlayer(IReadOnlyList<string> uids, IPairPerformanceSubject pairHandler)
        => uids.Any(uid =>
            string.Equals(uid, pairHandler.UserData.Alias, StringComparison.Ordinal)
            || string.Equals(uid, pairHandler.UserData.UID, StringComparison.Ordinal));

    private static string FormatHeightPercent(float percent)
        => percent.ToString("0.#", CultureInfo.InvariantCulture);

    private static string FormatHeightCentimeters(float centimeters)
        => centimeters.ToString("0.#", CultureInfo.InvariantCulture);

    private static string FormatHeightThresholdDetails(PlayerHeightThresholdEvaluation evaluation, HeightThresholdUnit fixedHeightUnit)
    {
        var actualPercent = FormatHeightPercent(evaluation.PercentOfVanillaMax);
        var rootScaleSuffix = Math.Abs(evaluation.CustomizePlusRootHeightScale - 1f) > 0.0001f
            ? $" (C+ root scale {evaluation.CustomizePlusRootHeightScale.ToString("0.###", CultureInfo.InvariantCulture)}x)"
            : string.Empty;
        if (evaluation.UsesFixedHeightThreshold
            && evaluation.ActualCentimeters is { } actualCentimeters
            && evaluation.ThresholdCentimeters is { } thresholdCentimeters)
        {
            var actualHeight = HeightThresholdUnits.Format(actualCentimeters, fixedHeightUnit);
            var thresholdHeight = HeightThresholdUnits.Format(thresholdCentimeters, fixedHeightUnit);
            return $"{actualHeight}/{thresholdHeight} ({actualPercent}% of vanilla max height){rootScaleSuffix}";
        }

        var thresholdPercent = evaluation.ThresholdPercent.ToString(CultureInfo.InvariantCulture);
        if (evaluation.ActualCentimeters is { } actualHeightCentimeters
            && evaluation.ThresholdCentimeters is { } thresholdHeightCentimeters)
        {
            return $"{actualPercent}%/{thresholdPercent}% of vanilla max height ({FormatHeightCentimeters(actualHeightCentimeters)} cm/{FormatHeightCentimeters(thresholdHeightCentimeters)} cm){rootScaleSuffix}";
        }

        return $"{actualPercent}%/{thresholdPercent}% of vanilla max height{rootScaleSuffix}";
    }

    private bool ShouldSendHeightWarning(string uid)
    {
        if (_warnedForHeightPlayers.TryGetValue(uid, out var hadWarning) && hadWarning)
        {
            return false;
        }

        _warnedForHeightPlayers[uid] = true;
        return true;
    }

    private static bool CheckForThreshold(bool thresholdEnabled, long threshold, long value, bool checkForPrefPerm, bool isPrefPerm)
        => thresholdEnabled && threshold > 0 && threshold < value && ShouldCheckPreferredPermissionsThreshold(checkForPrefPerm, isPrefPerm);

    private static bool ShouldWarnOnHeightThreshold(PlayerPerformanceConfig config, IPairPerformanceSubject pairHandler)
        => config.WarnOnExceedingHeightThresholds
            && ShouldCheckPreferredPermissionsThreshold(
                config.WarnOnPreferredPermissionsExceedingHeightThresholds,
                pairHandler.HasStickyPermissions);

    private static bool ShouldCheckPreferredPermissionsThreshold(bool checkForPreferredPermissions, bool hasPreferredPermissions)
        => (checkForPreferredPermissions && hasPreferredPermissions) || !hasPreferredPermissions;

    private void RecordAutoPause(string name, UserData userData, string reason)
    {
        var config = _playerPerformanceConfigService.Current;
        var now = DateTime.UtcNow;

        config.AutoPauseHistory.Insert(0, new AutoPauseHistoryEntry(name, userData.AliasOrUID, reason, now));
        if (config.AutoPauseHistory.Count > 20)
        {
            config.AutoPauseHistory.RemoveAt(20);
        }

        if (config.AutoPauseExpirationHours > 0)
        {
            config.AutoPausedPlayers[userData.UID] = now.AddHours(config.AutoPauseExpirationHours);
        }

        _playerPerformanceConfigService.Save();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _bgTaskCts = new CancellationTokenSource();
        _bgTask = PeriodicExpirationCheckAsync(_bgTaskCts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_bgTaskCts != null)
        {
            await _bgTaskCts.CancelAsync().ConfigureAwait(false);
        }

        if (_bgTask != null)
        {
            await _bgTask.ConfigureAwait(false);
        }
    }

    private async Task PeriodicExpirationCheckAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
                ProcessExpirations();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error during periodic auto-pause expiration check");
            }
        }
    }

    private void ProcessExpirations()
    {
        var config = _playerPerformanceConfigService.Current;
        if (config.AutoPausedPlayers.Count == 0) return;

        var now = DateTime.UtcNow;
        var toUnpause = new List<string>();

        foreach (var (uid, expiration) in config.AutoPausedPlayers.ToList())
        {
            if (now >= expiration)
            {
                toUnpause.Add(uid);
            }
        }

        if (toUnpause.Count > 0)
        {
            foreach (var uid in toUnpause)
            {
                Logger.LogInformation("Auto-unpause - Expiration reached for UID {uid}. Sending UnpauseMessage.", uid);
                Mediator.Publish(new UnpauseMessage(new UserData(uid, Alias: null, IsAdmin: false, IsModerator: false, HasVanity: false, TextColorHex: null, TextGlowColorHex: null)));
                config.AutoPausedPlayers.Remove(uid);
            }
            _playerPerformanceConfigService.Save();
        }
    }

    protected override void Dispose(bool disposing)
    {
        _bgTaskCts?.Cancel();
        _bgTaskCts?.Dispose();
        base.Dispose(disposing);
    }
}
