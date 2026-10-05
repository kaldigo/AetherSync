using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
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
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly PlayerHeightThresholdService _playerHeightThresholdService;
    private readonly TextureDownscaleService _textureDownscaleService;
    private readonly ConcurrentDictionary<string, bool> _warnedForPlayers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (long WarningLimit, bool WarningEnabled, bool Warn, bool Pause)> _activeTriangleThresholds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PlayerHeightThresholdDiagnostic> _heightThresholdDiagnostics = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _pendingHeightAutoPauseUntil = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _autoPauseGraceUntil = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string[]> _playerTextureHashesByDataHash = new(StringComparer.Ordinal);
    private readonly Lock _heightPolicySnapshotLock = new();

    private HeightThresholdPolicySnapshot _heightPolicySnapshot;
    private const int HeightAutoPauseRequestDeduplicationMs = 20_000;

    public PlayerPerformanceService(ILogger<PlayerPerformanceService> logger, LightlessMediator mediator,
        PlayerPerformanceConfigService playerPerformanceConfigService, FileCacheManager fileCacheManager,
        PlayerHeightThresholdService playerHeightThresholdService, TextureDownscaleService textureDownscaleService)
        : base(logger, mediator)
    {
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _playerHeightThresholdService = playerHeightThresholdService;
        _fileCacheManager = fileCacheManager;
        _textureDownscaleService = textureDownscaleService;
        _heightPolicySnapshot = HeightThresholdPolicySnapshot.Create(_playerPerformanceConfigService.Current);

        Mediator.Subscribe<UnpauseMessage>(this, msg => RemoveTrackedPlayer(msg.UserData.UID));
        Mediator.Subscribe<CyclePauseMessage>(this, msg => RemoveTrackedPlayer(msg.UserData.UID));
        Mediator.Subscribe<PairManuallyUnpausedMessage>(this, msg => RemoveTrackedPlayer(msg.UserData.UID));
        Mediator.Subscribe<SnoozeAutoPauseMessage>(this, msg => SnoozeAutoPause(msg.UserData, msg.Minutes));
        Mediator.Subscribe<AddPerformanceWhitelistMessage>(this, msg => AddPerformanceWhitelist(msg.UserData, msg.ThresholdKind));
        Mediator.Subscribe<PairRemovedMessage>(this, msg => RemoveHeightThresholdState(msg.UserData.UID));
        Mediator.Subscribe<PairRemovedMessage>(this, msg => _activeTriangleThresholds.TryRemove(msg.UserData.UID, out _));
        _playerPerformanceConfigService.ConfigSave += HandlePerformanceConfigChanged;
        _playerPerformanceConfigService.ConfigReload += HandlePerformanceConfigChanged;
    }

    private void RemoveTrackedPlayer(string uid)
    {
        _activeTriangleThresholds.TryRemove(uid, out _);
        _pendingHeightAutoPauseUntil.TryRemove(uid, out _);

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

    private void HandlePerformanceConfigChanged(object? sender, EventArgs args)
    {
        var nextSnapshot = HeightThresholdPolicySnapshot.Create(_playerPerformanceConfigService.Current);
        bool heightPolicyChanged;
        lock (_heightPolicySnapshotLock)
        {
            heightPolicyChanged = nextSnapshot != _heightPolicySnapshot;
            if (heightPolicyChanged)
            {
                _heightPolicySnapshot = nextSnapshot;
                _heightThresholdDiagnostics.Clear();
            }
        }

        Mediator.Publish(new PairPerformanceMetricsChangedMessage());
        if (heightPolicyChanged)
            Mediator.Publish(new HeightThresholdPolicyChangedMessage());
    }

    private bool IsAutoPauseSuppressed(string uid)
        => IsWithinAutoPauseSnooze(uid) || IsWithinAutoPauseGracePeriod(uid);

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

    private bool IsWithinAutoPauseSnooze(string uid)
        => TryGetAutoPauseSnooze(uid, out _);

    public bool TryGetAutoPauseSnooze(string uid, out DateTime untilUtc)
    {
        untilUtc = default;
        if (string.IsNullOrEmpty(uid))
        {
            return false;
        }

        if (!_playerPerformanceConfigService.Current.AutoPauseSnoozedUntil.TryGetValue(uid, out var until)
            || DateTime.UtcNow >= until)
        {
            return false;
        }

        untilUtc = until;
        return true;
    }

    public void SnoozeAutoPause(UserData userData, int? minutes = null)
    {
        var uid = userData.UID;
        if (string.IsNullOrEmpty(uid))
        {
            return;
        }

        var config = _playerPerformanceConfigService.Current;
        var duration = Math.Clamp(
            minutes ?? config.AutoPauseSnoozeDurationMinutes,
            AutoPauseSnoozeDisplay.MinimumMinutes,
            AutoPauseSnoozeDisplay.MaximumMinutes);
        config.AutoPauseSnoozedUntil[uid] = DateTime.UtcNow.AddMinutes(duration);
        config.AutoPausedPlayers.Remove(uid);
        _playerPerformanceConfigService.Save();

        _pendingHeightAutoPauseUntil.TryRemove(uid, out _);
        ClearHeightThresholdDiagnostic(uid);
        _warnedForPlayers.TryRemove(uid, out _);

        Logger.LogInformation("AUTO-PAUSE SNOOZE: Suppressing auto-pause for UID {uid} for {minutes} minute(s)", uid, duration);
        Mediator.Publish(new UnpauseMessage(userData));
    }

    public void AddPerformanceWhitelist(UserData userData, PerformanceThresholdKind thresholdKind)
    {
        var uid = userData.UID;
        if (string.IsNullOrEmpty(uid))
        {
            return;
        }

        var config = _playerPerformanceConfigService.Current;
        var whitelist = thresholdKind == PerformanceThresholdKind.Height
            ? config.HeightAutoPauseIgnoredUIDs
            : config.UIDsToIgnore;

        if (!whitelist.Contains(uid, StringComparer.Ordinal))
        {
            whitelist.Add(uid);
        }

        config.AutoPauseSnoozedUntil.Remove(uid);
        config.AutoPausedPlayers.Remove(uid);
        _playerPerformanceConfigService.Save();

        _pendingHeightAutoPauseUntil.TryRemove(uid, out _);
        ClearHeightThresholdDiagnostic(uid);
        _warnedForPlayers.TryRemove(uid, out _);

        Logger.LogInformation("PERFORMANCE WHITELIST: Added UID {uid} to the {kind} whitelist", uid, thresholdKind);
        Mediator.Publish(new UnpauseMessage(userData));
    }

    public void ClearAutoPauseSnooze(string uid)
    {
        if (string.IsNullOrEmpty(uid))
        {
            return;
        }

        if (_playerPerformanceConfigService.Current.AutoPauseSnoozedUntil.Remove(uid))
        {
            _playerPerformanceConfigService.Save();
        }
    }

    private readonly record struct CharacterDataPerformanceDataView(PlayerPerformanceService Service,
        CharacterData CharacterData) : IPlayerPerformanceDataView
    {
        public IReadOnlyList<string> PlayerTextureHashes => Service.GetPlayerTextureHashes(CharacterData);
    }

    private readonly record struct HeightThresholdPolicySnapshot(
        bool WarnOnExceeding,
        bool WarnOnPreferredPermissions,
        bool AutoPauseOnExceeding,
        bool AutoPausePreferredPermissions,
        int ThresholdPercent,
        bool UseFixedThreshold,
        int FixedThresholdCentimeters,
        HeightThresholdUnit FixedHeightUnit,
        string IgnoredUids)
    {
        public static HeightThresholdPolicySnapshot Create(PlayerPerformanceConfig config)
        {
            var ignoredUids = $"\u001F{string.Join(
                "\u001F",
                (config.HeightAutoPauseIgnoredUIDs ?? [])
                    .Where(static uid => !string.IsNullOrEmpty(uid))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(static uid => uid, StringComparer.Ordinal))}\u001F";
            return new HeightThresholdPolicySnapshot(
                config.WarnOnExceedingHeightThresholds,
                config.WarnOnPreferredPermissionsExceedingHeightThresholds,
                config.AutoPausePlayersExceedingHeightThresholds,
                config.AutoPausePlayersWithPreferredPermissionsExceedingHeightThresholds,
                config.HeightAutoPauseThresholdPercentV2,
                config.HeightAutoPauseUseFixedHeightThreshold,
                config.HeightAutoPauseFixedHeightCentimetersV2,
                config.HeightAutoPauseFixedHeightUnit,
                ignoredUids);
        }

        public bool ShouldCheck(IPairPerformanceSubject pairHandler)
            => ShouldWarn(pairHandler) || AutoPauseOnExceeding;

        public bool ShouldWarn(IPairPerformanceSubject pairHandler)
            => WarnOnExceeding
                && (!pairHandler.HasStickyPermissions || WarnOnPreferredPermissions);

        public bool CanAutoPause(IPairPerformanceSubject pairHandler)
            => AutoPauseOnExceeding
                && (!pairHandler.HasStickyPermissions || AutoPausePreferredPermissions);

        public bool IsIgnored(IPairPerformanceSubject pairHandler)
            => ContainsIgnoredUid(pairHandler.UserData.Alias)
                || ContainsIgnoredUid(pairHandler.UserData.UID);

        private bool ContainsIgnoredUid(string? uid)
            => !string.IsNullOrEmpty(uid)
                && IgnoredUids.Contains($"\u001F{uid}\u001F", StringComparison.Ordinal);
    }

    private HeightThresholdPolicySnapshot CaptureHeightThresholdPolicy()
    {
        lock (_heightPolicySnapshotLock)
        {
            return _heightPolicySnapshot;
        }
    }

    internal PlayerPerformanceCheckResult EvaluatePerformanceThresholds(IPairPerformanceSubject pairHandler,
        IPlayerPerformanceDataView dataView, CancellationToken cancellationToken,
        IReadOnlyDictionary<(string GamePath, string? Hash), string>? resolvedPaths = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var config = _playerPerformanceConfigService.Current;
        var (vramUsage, effectiveVramUsage) = MeasureVramUsage(pairHandler, dataView, [], true, resolvedPaths);
        cancellationToken.ThrowIfCancellationRequested();
        if (!ApplyVramAutoPauseThreshold(pairHandler, vramUsage))
        {
            return new PlayerPerformanceCheckResult(false,
                new PlayerPerformanceMeasurement(vramUsage, effectiveVramUsage));
        }

        var measurement = new PlayerPerformanceMeasurement(vramUsage, effectiveVramUsage);
        if (IsIgnoredPlayer(config, pairHandler))
            return new PlayerPerformanceCheckResult(true, measurement);

        bool isPrefPerm = pairHandler.HasStickyPermissions;

        bool exceedsVram = CheckForThreshold(config.WarnOnExceedingThresholds, config.VRAMSizeWarningThresholdMiB * 1024L * 1024L,
            vramUsage, config.WarnOnPreferredPermissionsExceedingThresholds, isPrefPerm);

        if (_warnedForPlayers.TryGetValue(pairHandler.UserData.UID, out bool hadWarning) && hadWarning)
        {
            _warnedForPlayers[pairHandler.UserData.UID] = exceedsVram;
            return new PlayerPerformanceCheckResult(true, measurement);
        }

        _warnedForPlayers[pairHandler.UserData.UID] = exceedsVram;

        if (exceedsVram)
        {
            Mediator.Publish(new EventMessage(new Event(pairHandler.PlayerName, pairHandler.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
                $"Exceeds VRAM threshold: ({UiSharedService.ByteToString(vramUsage, addSuffix: true)}/{config.VRAMSizeWarningThresholdMiB} MiB)")));
        }

        if (exceedsVram)
        {
            string warningText = $"Player {pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeds your configured VRAM warning threshold\n" +
                $"{UiSharedService.ByteToString(vramUsage, true)}/{config.VRAMSizeWarningThresholdMiB} MiB";

            Mediator.Publish(new PerformanceNotificationMessage(
                $"{pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeds performance threshold(s)",
                warningText,
                pairHandler.UserData,
                pairHandler.IsPaused,
                pairHandler.PlayerName));
        }

        return new PlayerPerformanceCheckResult(true, measurement);
    }

    internal PlayerPerformanceCheckResult EvaluatePerformanceThresholds(IPairPerformanceSubject pairHandler,
        CharacterData characterData, CancellationToken cancellationToken)
    {
        return EvaluatePerformanceThresholds(pairHandler, new CharacterDataPerformanceDataView(this, characterData),
            cancellationToken);
    }

    internal PlayerPerformanceCheckResult EvaluatePerformanceThresholds(IPairPerformanceSubject pairHandler,
        CharacterData characterData, IReadOnlyDictionary<(string GamePath, string? Hash), string> resolvedPaths,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resolvedPaths);
        return EvaluatePerformanceThresholds(pairHandler, new CharacterDataPerformanceDataView(this, characterData),
            cancellationToken, resolvedPaths);
    }

    internal async Task<HeightThresholdCheckOutcome> CheckHeightUsageThresholdsAsync(
        IPairPerformanceSubject pairHandler,
        CharacterData charaData,
        CancellationToken cancellationToken)
    {
        var uid = pairHandler.UserData.UID;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var policy = CaptureHeightThresholdPolicy();
            HeightThresholdCheckOutcome outcome;
            if (!policy.ShouldCheck(pairHandler) || policy.IsIgnored(pairHandler))
            {
                outcome = CommitHeightThresholdCheck(
                    pairHandler,
                    policy,
                    inputFingerprint: null,
                    cancellationToken,
                    () =>
                    {
                        ClearHeightThresholdDiagnostic(uid);
                        return true;
                    });
            }
            else
            {
                var result = await _playerHeightThresholdService.EvaluateAsync(
                        charaData,
                        policy.ThresholdPercent,
                        policy.UseFixedThreshold,
                        policy.FixedThresholdCentimeters,
                        cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                outcome = CommitHeightThresholdCheck(
                    pairHandler,
                    policy,
                    result.InputFingerprint,
                    cancellationToken,
                    () => ApplyHeightThresholdResult(pairHandler, policy, result));
            }

            if (outcome == HeightThresholdCheckOutcome.PolicyChanged)
            {
                continue;
            }

            return outcome;
        }
    }

    private HeightThresholdCheckOutcome CommitHeightThresholdCheck(
        IPairPerformanceSubject pairHandler,
        HeightThresholdPolicySnapshot policy,
        string? inputFingerprint,
        CancellationToken cancellationToken,
        Func<bool> commit)
    {
        lock (_heightPolicySnapshotLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!pairHandler.IsCurrentHeightThresholdState(inputFingerprint))
            {
                return HeightThresholdCheckOutcome.Obsolete;
            }

            if (policy != _heightPolicySnapshot)
            {
                return HeightThresholdCheckOutcome.PolicyChanged;
            }

            return commit()
                ? HeightThresholdCheckOutcome.Allowed
                : HeightThresholdCheckOutcome.Blocked;
        }
    }

    private bool ApplyHeightThresholdResult(
        IPairPerformanceSubject pairHandler,
        HeightThresholdPolicySnapshot policy,
        PlayerHeightThresholdResult result)
    {
        var uid = pairHandler.UserData.UID;
        if (result.Status == PlayerHeightThresholdStatus.Unavailable)
        {
            var shouldLog = !_heightThresholdDiagnostics.TryGetValue(uid, out var previousDiagnostic)
                || previousDiagnostic.Status != PlayerHeightThresholdStatus.Unavailable
                || previousDiagnostic.UnavailableReason != result.UnavailableReason;

            SetHeightThresholdDiagnostic(
                uid,
                result,
                PlayerHeightThresholdDisposition.EvaluationUnavailable,
                string.Empty);

            if (shouldLog)
            {
                Logger.LogDebug(
                    "Unable to evaluate height threshold for {name} ({uid}): {reason}",
                    pairHandler.PlayerName,
                    uid,
                    result.UnavailableReason);
            }

            return true;
        }

        var details = FormatHeightThresholdDetails(result.Evaluation, policy.FixedHeightUnit);
        if (result.Status == PlayerHeightThresholdStatus.WithinThreshold)
        {
            SetHeightThresholdDiagnostic(uid, result, PlayerHeightThresholdDisposition.WithinThreshold, details);
            return true;
        }

        var hadWarning = _heightThresholdDiagnostics.TryGetValue(uid, out var previous)
            && previous.Status == PlayerHeightThresholdStatus.Exceeded;
        var skipDisposition = GetHeightAutoPauseSkipDisposition(policy, pairHandler);
        if (skipDisposition is { } disposition)
        {
            SetHeightThresholdDiagnostic(uid, result, disposition, details);
            WarnOnHeightThresholdIfNeeded(policy, pairHandler, details, hadWarning);
            return true;
        }

        var autoPauseDisposition = AutoPauseForHeightThreshold(pairHandler, details);
        SetHeightThresholdDiagnostic(uid, result, autoPauseDisposition, details);
        return false;
    }

    private void SetHeightThresholdDiagnostic(
        string uid,
        PlayerHeightThresholdResult result,
        PlayerHeightThresholdDisposition disposition,
        string details)
    {
        var hadWarning = _heightThresholdDiagnostics.TryGetValue(uid, out var previous)
            && previous.Status == PlayerHeightThresholdStatus.Exceeded;
        var diagnostic = new PlayerHeightThresholdDiagnostic(
            result.Status,
            result.UnavailableReason,
            disposition,
            details,
            DateTime.UtcNow,
            result.InputFingerprint);
        _heightThresholdDiagnostics[uid] = diagnostic;

        var hasWarning = diagnostic.Status == PlayerHeightThresholdStatus.Exceeded;
        if (hadWarning != hasWarning
            || (hasWarning && !string.Equals(previous.Details, details, StringComparison.Ordinal)))
        {
            Mediator.Publish(new PairPerformanceMetricsChangedMessage());
        }
    }

    public bool TryGetHeightThresholdWarning(string uid, out string details)
    {
        if (_heightThresholdDiagnostics.TryGetValue(uid, out var diagnostic)
            && diagnostic.Status == PlayerHeightThresholdStatus.Exceeded)
        {
            details = diagnostic.Details;
            return true;
        }

        details = string.Empty;
        return false;
    }

    internal PlayerHeightThresholdDiagnostic? GetHeightThresholdDiagnostic(string uid)
        => _heightThresholdDiagnostics.TryGetValue(uid, out var diagnostic) ? diagnostic : null;

    internal void RemoveHeightThresholdState(string uid)
    {
        if (string.IsNullOrEmpty(uid))
        {
            return;
        }

        bool warningRemoved;
        lock (_heightPolicySnapshotLock)
        {
            warningRemoved = _heightThresholdDiagnostics.TryRemove(uid, out var diagnostic)
                && diagnostic.Status == PlayerHeightThresholdStatus.Exceeded;
        }

        _pendingHeightAutoPauseUntil.TryRemove(uid, out _);
        _autoPauseGraceUntil.TryRemove(uid, out _);
        ClearAutoPauseSnooze(uid);
        if (warningRemoved)
        {
            Mediator.Publish(new PairPerformanceMetricsChangedMessage());
        }
    }

    private void ClearHeightThresholdDiagnostic(string uid)
    {
        if (_heightThresholdDiagnostics.TryRemove(uid, out var diagnostic)
            && diagnostic.Status == PlayerHeightThresholdStatus.Exceeded)
        {
            Mediator.Publish(new PairPerformanceMetricsChangedMessage());
        }
    }

    internal void CheckActiveTriangleUsageThresholds(IPairPerformanceSubject pairHandler, long? activeTriangles)
    {
        if (activeTriangles is not >= 0 || pairHandler.IsPaused)
            return;

        PlayerPerformanceConfig config = _playerPerformanceConfigService.Current;
        bool ignored = IsIgnoredPlayer(config, pairHandler);
        long warningLimit = config.TrisWarningThresholdThousands * 1000L;
        bool warningEnabled = !ignored && config.WarnOnExceedingThresholds && warningLimit > 0
            && (!pairHandler.HasStickyPermissions || config.WarnOnPreferredPermissionsExceedingThresholds);
        bool warn = warningEnabled && activeTriangles.Value > warningLimit;
        bool pause = !ignored && !IsAutoPauseSuppressed(pairHandler.UserData.UID)
            && CheckForThreshold(config.AutoPausePlayersExceedingThresholds,
                config.TrisAutoPauseThresholdThousands * 1000L, activeTriangles.Value,
                config.AutoPausePlayersWithPreferredPermissionsExceedingThresholds, pairHandler.HasStickyPermissions);

        _activeTriangleThresholds.TryGetValue(pairHandler.UserData.UID, out var previous);
        bool alreadyWarned = previous.Warn && previous.WarningLimit == warningLimit
            && previous.WarningEnabled == warningEnabled;
        var next = (warningLimit, warningEnabled, alreadyWarned || warn, pause);
        if (previous == next)
            return;

        _activeTriangleThresholds[pairHandler.UserData.UID] = next;
        if (pause && !previous.Pause && !ApplyTriangleAutoPauseThreshold(pairHandler, activeTriangles.Value))
            return;

        if (!warn || alreadyWarned || pause)
            return;

        string details = $"{activeTriangles.Value}/{config.TrisWarningThresholdThousands * 1000L} active triangles";
        Mediator.Publish(new EventMessage(new Event(pairHandler.PlayerName, pairHandler.UserData, nameof(PlayerPerformanceService),
            EventSeverity.Warning, $"Exceeds triangle threshold: {details}")));
        Mediator.Publish(new PerformanceNotificationMessage(
            $"{pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeds triangle threshold",
            $"Player {pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeds your configured triangle warning threshold\n{details}",
            pairHandler.UserData, false, pairHandler.PlayerName));
    }

    private bool ApplyTriangleAutoPauseThreshold(IPairPerformanceSubject pairHandler, long triUsage)
    {
        var config = _playerPerformanceConfigService.Current;
        // no warning of any kind on ignored pairs
        if (IsIgnoredPlayer(config, pairHandler))
            return true;

        // skip auto pause while the player is snoozed or within their post-unpause grace period
        if (IsAutoPauseSuppressed(pairHandler.UserData.UID))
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
            new CharacterDataPerformanceDataView(this, charaData),
            toDownloadFiles,
            commitMetrics);
    }

    internal bool ComputeAndAutoPauseOnVRAMUsageThresholds(
        IPairPerformanceSubject pairHandler,
        IPlayerPerformanceDataView dataView,
        List<DownloadFileTransfer> toDownloadFiles,
        bool commitMetrics = true)
    {
        var (vramUsage, effectiveVramUsage) = MeasureVramUsage(pairHandler, dataView, toDownloadFiles, commitMetrics);

        if (commitMetrics)
        {
            pairHandler.LastAppliedApproximateVRAMBytes = vramUsage;
            pairHandler.LastAppliedApproximateEffectiveVRAMBytes = effectiveVramUsage;
        }

        Logger.LogDebug("{mode} VRAM usage for {p}", commitMetrics ? "Calculated" : "Estimated", pairHandler);
        return ApplyVramAutoPauseThreshold(pairHandler, vramUsage);
    }

    private (long Original, long Effective) MeasureVramUsage(IPairPerformanceSubject pairHandler,
        IPlayerPerformanceDataView dataView, List<DownloadFileTransfer> toDownloadFiles, bool allowDiskFallback,
        IReadOnlyDictionary<(string GamePath, string? Hash), string>? resolvedPaths = null)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairPerformanceVram);
        IReadOnlyList<string> moddedTextureHashes = dataView.PlayerTextureHashes;
        if (moddedTextureHashes.Count == 0)
        {
            return (0, 0);
        }

        var pendingRawSizes = BuildDownloadRawSizeLookup(toDownloadFiles);
        var resolvedSizes = allowDiskFallback && resolvedPaths is not null
            ? GetResolvedTextureSizes(moddedTextureHashes, resolvedPaths) : null;
        return CalculateVramUsage(pairHandler, moddedTextureHashes, pendingRawSizes, allowDiskFallback, resolvedSizes);
    }

    private bool ApplyVramAutoPauseThreshold(IPairPerformanceSubject pairHandler, long vramUsage)
    {
        var config = _playerPerformanceConfigService.Current;
        // no warning of any kind on ignored pairs
        if (IsIgnoredPlayer(config, pairHandler))
            return true;

        // skip auto pause while the player is snoozed or within their post-unpause grace period
        if (IsAutoPauseSuppressed(pairHandler.UserData.UID))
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

    private string[] GetPlayerTextureHashes(CharacterData characterData)
    {
        if (!characterData.FileReplacements.TryGetValue(API.Data.Enum.ObjectKind.Player, out var playerReplacements))
        {
            return [];
        }

        var dataHash = TryGetDataHash(characterData);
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

    private (long Original, long Effective) CalculateVramUsage(
        IPairPerformanceSubject pairHandler,
        IReadOnlyList<string> textureHashes,
        IReadOnlyDictionary<string, long> pendingRawSizes,
        bool allowDiskFallback,
        IReadOnlyDictionary<string, long>? resolvedSizes)
    {
        long originalTotal = 0;
        long effectiveTotal = 0;

        foreach (var hash in textureHashes)
        {
            var (fileSize, effectiveSize) = ResolveTextureSizeMetrics(
                pairHandler,
                hash,
                pendingRawSizes,
                allowDiskFallback,
                resolvedSizes);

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
        bool allowDiskFallback,
        IReadOnlyDictionary<string, long>? resolvedSizes)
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

        FileCacheEntity? fileEntry = null;
        if (originalSize <= 0)
        {
            fileEntry = _fileCacheManager.GetFileCacheByHash(hash);
            if (fileEntry is not null && fileEntry.Size > 0)
                originalSize = fileEntry.Size.Value;
        }

        if (originalSize <= 0 && allowDiskFallback && fileEntry is not null)
        {
            FileInfo info = new(fileEntry.ResolvedFilepath);
            if (info.Exists)
            {
                originalSize = info.Length;
                _fileCacheManager.UpdateSizeInfo(hash, original: originalSize);
            }
        }

        if (originalSize <= 0)
        {
            return (0, 0);
        }

        long effectiveSize = originalSize;
        if (allowDiskFallback && !pairHandler.ShouldUseOriginalTexture(hash))
        {
            if (resolvedSizes is not null)
            {
                if (resolvedSizes.TryGetValue(hash, out long resolvedSize) && resolvedSize > 0)
                    effectiveSize = resolvedSize;
            }
            else
            {
                fileEntry ??= _fileCacheManager.GetFileCacheByHash(hash);
                if (fileEntry is not null)
                    effectiveSize = _textureDownscaleService.GetEffectiveSize(hash, fileEntry, originalSize);
            }
        }
        return (originalSize, effectiveSize);
    }

    private Dictionary<string, long> GetResolvedTextureSizes(
        IReadOnlyList<string> textureHashes,
        IReadOnlyDictionary<(string GamePath, string? Hash), string> resolvedPaths)
    {
        Dictionary<string, long> sizes = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, long> pathSizes = new(StringComparer.Ordinal);
        foreach (string hash in textureHashes)
            sizes[hash] = 0;

        foreach (var (key, path) in resolvedPaths)
        {
            if (string.IsNullOrWhiteSpace(key.Hash) || !AssetPathClassifier.IsTexturePath(key.GamePath)
                || string.IsNullOrWhiteSpace(path) || !sizes.TryGetValue(key.Hash, out long current))
                continue;

            if (!pathSizes.TryGetValue(path, out long length))
            {
                try
                {
                    FileInfo info = new(path);
                    length = info.Exists ? info.Length : 0;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.LogTrace(ex, "Failed to read resolved texture size for {Hash}", key.Hash);
                }
                pathSizes[path] = length;
            }

            if (length > 0)
            {
                sizes[key.Hash] = Math.Max(current, length);
            }
        }

        return sizes;
    }

    private static bool IsIgnoredPlayer(PlayerPerformanceConfig config, IPairPerformanceSubject pairHandler)
        => IsIgnoredPlayer(config.UIDsToIgnore, pairHandler);

    private PlayerHeightThresholdDisposition? GetHeightAutoPauseSkipDisposition(
        HeightThresholdPolicySnapshot policy,
        IPairPerformanceSubject pairHandler)
    {
        if (!policy.AutoPauseOnExceeding)
        {
            return PlayerHeightThresholdDisposition.WarningOnly;
        }

        if (!policy.CanAutoPause(pairHandler))
        {
            return PlayerHeightThresholdDisposition.PreferredPermissionsExcluded;
        }

        if (IsWithinAutoPauseSnooze(pairHandler.UserData.UID))
        {
            return PlayerHeightThresholdDisposition.AutoPauseSnoozed;
        }

        return IsWithinAutoPauseGracePeriod(pairHandler.UserData.UID)
            ? PlayerHeightThresholdDisposition.AutoPauseGracePeriod
            : null;
    }

    private void WarnOnHeightThresholdIfNeeded(
        HeightThresholdPolicySnapshot policy,
        IPairPerformanceSubject pairHandler,
        string details,
        bool hadWarning)
    {
        if (!policy.ShouldWarn(pairHandler)
            || hadWarning)
        {
            return;
        }

        var warningMessage = $"Player {pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeded your configured height threshold\n{details}";

        Mediator.Publish(new PerformanceNotificationMessage(
            $"{pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeds height threshold",
            warningMessage,
            pairHandler.UserData,
            pairHandler.IsPaused,
            pairHandler.PlayerName,
            PerformanceThresholdKind.Height));

        Mediator.Publish(new EventMessage(new Event(pairHandler.PlayerName, pairHandler.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
            $"Exceeds height threshold: {details}")));
    }

    private PlayerHeightThresholdDisposition AutoPauseForHeightThreshold(IPairPerformanceSubject pairHandler, string details)
    {
        var disposition = TryBeginHeightAutoPause(pairHandler);
        if (disposition != PlayerHeightThresholdDisposition.AutoPauseRequested)
        {
            return disposition;
        }

        var message = $"Player {pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) exceeded your configured height auto pause threshold and has been automatically paused\n" +
            details;

        if (_playerPerformanceConfigService.Current.NotifyOnHeightAutoPause)
        {
            Mediator.Publish(new PerformanceNotificationMessage(
                $"{pairHandler.PlayerName} ({pairHandler.UserData.AliasOrUID}) automatically paused",
                message,
                pairHandler.UserData,
                true,
                pairHandler.PlayerName,
                PerformanceThresholdKind.Height));
        }

        Mediator.Publish(new PauseMessage(pairHandler.UserData));

        Mediator.Publish(new EventMessage(new Event(pairHandler.PlayerName, pairHandler.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
            $"Exceeds height threshold: automatically paused ({details})")));

        Logger.LogInformation("AUTO-PAUSE: Player {name} ({uid}) exceeded height threshold ({details})",
            pairHandler.PlayerName, pairHandler.UserData.AliasOrUID, details);

        RecordAutoPause(pairHandler.PlayerName, pairHandler.UserData, $"Height threshold exceeded: {details}");

        return PlayerHeightThresholdDisposition.AutoPauseRequested;
    }

    private PlayerHeightThresholdDisposition TryBeginHeightAutoPause(IPairPerformanceSubject pairHandler)
    {
        if (pairHandler.IsPaused)
        {
            return PlayerHeightThresholdDisposition.AlreadyPaused;
        }

        var uid = pairHandler.UserData.UID;
        var now = Environment.TickCount64;
        var nextExpiry = now + HeightAutoPauseRequestDeduplicationMs;
        while (true)
        {
            if (!_pendingHeightAutoPauseUntil.TryGetValue(uid, out var currentExpiry))
            {
                if (_pendingHeightAutoPauseUntil.TryAdd(uid, nextExpiry))
                {
                    return PlayerHeightThresholdDisposition.AutoPauseRequested;
                }

                continue;
            }

            if (now < currentExpiry)
            {
                return PlayerHeightThresholdDisposition.AutoPausePending;
            }

            if (_pendingHeightAutoPauseUntil.TryUpdate(uid, nextExpiry, currentExpiry))
            {
                return PlayerHeightThresholdDisposition.AutoPauseRequested;
            }
        }
    }

    private static bool IsIgnoredPlayer(IReadOnlyList<string> uids, IPairPerformanceSubject pairHandler)
        => uids.Any(uid =>
            string.Equals(uid, pairHandler.UserData.Alias, StringComparison.Ordinal)
            || string.Equals(uid, pairHandler.UserData.UID, StringComparison.Ordinal));

    private static string FormatHeightPercent(float percent)
        => percent.ToString("0.#", CultureInfo.InvariantCulture);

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
        return $"{actualPercent}%/{thresholdPercent}% of vanilla max height{rootScaleSuffix}";
    }

    private static bool CheckForThreshold(bool thresholdEnabled, long threshold, long value, bool checkForPrefPerm, bool isPrefPerm)
        => thresholdEnabled && threshold > 0 && threshold < value && ShouldCheckPreferredPermissionsThreshold(checkForPrefPerm, isPrefPerm);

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
        ProcessSnoozeExpirations();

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

    private void ProcessSnoozeExpirations()
    {
        var config = _playerPerformanceConfigService.Current;
        if (config.AutoPauseSnoozedUntil.Count == 0) return;

        var now = DateTime.UtcNow;
        var expired = config.AutoPauseSnoozedUntil
            .Where(entry => now >= entry.Value)
            .Select(entry => entry.Key)
            .ToList();

        if (expired.Count == 0) return;

        foreach (var uid in expired)
        {
            Logger.LogInformation("AUTO-PAUSE SNOOZE: Expired for UID {uid}", uid);
            config.AutoPauseSnoozedUntil.Remove(uid);
        }

        _playerPerformanceConfigService.Save();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _playerPerformanceConfigService.ConfigSave -= HandlePerformanceConfigChanged;
            _playerPerformanceConfigService.ConfigReload -= HandlePerformanceConfigChanged;
        }

        _bgTaskCts?.Cancel();
        _bgTaskCts?.Dispose();
        base.Dispose(disposing);
    }
}

internal readonly record struct PlayerHeightThresholdDiagnostic(
    PlayerHeightThresholdStatus Status,
    PlayerHeightUnavailableReason UnavailableReason,
    PlayerHeightThresholdDisposition Disposition,
    string Details,
    DateTime EvaluatedAtUtc,
    string InputFingerprint);

internal enum HeightThresholdCheckOutcome
{
    Allowed,
    Blocked,
    Obsolete,
    PolicyChanged,
}

internal enum PlayerHeightThresholdDisposition
{
    WithinThreshold,
    EvaluationUnavailable,
    WarningOnly,
    PreferredPermissionsExcluded,
    AutoPauseGracePeriod,
    AutoPauseSnoozed,
    AutoPauseRequested,
    AlreadyPaused,
    AutoPausePending,
}
