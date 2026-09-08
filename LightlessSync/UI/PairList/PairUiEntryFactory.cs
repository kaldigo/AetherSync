using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Services.Intoner;
using LightlessSync.UI.Models;
using Microsoft.Extensions.Logging;

namespace LightlessSync.UI.PairList;

public sealed class PairUiEntryFactory
{
    private readonly ILogger<PairUiEntryFactory> _logger;
    private readonly LocationShareService _locationShareService;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly PlayerPerformanceService _playerPerformanceService;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly IntonerLayoutUiService _intonerLayouts;

    internal PairUiEntryFactory(
        ILogger<PairUiEntryFactory> logger,
        LocationShareService locationShareService,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        PlayerPerformanceService playerPerformanceService,
        ServerConfigurationManager serverConfigurationManager,
        IntonerLayoutUiService intonerLayouts)
    {
        _logger = logger;
        _locationShareService = locationShareService;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _playerPerformanceService = playerPerformanceService;
        _serverConfigurationManager = serverConfigurationManager;
        _intonerLayouts = intonerLayouts;
    }

    internal IReadOnlyList<PairUiEntry> GetEntries(
        PairCollectionView snapshot,
        PairUiEntryBuildOptions options,
        Func<Pair, bool>? include = null)
    {
        try
        {
            return BuildEntries(snapshot, options, include);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to build pair display entries.");
            return Array.Empty<PairUiEntry>();
        }
    }

    private IReadOnlyList<PairUiEntry> BuildEntries(
        PairCollectionView snapshot,
        PairUiEntryBuildOptions options,
        Func<Pair, bool>? include)
    {
        IReadOnlyDictionary<string, string>? notes = options.IncludePairContext
            ? _serverConfigurationManager.GetCurrentUidNotes()
            : null;
        PlayerPerformanceConfig? performanceConfig = options.IncludeThresholdWarnings
            ? _playerPerformanceConfigService.Current
            : null;

        var entries = include is null
            ? new List<PairUiEntry>(snapshot.PairsByUid.Count)
            : [];
        foreach (var pair in snapshot.PairsByUid.Values)
        {
            if (include is not null && !include(pair))
            {
                continue;
            }

            var groups = options.IncludePairContext && snapshot.PairsWithGroups.TryGetValue(pair, out var value)
                ? value
                : Array.Empty<GroupFullInfoDto>();
            entries.Add(BuildUiEntry(pair, groups, notes, performanceConfig, options));
        }

        return entries;
    }

    private PairUiEntry BuildUiEntry(
        Pair pair,
        IReadOnlyList<GroupFullInfoDto> groups,
        IReadOnlyDictionary<string, string>? notes,
        PlayerPerformanceConfig? performanceConfig,
        PairUiEntryBuildOptions options)
    {
        var entry = new PairDisplayEntry(pair, groups);
        var userPair = pair.UserPair;
        var userData = pair.UserData;
        var uid = userData.UID;
        var runtimeState = pair.GetDisplayRuntimeState(options.IncludePerformanceMetrics, options.IncludeSoundActivity);
        var location = options.IncludePairContext
            ? PairUiLocation.From(_locationShareService.GetSnapshot(uid))
            : null;

        var alias = userData.AliasOrUID;
        if (string.IsNullOrWhiteSpace(alias))
        {
            alias = uid;
        }

        var displayName = !string.IsNullOrWhiteSpace(runtimeState.PlayerName)
            ? runtimeState.PlayerName
            : alias;

        var note = notes is not null
            && notes.TryGetValue(uid, out var configuredNote)
            && !string.IsNullOrEmpty(configuredNote)
            ? configuredNote
            : string.Empty;
        var ownPermissions = userPair.OwnPermissions;
        var otherPermissions = userPair.OtherPermissions;
        var ownPaused = ownPermissions.IsPaused();
        var otherPaused = otherPermissions.IsPaused();
        var maskAsOffline = otherPaused && !ownPaused;
        var isPaused = ownPaused;
        var isOnline = pair.IsOnline && !maskAsOffline;
        var isVisible = runtimeState.IsVisible && !maskAsOffline;

        var thresholdWarning = options.IncludeThresholdWarnings
            ? CreateThresholdWarning(uid, alias, ownPermissions.IsSticky(), runtimeState, performanceConfig!)
            : null;

        return new PairUiEntry(
            entry,
            alias,
            displayName,
            note,
            isVisible,
            isOnline,
            pair.IsDirectlyPaired,
            pair.IsTemporaryOnly,
            pair.IsOneSidedPair,
            pair.HasAnyConnection(),
            isPaused,
            ownPermissions,
            otherPermissions,
            userPair.IndividualPairStatus,
            runtimeState.LastAppliedDataBytes,
            runtimeState.LastAppliedDataTris,
            runtimeState.LastAppliedApproximateEffectiveTris,
            runtimeState.LastAppliedApproximateVramBytes,
            runtimeState.LastAppliedApproximateEffectiveVramBytes,
            thresholdWarning,
            runtimeState.RecentSoundActivity is { } soundActivity
                ? PairUiSoundActivity.From(soundActivity, uid, alias)
                : null,
            location,
            _intonerLayouts.GetPair(uid));
    }

    private PairUiThresholdWarning? CreateThresholdWarning(
        string uid,
        string aliasOrUid,
        bool hasPreferredPermissions,
        PairDisplayRuntimeState runtimeState,
        PlayerPerformanceConfig config)
    {
        var heightDetails = _playerPerformanceService.TryGetHeightThresholdWarning(uid, out var details)
            ? details
            : null;

        return PairUiThresholdWarning.Create(
            uid,
            aliasOrUid,
            hasPreferredPermissions,
            runtimeState.LastAppliedApproximateVramBytes,
            runtimeState.LastAppliedDataTris,
            heightDetails,
            config);
    }
}

internal readonly record struct PairUiEntryBuildOptions(
    bool IncludePerformanceMetrics,
    bool IncludeSoundActivity,
    bool IncludeThresholdWarnings,
    bool IncludePairContext = true);
