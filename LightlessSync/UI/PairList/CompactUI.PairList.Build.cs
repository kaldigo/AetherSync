using Dalamud.Utility;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.LightFinder;
using LightlessSync.UI.Handlers;
using LightlessSync.UI.Models;
using LightlessSync.UI.PairList;

namespace LightlessSync.UI;

public partial class CompactUi
{
    #region Folder Building

    private CompactPairList BuildPairList(PairCollectionView pairSnapshot)
    {
        var rows = new List<CompactPairListRow>();
        var filter = _tabMenu.Filter;
        var hasTextFilter = !string.IsNullOrEmpty(filter);
        var config = _configService.Current;
        var showVisibleUsersSeparately = config.ShowVisibleUsersSeparately;
        var showOfflineUsersSeparately = config.ShowOfflineUsersSeparately;
        var showSyncshellOfflineUsersSeparately = config.ShowSyncshellOfflineUsersSeparately;
        var showSyncshellUsersInVisible = config.ShowSyncshellUsersInVisible;
        var showGroupedSyncshellsInAll = config.ShowGroupedSyncshellsInAll;
        var groupUpSyncshells = config.GroupUpSyncshells;
        var showOfflineInCustomFolders = config.ShowOfflineInCustomFolders;
        var sortKey = CreateAlphabeticalSortKey();
        var options = new PairUiEntryBuildOptions(
            _playerPerformanceConfig.Current.ShowPerformanceIndicator || UsesPerformanceMetricSort(config.VisiblePairSortMode),
            config.ShowRecentSoundActivityInPairList,
            _playerPerformanceConfig.Current.ShowPerformanceIndicator);

        var allEntries = _pairUiEntryFactory.GetEntries(pairSnapshot, options);

        IReadOnlyList<PairUiEntry> filteredEntries = hasTextFilter
            ? allEntries.Where(e => PassesFilter(e, filter)).ToList()
            : allEntries;

        if ((config.ShowLightfinderPlayersInPairList || config.ShowLightfinderSyncshellsInPairList)
            && _broadcastService.IsBroadcasting)
        {
            IReadOnlyList<LightFinderPlayer> nearbyPlayers = config.ShowLightfinderPlayersInPairList
                ? _lightFinderPlayerService.GetNearbyPlayers()
                : [];
            IReadOnlyList<LightFinderNearbySyncshell> nearbySyncshells = config.ShowLightfinderSyncshellsInPairList
                ? _lightFinderSyncshellService.GetNearbySyncshells()
                : [];
            if (nearbyPlayers.Count > 0)
            {
                IReadOnlyList<LightFinderPlayer> filteredNearbyPlayers = hasTextFilter
                    ? nearbyPlayers.Where(player => PassesLightfinderFilter(player, filter)).ToList()
                    : nearbyPlayers;
                AddLightfinderPlayerFolder(rows, filteredNearbyPlayers, nearbyPlayers.Count);
            }

            if (nearbySyncshells.Count > 0)
            {
                IReadOnlyList<LightFinderNearbySyncshell> filteredNearbySyncshells = hasTextFilter
                    ? nearbySyncshells.Where(syncshell => PassesLightfinderFilter(syncshell, filter)).ToList()
                    : nearbySyncshells;
                AddLightfinderSyncshellFolder(rows, filteredNearbySyncshells, nearbySyncshells.Count);
            }
        }

        var groupInfos = pairSnapshot.Groups
            .OrderBy(g => g.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var groupEntriesByGid = BuildGroupEntryLookup(allEntries);
        var filteredGroupEntriesByGid = hasTextFilter
            ? BuildGroupEntryLookup(filteredEntries)
            : groupEntriesByGid;
        var pairTagGroups = BuildTagMemberSets(_tagHandler.GetAllPairTagsSorted(), _tagHandler.GetOtherUidsForTag);
        var syncshellTagGroups = BuildTagMemberSets(_tagHandler.GetAllSyncshellTagsSorted(), _tagHandler.GetOtherSyncshellsForTag);
        var taggedPairUids = BuildTaggedPairUidSet(allEntries);
        var taggedSyncshellIds = BuildTaggedSyncshellIdSet(groupInfos);

        if (showVisibleUsersSeparately)
        {
            var allVisiblePairs = SortVisibleEntries(allEntries.Where(e => FilterVisibleUsers(e, showSyncshellUsersInVisible)), sortKey);
            if (allVisiblePairs.Count > 0)
            {
                var filteredVisiblePairs = hasTextFilter
                    ? SortVisibleEntries(filteredEntries.Where(e => FilterVisibleUsers(e, showSyncshellUsersInVisible)), sortKey)
                    : allVisiblePairs;
                AddTagFolder(rows, TagHandler.CustomVisibleTag, filteredVisiblePairs, allVisiblePairs, 0);
            }
        }

        var allTemporaryPairs = SortOnlineEntries(allEntries.Where(static entry => entry.IsTemporaryOnly), sortKey);
        if (allTemporaryPairs.Count > 0)
        {
            var filteredTemporaryPairs = hasTextFilter
                ? SortOnlineEntries(filteredEntries.Where(static entry => entry.IsTemporaryOnly), sortKey)
                : allTemporaryPairs;
            AddTagFolder(rows, TagHandler.CustomTemporaryTag, filteredTemporaryPairs, allTemporaryPairs, 0);
        }

        // filter not foldered syncshells
        var syncshellGroups = new List<CompactSyncshellGroup>();
        foreach (var group in groupInfos)
        {
            if (!FilterNotTaggedSyncshells(group, taggedSyncshellIds, showGroupedSyncshellsInAll))
            {
                continue;
            }

            var allGroupEntries = ResolveGroupEntries(groupEntriesByGid, group, applyFilters: false, showOfflineUsersSeparately, showSyncshellOfflineUsersSeparately, sortKey);
            var filteredGroupEntries = ResolveGroupEntries(filteredGroupEntriesByGid, group, applyFilters: true, showOfflineUsersSeparately, showSyncshellOfflineUsersSeparately, sortKey);
            // Always create the folder so empty syncshells remain visible in the UI.
            syncshellGroups.Add(new CompactSyncshellGroup(group.Group.GID, group, filteredGroupEntries, allGroupEntries));
        }

        // filter grouped syncshells
        if (groupUpSyncshells)
        {
            AddSyncshellBundle(rows, "__folder_syncshells", string.Empty, syncshellGroups, 0);
        }
        else
        {
            foreach (var group in syncshellGroups)
            {
                AddSyncshellGroup(rows, group, 0);
            }
        }

        // filter tagged pairs
        foreach (var tagGroup in pairTagGroups)
        {
            var allTagPairs = SortEntries(allEntries.Where(e => FilterTagUsers(e, tagGroup.Members)), sortKey);
            if (allTagPairs.Count > 0)
            {
                // When enabled, custom folders show their offline members inline (instead of pushing them to the global Offline bucket).
                var filteredTagPairs = SortEntries(filteredEntries.Where(e => FilterTagUsers(e, tagGroup.Members)
                    && (showOfflineInCustomFolders || FilterOnlineOrPausedSelf(e, showOfflineUsersSeparately))), sortKey);
                AddTagFolder(rows, tagGroup.Name, filteredTagPairs, allTagPairs, 0);
            }
        }

        // filter tagged syncshells
        foreach (var syncshellTag in syncshellTagGroups)
        {
            var taggedSyncshellGroups = new List<CompactSyncshellGroup>();
            foreach (var group in groupInfos)
            {
                if (!syncshellTag.Members.Contains(group.Group.GID))
                {
                    continue;
                }

                var allGroupEntries = ResolveGroupEntries(groupEntriesByGid, group, applyFilters: false, showOfflineUsersSeparately, showSyncshellOfflineUsersSeparately, sortKey);
                var filteredGroupEntries = ResolveGroupEntries(filteredGroupEntriesByGid, group, applyFilters: true, showOfflineUsersSeparately, showSyncshellOfflineUsersSeparately, sortKey);
                // Keep tagged syncshells rendered regardless of whether membership info has loaded.
                taggedSyncshellGroups.Add(new CompactSyncshellGroup($"tag_{group.Group.GID}", group, filteredGroupEntries, allGroupEntries));
            }

            AddSyncshellBundle(rows, $"__folder_{syncshellTag.Name}", syncshellTag.Name, taggedSyncshellGroups, 0);
        }

        // filter untagged pairs
        var allOnlineNotTaggedPairs = SortEntries(allEntries.Where(e => FilterNotTaggedUsers(e, taggedPairUids)), sortKey);
        if (allOnlineNotTaggedPairs.Count > 0 && showOfflineUsersSeparately)
        {
            var filteredOnlineEntries = SortOnlineEntries(filteredEntries.Where(e => FilterNotTaggedUsers(e, taggedPairUids) && FilterOnlineOrPausedSelf(e, showOfflineUsersSeparately)), sortKey);
            AddTagFolder(rows, TagHandler.CustomOnlineTag, filteredOnlineEntries, allOnlineNotTaggedPairs, 0);
        }
        else if (allOnlineNotTaggedPairs.Count > 0 && !showOfflineUsersSeparately)
        {
            var onlineNotTaggedPairs = hasTextFilter
                ? SortEntries(filteredEntries.Where(e => FilterNotTaggedUsers(e, taggedPairUids)), sortKey)
                : allOnlineNotTaggedPairs;
            AddTagFolder(rows, TagHandler.CustomAllTag, onlineNotTaggedPairs, allOnlineNotTaggedPairs, 0);
        }

        if (showOfflineUsersSeparately)
        {
            // Tagged pairs shown offline inside their custom folder must not be duplicated in the global Offline bucket.
            bool NotInCustomFolder(PairUiEntry e) => !showOfflineInCustomFolders || !taggedPairUids.Contains(e.DisplayEntry.Ident.UserId);
            var allOfflinePairs = SortEntries(allEntries.Where(e => FilterOfflineUsers(e, showSyncshellOfflineUsersSeparately) && NotInCustomFolder(e)), sortKey);
            if (allOfflinePairs.Count > 0)
            {
                var filteredOfflinePairs = hasTextFilter
                    ? SortOfflineEntries(filteredEntries.Where(e => FilterOfflineUsers(e, showSyncshellOfflineUsersSeparately) && NotInCustomFolder(e)), sortKey)
                    : allOfflinePairs;
                AddTagFolder(rows, TagHandler.CustomOfflineTag, filteredOfflinePairs, allOfflinePairs, 0);
            }

            if (showSyncshellOfflineUsersSeparately)
            {
                var allOfflineSyncshellUsers = SortEntries(allEntries.Where(FilterOfflineSyncshellUsers), sortKey);
                if (allOfflineSyncshellUsers.Count > 0)
                {
                    var filteredOfflineSyncshellUsers = hasTextFilter
                        ? SortOfflineEntries(filteredEntries.Where(FilterOfflineSyncshellUsers), sortKey)
                        : allOfflineSyncshellUsers;
                    AddTagFolder(rows, TagHandler.CustomOfflineSyncshellTag, filteredOfflineSyncshellUsers, allOfflineSyncshellUsers, 0);
                }
            }
        }

        var unpairedAllEntries = SortEntries(allEntries.Where(e => e.IsOneSided), sortKey);
        if (unpairedAllEntries.Count > 0)
        {
            var unpairedFiltered = hasTextFilter
                ? SortEntries(filteredEntries.Where(e => e.IsOneSided), sortKey)
                : unpairedAllEntries;
            AddTagFolder(rows, TagHandler.CustomUnpairedTag, unpairedFiltered, unpairedAllEntries, 0);
        }

        return new CompactPairList(ApplyFolderOrder(rows));
    }

    private static List<TagMemberSet> BuildTagMemberSets(IReadOnlyCollection<string> tags, Func<string, IReadOnlySet<string>> resolveMembers)
    {
        var tagGroups = new List<TagMemberSet>(tags.Count);
        foreach (var tag in tags)
        {
            tagGroups.Add(new TagMemberSet(tag, resolveMembers(tag)));
        }

        return tagGroups;
    }

    private HashSet<string> BuildTaggedPairUidSet(IEnumerable<PairUiEntry> entries)
    {
        var taggedUids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!entry.IsDirectlyPaired || entry.IsOneSided)
            {
                continue;
            }

            var uid = entry.DisplayEntry.Ident.UserId;
            if (_tagHandler.HasAnyPairTag(uid))
            {
                taggedUids.Add(uid);
            }
        }

