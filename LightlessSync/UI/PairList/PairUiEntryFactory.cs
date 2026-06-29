using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.Models;
using Microsoft.Extensions.Logging;

namespace LightlessSync.UI.PairList;

public sealed class PairUiEntryFactory
{
    private readonly ILogger<PairUiEntryFactory> _logger;
    private readonly ServerConfigurationManager _serverConfigurationManager;

    internal PairUiEntryFactory(
        ILogger<PairUiEntryFactory> logger,
        ServerConfigurationManager serverConfigurationManager)
    {
        _logger = logger;
        _serverConfigurationManager = serverConfigurationManager;
    }

    internal IReadOnlyList<PairUiEntry> GetAllEntries(PairCollectionView snapshot, PairUiEntryBuildOptions options)
    {
        try
        {
            return BuildEntries(snapshot, options);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to build pair display entries.");
            return Array.Empty<PairUiEntry>();
        }
    }

    private IReadOnlyList<PairUiEntry> BuildEntries(PairCollectionView snapshot, PairUiEntryBuildOptions options)
    {
        var notes = _serverConfigurationManager.GetCurrentUidNotes();

        var entries = new List<PairUiEntry>(snapshot.PairsByUid.Count);
        foreach (var pair in snapshot.PairsByUid.Values)
        {
            var groups = snapshot.PairsWithGroups.TryGetValue(pair, out var value)
                ? value
                : Array.Empty<GroupFullInfoDto>();
            entries.Add(BuildUiEntry(pair, groups, notes, options));
        }

        return entries;
    }

    private PairUiEntry BuildUiEntry(
        Pair pair,
        IReadOnlyList<GroupFullInfoDto> groups,
        IReadOnlyDictionary<string, string> notes,
        PairUiEntryBuildOptions options)
    {
        var entry = new PairDisplayEntry(pair, groups);
        var userPair = pair.UserPair;
        var userData = pair.UserData;
        var uid = userData.UID;
        var runtimeState = pair.GetDisplayRuntimeState(options.IncludePerformanceMetrics, options.IncludeSoundActivity);

        var alias = userData.AliasOrUID;
        if (string.IsNullOrWhiteSpace(alias))
        {
            alias = uid;
        }

        var displayName = !string.IsNullOrWhiteSpace(runtimeState.PlayerName)
            ? runtimeState.PlayerName
            : alias;

        var note = notes.TryGetValue(uid, out var configuredNote) && !string.IsNullOrEmpty(configuredNote)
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

        return new PairUiEntry(
            entry,
            alias,
            displayName,
            note,
            isVisible,
            isOnline,
            pair.IsDirectlyPaired,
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
            runtimeState.RecentSoundActivity is { } soundActivity
                ? PairUiSoundActivity.From(soundActivity, uid, alias)
                : null);
    }
}

internal readonly record struct PairUiEntryBuildOptions(
    bool IncludePerformanceMetrics,
    bool IncludeSoundActivity);
