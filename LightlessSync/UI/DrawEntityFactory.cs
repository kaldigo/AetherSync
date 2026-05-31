using System.Collections.Immutable;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.Components;
using LightlessSync.UI.Handlers;
using LightlessSync.UI.Models;
using LightlessSync.UI.Services;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using LightlessSync.Interop.Ipc;

namespace LightlessSync.UI;

public class DrawEntityFactory
{
    private readonly ILogger<DrawEntityFactory> _logger;
    private readonly ApiController _apiController;
    private readonly LightlessMediator _mediator;
    private readonly SelectPairForTagUi _selectPairForTagUi;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly LightlessConfigService _configService;
    private readonly UiSharedService _uiSharedService;
    private readonly BlacklistService _blacklistService;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly LocationShareService _locationShareService;
    private readonly CharaDataManager _charaDataManager;
    private readonly PairOptimizationService _pairOptimizationService;
    private readonly SelectTagForPairUi _selectTagForPairUi;
    private readonly RenamePairTagUi _renamePairTagUi;
    private readonly SelectTagForSyncshellUi _selectTagForSyncshellUi;
    private readonly RenameSyncshellTagUi _renameSyncshellTagUi;
    private readonly SelectSyncshellForTagUi _selectSyncshellForTagUi;
    private readonly TagHandler _tagHandler;
    private readonly IdDisplayHandler _uidDisplayHandler;
    private readonly PairUiService _pairUiService;
    private readonly IpcCallerLifestream _lifestreamIpc;

    internal DrawEntityFactory(
        ILogger<DrawEntityFactory> logger,
        ApiController apiController,
        IdDisplayHandler uidDisplayHandler,
        SelectTagForPairUi selectTagForPairUi,
        RenamePairTagUi renamePairTagUi,
        LightlessMediator mediator,
        TagHandler tagHandler,
        SelectPairForTagUi selectPairForTagUi,
        ServerConfigurationManager serverConfigurationManager,
        LightlessConfigService configService,
        UiSharedService uiSharedService,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        LocationShareService locationShareService,
        CharaDataManager charaDataManager,
        PairOptimizationService pairOptimizationService,
        SelectTagForSyncshellUi selectTagForSyncshellUi,
        RenameSyncshellTagUi renameSyncshellTagUi,
        SelectSyncshellForTagUi selectSyncshellForTagUi,
        PairUiService pairUiService,
        IpcCallerLifestream lifestreamIpc,
        BlacklistService blacklistService)
    {
        _logger = logger;
        _apiController = apiController;
        _uidDisplayHandler = uidDisplayHandler;
        _selectTagForPairUi = selectTagForPairUi;
        _renamePairTagUi = renamePairTagUi;
        _mediator = mediator;
        _tagHandler = tagHandler;
        _selectPairForTagUi = selectPairForTagUi;
        _serverConfigurationManager = serverConfigurationManager;
        _configService = configService;
        _uiSharedService = uiSharedService;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _locationShareService = locationShareService;
        _charaDataManager = charaDataManager;
        _pairOptimizationService = pairOptimizationService;
        _selectTagForSyncshellUi = selectTagForSyncshellUi;
        _renameSyncshellTagUi = renameSyncshellTagUi;
        _selectSyncshellForTagUi = selectSyncshellForTagUi;
        _pairUiService = pairUiService;
        _lifestreamIpc = lifestreamIpc;
        _blacklistService = blacklistService;
    }

    public DrawFolderGroup CreateGroupFolder(
        string id,
        GroupFullInfoDto groupFullInfo,
        IEnumerable<PairUiEntry> drawEntries,
        IEnumerable<PairUiEntry> allEntries)
    {
        var drawPairs = drawEntries
            .Select(entry => CreateDrawPair($"{id}:{entry.DisplayEntry.Ident.UserId}", entry, groupFullInfo))
            .Where(draw => draw is not null)
            .Cast<DrawUserPair>()
            .ToImmutableList();

        var allPairs = allEntries.ToImmutableList();

        return new DrawFolderGroup(
            id,
            groupFullInfo,
            _apiController,
            drawPairs,
            allPairs,
            _tagHandler,
            _uidDisplayHandler,
            _mediator,
            _uiSharedService,
            _selectTagForSyncshellUi);
    }

