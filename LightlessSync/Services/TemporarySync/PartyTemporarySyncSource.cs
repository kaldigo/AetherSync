using FFXIVClientStructs.FFXIV.Client.Game.Group;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using LightlessSync.API.Data.Enum;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Utils;

namespace LightlessSync.Services.TemporarySync;

/// <summary> reads content IDs from the current ingame party or alliance </summary>
public interface IClientPartyRosterReader
{
    /// <summary> captures the current party peers on the framework thread </summary>
    /// <param name="contentIds">receives unique peer content IDs without the local player</param>
    /// <param name="count">receives the number of written content IDs</param>
    /// <returns>true when party state was available</returns>
    bool TryCapture(Span<ulong> contentIds, out int count);
}

public sealed class PartyTemporarySyncSource(
    LightlessConfigService configService,
    IClientPartyRosterReader rosterReader) : ITemporarySyncSource
{
    private ulong[] _lastContentIds = [];
    private string[] _lastHashedCids = [];

    public TemporarySyncSource Source => TemporarySyncSource.Party;
    public bool IsEnabled => configService.Current.PartySyncEnabled;

    public TemporarySyncObservation Capture()
    {
        Span<ulong> contentIds = stackalloc ulong[PartyRosterLayout.MaxMemberCapacity];
        if (!rosterReader.TryCapture(contentIds, out int count))
        {
            return TemporarySyncObservation.Unavailable;
        }

        ReadOnlySpan<ulong> peers = contentIds[..count];
        if (!peers.SequenceEqual(_lastContentIds))
        {
            _lastContentIds = peers.ToArray();
            _lastHashedCids = _lastContentIds
                .Select(static contentId => contentId.ToString().GetHash256())
                .Order(StringComparer.Ordinal)
                .ToArray();
        }

        return TemporarySyncObservation.Ready(_lastHashedCids);
    }
}

public sealed unsafe class ClientStructsPartyRosterReader : IClientPartyRosterReader
{
    public bool TryCapture(Span<ulong> contentIds, out int count)
    {
        count = 0;

        PlayerState* playerState = PlayerState.Instance();
        GroupManager* groupManager = GroupManager.Instance();
        if (playerState == null || groupManager == null || !playerState->IsLoaded || playerState->ContentId == 0)
        {
            return false;
        }

        ulong localContentId = playerState->ContentId;
        GroupManager.Group* group = &groupManager->MainGroup;
        InfoProxyCrossRealm* crossRealm = InfoProxyCrossRealm.Instance();
        PartyRosterSource source = SelectRosterSource(
            InfoProxyCrossRealm.IsCrossRealmParty(),
            group->MemberCount,
            InfoProxyCrossRealm.IsLocalPlayerInParty(),
            HasPendingPartyState(group, crossRealm));
        if (source == PartyRosterSource.Unavailable)
        {
            return false;
        }

        if (source == PartyRosterSource.Solo)
        {
            return true;
        }

        PartyRosterLayout layout;
        int declaredMemberCount;
        bool captured;
        if (source == PartyRosterSource.CrossRealm)
        {
            captured = TryAddCrossRealmPeers(contentIds, ref count, crossRealm, out layout, out declaredMemberCount);
        }
        else
        {
            layout = PartyRosterLayout.Resolve(group->IsAlliance, group->IsSmallGroupAlliance);
            declaredMemberCount = group->MemberCount;
            captured = AddLocalPeers(contentIds, ref count, group, layout);
        }

        if (!captured || !layout.IsCompleteSnapshot(declaredMemberCount, count))
        {
            count = 0;
            return false;
        }

        if (!RemovePeer(contentIds, ref count, localContentId))
        {
            count = 0;
            return false;
        }

        contentIds[..count].Sort();
        return true;
    }

    internal static PartyRosterSource SelectRosterSource(
        bool isCrossRealmParty,
        int localMemberCount,
        bool isLocalPlayerInParty,
        bool hasPendingPartyState)
        => isCrossRealmParty
            ? PartyRosterSource.CrossRealm
            : localMemberCount > 0
                ? PartyRosterSource.Local
                : isLocalPlayerInParty || hasPendingPartyState
                    ? PartyRosterSource.Unavailable
                    : PartyRosterSource.Solo;

    private static bool HasPendingPartyState(GroupManager.Group* group, InfoProxyCrossRealm* crossRealm)
    {
        return group->PartyId != 0
            || group->PartyId_2 != 0
            || group->AllianceFlags != 0
            || crossRealm != null
            && (crossRealm->IsCrossRealm
                || crossRealm->IsInCrossRealmParty
                || crossRealm->GroupCount != 0);
    }

