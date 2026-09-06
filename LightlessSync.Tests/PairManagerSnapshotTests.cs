using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Pairs;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace LightlessSync.Tests;

public sealed class PairManagerSnapshotTests
{
    [Fact]
    public void Managed_group_snapshot_reads_only_group_identity_and_authority()
    {
        var owned = Group("owned", "self", GroupPairUserInfo.None);
        var moderated = Group("moderated", "other", GroupPairUserInfo.IsModerator);
        var member = Group("member", "other", GroupPairUserInfo.None);
        // Invalid pair objects/member dictionaries intentionally detect any accidental
        // traversal of the unrelated membership graph by this narrow reader.
        var manager = Manager(new() { ["unread-pair"] = null! }, owned, moderated, member);

        var groups = manager.GetManagedGroups("self");

        Assert.Equal([owned.Group, moderated.Group], groups);
        groups[0] = new GroupData("changed-returned-array");
        Assert.Equal(owned.Group, manager.GetManagedGroups("self")[0]);
        Assert.DoesNotContain(manager.GetManagedGroups("SELF"), group => group.GID == "owned");
    }

    [Fact]
    public void Direct_pair_snapshot_preserves_one_sided_pairs_without_reading_memberships()
    {
        var bidirectional = Pair("bidirectional", IndividualPairStatus.Bidirectional);
        var oneSided = Pair("one-sided", IndividualPairStatus.OneSided);
        var shellOnly = Pair("shell-only", IndividualPairStatus.None);
        var manager = Manager(new()
        {
            ["bidirectional"] = bidirectional,
            ["one-sided"] = oneSided,
            ["shell-only"] = shellOnly,
        }, Group("unread-memberships", "other", GroupPairUserInfo.None));

        var pairs = manager.GetDirectPairs();

        Assert.Equal([bidirectional, oneSided], pairs);
        pairs[0] = shellOnly;
        Assert.Equal(bidirectional, manager.GetDirectPairs()[0]);
    }

    private static GroupFullInfoDto Group(string gid, string owner, GroupPairUserInfo authority)
        => new(new GroupData(gid), new UserData(owner), GroupPermissions.NoneSet,
            GroupUserPreferredPermissions.NoneSet, authority, null!, 600);

    private static Pair Pair(string uid, IndividualPairStatus status)
    {
        var pair = (Pair)RuntimeHelpers.GetUninitializedObject(typeof(Pair));
        SetField(pair, "_userPair", new UserFullPairDto(new UserData(uid), status, null!,
            UserPermissions.NoneSet, UserPermissions.NoneSet));
        return pair;
    }

    internal static PairManager Manager(Dictionary<string, Pair> pairs, params GroupFullInfoDto[] groups)
    {
        // Snapshot readers do not require actor/runtime services or a running mediator.
        var manager = (PairManager)RuntimeHelpers.GetUninitializedObject(typeof(PairManager));
        SetField(manager, "_registryStateLock", Activator.CreateInstance(typeof(Lock))!);
        var registryType = typeof(PairManager).GetNestedType("PairRegistryState", BindingFlags.NonPublic)!;
        SetField(manager, "_registryState", Activator.CreateInstance(registryType,
            pairs, groups.ToDictionary(group => group.GID, StringComparer.Ordinal))!);
        return manager;
    }

    private static void SetField(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
}