        return taggedUids;
    }

    private HashSet<string> BuildTaggedSyncshellIdSet(IEnumerable<GroupFullInfoDto> groups)
    {
        var taggedGroupIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            if (_tagHandler.HasAnySyncshellTag(group.GID))
            {
                taggedGroupIds.Add(group.GID);
            }
        }

        return taggedGroupIds;
    }

    private static bool UsesPerformanceMetricSort(VisiblePairSortMode sortMode)
        => sortMode is VisiblePairSortMode.VramUsage
            or VisiblePairSortMode.EffectiveVramUsage
            or VisiblePairSortMode.TriangleCount
            or VisiblePairSortMode.EffectiveTriangleCount;

    #endregion

    #region Filtering & Sorting

    private static bool PassesFilter(PairUiEntry entry, string filter)
    {
        if (string.IsNullOrEmpty(filter)) return true;

        return entry.AliasOrUid.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || (!string.IsNullOrEmpty(entry.Note) && entry.Note.Contains(filter, StringComparison.OrdinalIgnoreCase))
               || (!string.IsNullOrEmpty(entry.DisplayName) && entry.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase));
    }

    private static bool PassesLightfinderFilter(LightFinderPlayer entry, string filter)
        => entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(entry.World) && entry.World.Contains(filter, StringComparison.OrdinalIgnoreCase));

    private static bool PassesLightfinderFilter(LightFinderNearbySyncshell entry, string filter)
        => entry.Shell.Group.AliasOrGID.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || entry.BroadcasterName.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private Func<PairUiEntry, string> CreateAlphabeticalSortKey()
    {
        var config = _configService.Current;
        var showCharacterName = config.ShowCharacterNameInsteadOfNotesForVisible;
        var preferNotes = config.PreferNotesOverNamesForVisible;
        return entry => AlphabeticalSortKey(entry, showCharacterName, preferNotes);
    }

    private static string AlphabeticalSortKey(
        PairUiEntry entry,
        bool showCharacterName,
        bool preferNotes)
    {
        if (showCharacterName && !string.IsNullOrEmpty(entry.DisplayName))
        {
            return preferNotes && !string.IsNullOrEmpty(entry.Note)
                ? entry.Note
                : entry.DisplayName;
        }

        return !string.IsNullOrEmpty(entry.Note) ? entry.Note : (entry.AliasOrUid ?? string.Empty);
    }

    private static bool FilterOnlineOrPausedSelf(PairUiEntry entry, bool showOfflineUsersSeparately)
        => entry.IsOnline || entry.IsPaused || !showOfflineUsersSeparately;

    private static bool FilterVisibleUsers(PairUiEntry entry, bool showSyncshellUsersInVisible)
        => entry.IsVisible && entry.IsOnline && (entry.IsTemporaryOnly || showSyncshellUsersInVisible || entry.IsDirectlyPaired);

    private static bool FilterTagUsers(PairUiEntry entry, IReadOnlySet<string> taggedUids)
        => entry.IsDirectlyPaired && !entry.IsOneSided && taggedUids.Contains(entry.DisplayEntry.Ident.UserId);

    private static bool FilterNotTaggedUsers(PairUiEntry entry, IReadOnlySet<string> taggedUids)
        => entry.IsDirectlyPaired
            && !entry.IsOneSided
            && !taggedUids.Contains(entry.DisplayEntry.Ident.UserId);

    private static bool FilterNotTaggedSyncshells(
        GroupFullInfoDto group,
        IReadOnlySet<string> taggedGroupIds,
        bool showGroupedSyncshellsInAll)
        => !taggedGroupIds.Contains(group.GID) || showGroupedSyncshellsInAll;

    private static bool FilterOfflineUsers(PairUiEntry entry, bool showSyncshellOfflineUsersSeparately)
    {
        var groups = entry.DisplayEntry.Groups;
        var includeDirect = showSyncshellOfflineUsersSeparately ? entry.IsDirectlyPaired : true;
        var includeGroup = !entry.IsOneSided || groups.Count != 0;
        return includeDirect && includeGroup && !entry.IsOnline && !entry.IsPaused;
    }

    private static bool FilterOfflineSyncshellUsers(PairUiEntry entry) => !entry.IsDirectlyPaired && !entry.IsOnline && !entry.IsPaused;

    private static List<PairUiEntry> SortEntries(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, string> sortKey)
    {
        return entries
            .OrderByDescending(e => e.IsVisible)
            .ThenByDescending(e => e.IsOnline)
            .ThenBy(sortKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private List<PairUiEntry> SortVisibleEntries(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, string> sortKey)
    {
        var entryList = entries.ToList();

        var sortMode = _configService.Current.VisiblePairSortMode;
        if (!_configService.Current.ShowRecentSoundActivityInPairList
            && sortMode == VisiblePairSortMode.RecentSoundActivity)
        {
            sortMode = VisiblePairSortMode.Alphabetical;
        }

        return sortMode switch
        {
            VisiblePairSortMode.VramUsage =>
                SortVisibleByStatus(entryList, e => SortByMetric(e, x => x.GetVramBytes(preferEffective: false), sortKey)),

            VisiblePairSortMode.EffectiveVramUsage =>
                SortVisibleByStatus(entryList, e => SortByMetric(e, x => x.GetVramBytes(preferEffective: true), sortKey)),

            VisiblePairSortMode.TriangleCount =>
                SortVisibleByStatus(entryList, e => SortByMetric(e, x => x.GetTriangleCount(preferEffective: false), sortKey)),

            VisiblePairSortMode.EffectiveTriangleCount =>
                SortVisibleByStatus(entryList, e => SortByMetric(e, x => x.GetTriangleCount(preferEffective: true), sortKey)),

            VisiblePairSortMode.Alphabetical =>
                SortVisibleByStatus(entryList, e => SortAlphabetically(e, descending: false, sortKey)),

            VisiblePairSortMode.AlphhabeticalDecending =>
                SortVisibleByStatus(entryList, e => SortAlphabetically(e, descending: true, sortKey)),

            VisiblePairSortMode.PreferredDirectPairs =>
                SortVisibleByStatus(entryList, e => SortByPreferred(e, sortKey)),

            VisiblePairSortMode.RecentSoundActivity =>
                SortByRecentSoundActivity(entryList, sortKey),

            _ =>
                SortVisibleByStatus(entryList, e => SortEntries(e, sortKey)),
        };
    }

    private List<PairUiEntry> SortOnlineEntries(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, string> sortKey)
    {
        var entryList = entries.ToList();
        var sortMode = _configService.Current.OnlinePairSortMode;
        if (!_configService.Current.ShowRecentSoundActivityInPairList
            && sortMode == OnlinePairSortMode.RecentSoundActivity)
        {
            sortMode = OnlinePairSortMode.Alphabetical;
        }

        return sortMode switch
        {
            OnlinePairSortMode.Alphabetical => SortAlphabetically(entryList, descending: false, sortKey),
            OnlinePairSortMode.AlphhabeticalDecending => SortAlphabetically(entryList, descending: true, sortKey),
            OnlinePairSortMode.PreferredDirectPairs => SortByPreferred(entryList, sortKey).ToList(),
            OnlinePairSortMode.PreferredNotes => SortByNotes(entryList, sortKey).ToList(),
            OnlinePairSortMode.RecentSoundActivity => SortByRecentSoundActivity(entryList, sortKey),
            _ => SortEntries(entryList, sortKey),
        };
    }

    private List<PairUiEntry> SortOfflineEntries(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, string> sortKey)
    {
        var entryList = entries.ToList();

        return _configService.Current.OfflinePairSortMode switch
        {
            OfflinePairSortMode.Alphabetical => SortAlphabetically(entryList, descending: false, sortKey),
            OfflinePairSortMode.AlphabeticalDescending => SortAlphabetically(entryList, descending: true, sortKey),
            OfflinePairSortMode.PreferredDirectPairs => SortByPreferred(entryList, sortKey).ToList(),
            OfflinePairSortMode.PerferredNotes => SortByNotes(entryList, sortKey).ToList(),
            _ => SortEntries(entryList, sortKey),
        };
    }

    private static List<PairUiEntry> SortVisibleByStatus(
        IEnumerable<PairUiEntry> entries,
        Func<IEnumerable<PairUiEntry>, IEnumerable<PairUiEntry>> sortWithinStatus)
    {
        var online = new List<PairUiEntry>();
        var offline = new List<PairUiEntry>();
        foreach (var entry in entries)
        {
            if (entry.IsOnline)
            {
                online.Add(entry);
            }
            else
            {
                offline.Add(entry);
            }
        }

        var result = new List<PairUiEntry>(online.Count + offline.Count);
        result.AddRange(sortWithinStatus(online));
        result.AddRange(sortWithinStatus(offline));
        return result;
    }

    private static List<PairUiEntry> SortAlphabetically(
        IEnumerable<PairUiEntry> entries,
        bool descending,
        Func<PairUiEntry, string> sortKey)
    {
        return descending
            ? entries.OrderByDescending(sortKey, StringComparer.OrdinalIgnoreCase).ToList()
            : entries.OrderBy(sortKey, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<PairUiEntry> SortByMetric(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, long> selector,
        Func<PairUiEntry, string> sortKey)
    {
        return entries
            .OrderByDescending(entry => selector(entry) >= 0)
            .ThenByDescending(selector)
            .ThenBy(sortKey, StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<PairUiEntry> SortByPreferred(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, string> sortKey)
    {
        return entries
            .OrderByDescending(entry => entry.IsDirectlyPaired && entry.SelfPermissions.IsSticky())
            .ThenByDescending(entry => entry.IsDirectlyPaired)
            .ThenBy(sortKey, StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<PairUiEntry> SortByNotes(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, string> sortKey)
    {
        return entries
            .OrderByDescending(entry => !entry.Note.IsNullOrEmpty())
            .ThenBy(sortKey, StringComparer.OrdinalIgnoreCase);
    }

    private static List<PairUiEntry> SortByRecentSoundActivity(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, string> sortKey)
    {
        return entries
            .OrderByDescending(entry => entry.LastSoundActivityAt.HasValue)
            .ThenByDescending(entry => entry.IsOnline)
            .ThenBy(sortKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private List<PairUiEntry> SortGroupEntries(
        IEnumerable<PairUiEntry> entries,
        GroupFullInfoDto group,
        Func<PairUiEntry, string> sortKey)
    {
        return entries
            .OrderByDescending(e => e.IsOnline)
            .ThenBy(e => GroupSortWeight(e, group))
            .ThenBy(sortKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private int GroupSortWeight(PairUiEntry entry, GroupFullInfoDto group)
    {
        if (string.Equals(entry.DisplayEntry.Ident.UserId, group.OwnerUID, StringComparison.Ordinal))
        {
            return 0;
        }

        if (group.GroupPairUserInfos.TryGetValue(entry.DisplayEntry.Ident.UserId, out var info))
        {
            if (info.IsModerator()) return 1;
            if (info.IsPinned()) return 2;
        }

        return entry.IsVisible ? 3 : 4;
    }

    private static Dictionary<string, List<PairUiEntry>> BuildGroupEntryLookup(IEnumerable<PairUiEntry> entries)
    {
        var groupEntries = new Dictionary<string, List<PairUiEntry>>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            foreach (var group in entry.DisplayEntry.Groups)
            {
                if (!groupEntries.TryGetValue(group.Group.GID, out var groupList))
                {
                    groupList = [];
                    groupEntries[group.Group.GID] = groupList;
                }

                groupList.Add(entry);
            }
        }

        return groupEntries;
    }

    private List<PairUiEntry> ResolveGroupEntries(
        IReadOnlyDictionary<string, List<PairUiEntry>> groupEntriesByGid,
        GroupFullInfoDto group,
        bool applyFilters,
        bool showOfflineUsersSeparately,
        bool showSyncshellOfflineUsersSeparately,
        Func<PairUiEntry, string> sortKey)
    {
        if (!groupEntriesByGid.TryGetValue(group.Group.GID, out var groupEntries))
        {
            return [];
        }

        IEnumerable<PairUiEntry> entries = groupEntries;

        if (applyFilters && showOfflineUsersSeparately)
        {
            entries = entries.Where(entry => !FilterOfflineUsers(entry, showSyncshellOfflineUsersSeparately));
        }

        if (applyFilters && showSyncshellOfflineUsersSeparately)
        {
            entries = entries.Where(entry => !FilterOfflineSyncshellUsers(entry));
        }

        return SortGroupEntries(entries, group, sortKey);
    }

    #endregion
}