    public DrawFolderTag CreateTagFolder(
        string tag,
        IEnumerable<PairUiEntry> drawEntries,
        IEnumerable<PairUiEntry> allEntries)
    {
        var drawPairs = drawEntries
            .Select(entry => CreateDrawPair($"{tag}:{entry.DisplayEntry.Ident.UserId}", entry))
            .Where(draw => draw is not null)
            .Cast<DrawUserPair>()
            .ToImmutableList();

        var allPairs = allEntries.ToImmutableList();

        return new DrawFolderTag(
            tag,
            drawPairs,
            allPairs,
            _tagHandler,
            _apiController,
            _selectPairForTagUi,
            _renamePairTagUi,
            _uiSharedService,
            _serverConfigurationManager,
            _configService,
            _mediator);
    }

    public DrawUserPair? CreateDrawPair(
        string id,
        PairUiEntry entry,
        GroupFullInfoDto? currentGroup = null)
    {
        var pair = entry.DisplayEntry.Pair;

        return new DrawUserPair(
            id,
            entry,
            pair,
            currentGroup,
            _apiController,
            _uidDisplayHandler,
            _mediator,
            _selectTagForPairUi,
            _serverConfigurationManager,
            _uiSharedService,
            _playerPerformanceConfigService,
            _configService,
            _locationShareService,
            _charaDataManager,
            _pairOptimizationService,
            _lifestreamIpc,
            _blacklistService);
    }

    public IReadOnlyList<PairUiEntry> GetAllEntries()
    {
        try
        {
            return BuildEntries(_pairUiService.GetSnapshot());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to build pair display entries.");
            return Array.Empty<PairUiEntry>();
        }
    }

    public IReadOnlyList<PairUiEntry> GetAllEntries(PairCollectionView snapshot)
    {
        try
        {
            return BuildEntries(snapshot);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to build pair display entries.");
            return Array.Empty<PairUiEntry>();
        }
    }

    private IReadOnlyList<PairUiEntry> BuildEntries(PairCollectionView snapshot)
    {
        var includePerformanceMetrics = UsesPerformanceMetricSort(_configService.Current.VisiblePairSortMode);
        var includeSoundActivity = _configService.Current.ShowRecentSoundActivityInPairList
            && (_configService.Current.VisiblePairSortMode == VisiblePairSortMode.RecentSoundActivity
                || _configService.Current.OnlinePairSortMode == OnlinePairSortMode.RecentSoundActivity);
        var notes = _serverConfigurationManager.GetCurrentUidNotes();

        var entries = new List<PairUiEntry>(snapshot.PairsByUid.Count);
        foreach (var pair in snapshot.PairsByUid.Values)
        {
            var groups = snapshot.PairsWithGroups.TryGetValue(pair, out var value)
                ? value
                : Array.Empty<GroupFullInfoDto>();
            entries.Add(BuildUiEntry(pair, groups, notes, includePerformanceMetrics, includeSoundActivity));
        }

        return entries;
    }

    private PairUiEntry BuildUiEntry(
        Pair pair,
        IReadOnlyList<GroupFullInfoDto> groups,
        IReadOnlyDictionary<string, string> notes,
        bool includePerformanceMetrics,
        bool includeSoundActivity)
    {
        var entry = new PairDisplayEntry(pair, groups);
        var userPair = pair.UserPair;
        var userData = pair.UserData;
        var uid = userData.UID;
        var runtimeState = pair.GetDisplayRuntimeState(includePerformanceMetrics, includeSoundActivity);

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
            runtimeState.LastSoundActivityAt);
    }

    private static bool UsesPerformanceMetricSort(VisiblePairSortMode sortMode)
        => sortMode is VisiblePairSortMode.VramUsage
            or VisiblePairSortMode.EffectiveVramUsage
            or VisiblePairSortMode.TriangleCount
            or VisiblePairSortMode.EffectiveTriangleCount;
}