    private static bool AddLocalPeers(
        Span<ulong> peers,
        ref int peerCount,
        GroupManager.Group* group,
        PartyRosterLayout layout)
    {
        int activePartyMembers = layout.IsAlliance ? layout.MembersPerGroup : group->MemberCount;
        int partyMemberCount = Math.Min(activePartyMembers, group->PartyMembers.Length);
        for (int i = 0; i < partyMemberCount; i++)
        {
            if (!AddPeer(peers, ref peerCount, group->PartyMembers[i].ContentId))
            {
                return false;
            }
        }

        int allianceMemberCount = Math.Min(layout.AdditionalMemberCapacity, group->AllianceMembers.Length);
        for (int i = 0; i < allianceMemberCount; i++)
        {
            if (!AddPeer(peers, ref peerCount, group->AllianceMembers[i].ContentId))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryAddCrossRealmPeers(
        Span<ulong> peers,
        ref int peerCount,
        InfoProxyCrossRealm* crossRealm,
        out PartyRosterLayout layout,
        out int declaredMemberCount)
    {
        layout = default;
        declaredMemberCount = 0;
        if (crossRealm == null)
        {
            return false;
        }

        bool isAlliance = InfoProxyCrossRealm.IsAllianceRaid();
        int availableGroupCount = Math.Min((int)crossRealm->GroupCount, crossRealm->CrossRealmGroups.Length);
        layout = PartyRosterLayout.Resolve(isAlliance, isAlliance && availableGroupCount > 3);
        if (availableGroupCount <= 0
            || crossRealm->LocalPlayerGroupIndex >= availableGroupCount
            || !isAlliance && availableGroupCount != 1
            || isAlliance && availableGroupCount != layout.GroupCount)
        {
            return false;
        }

        if (!isAlliance)
        {
            declaredMemberCount = InfoProxyCrossRealm.GetPartyMemberCount();
            if (declaredMemberCount is <= 0 or > PartyRosterLayout.PartyMemberCapacity)
            {
                return false;
            }

            for (uint memberIndex = 0; memberIndex < declaredMemberCount; memberIndex++)
            {
                CrossRealmMember* member = InfoProxyCrossRealm.GetGroupMember(memberIndex);
                if (member == null || !AddPeer(peers, ref peerCount, member->ContentId))
                {
                    return false;
                }
            }

            return true;
        }

        for (int groupIndex = 0; groupIndex < availableGroupCount; groupIndex++)
        {
            int memberCount = InfoProxyCrossRealm.GetGroupMemberCount(groupIndex);
            if (memberCount > layout.MembersPerGroup)
            {
                return false;
            }

            declaredMemberCount += memberCount;
            for (uint memberIndex = 0; memberIndex < memberCount; memberIndex++)
            {
                CrossRealmMember* member = InfoProxyCrossRealm.GetGroupMember(memberIndex, groupIndex);
                if (member == null || !AddPeer(peers, ref peerCount, member->ContentId))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool AddPeer(Span<ulong> peers, ref int count, ulong contentId)
    {
        if (contentId == 0 || peers[..count].Contains(contentId))
        {
            return true;
        }

        if (count == peers.Length)
        {
            return false;
        }

        peers[count++] = contentId;
        return true;
    }

    private static bool RemovePeer(Span<ulong> peers, ref int count, ulong contentId)
    {
        int index = peers[..count].IndexOf(contentId);
        if (index < 0)
        {
            return false;
        }

        peers[(index + 1)..count].CopyTo(peers[index..]);
        count--;
        return true;
    }
}

internal enum PartyRosterSource : byte
{
    Unavailable,
    Solo,
    Local,
    CrossRealm,
}

internal readonly record struct PartyRosterLayout(int GroupCount, int MembersPerGroup)
{
    public const int PartyMemberCapacity = 8;
    public const int MaxMemberCapacity = 24;

    public bool IsAlliance => GroupCount > 1;
    public int AdditionalMemberCapacity => (GroupCount - 1) * MembersPerGroup;
    public int PeerCapacity => GroupCount * MembersPerGroup - 1;

    public bool IsCompleteSnapshot(int declaredMemberCount, int capturedMemberCount)
        => declaredMemberCount is > 0 and <= MaxMemberCapacity
            && declaredMemberCount <= GroupCount * MembersPerGroup
            && capturedMemberCount == declaredMemberCount;

    public static PartyRosterLayout Resolve(bool isAlliance, bool isSmallGroupAlliance)
        => isAlliance
            ? isSmallGroupAlliance ? new(6, 4) : new(3, 8)
            : new(1, 8);
}
