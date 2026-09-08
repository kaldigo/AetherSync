using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Intoner;
using Microsoft.Extensions.Logging.Abstractions;

namespace LightlessSync.Tests;

public sealed class IntonerLayoutDesiredStateScenarioTests
{
    private static readonly IntonerLayoutRefDto LayoutRef = new(
        Guid.Parse("22222222-2222-2222-2222-222222222222"),
        7,
        1,
        new string('b', IntonerLayoutRefDto.Sha256HexLength));

    [Fact]
    public void Pair_subscription_is_wanted_before_the_publisher_has_ever_been_online_or_visible()
    {
        var pair = Pair();
        Assert.False(pair.IsOnline);
        Assert.False(pair.IsVisible);
        Assert.False(pair.HasCachedPlayer);

        var desired = PairDesire(pair);

        Assert.Equal(IntonerLayoutDesiredState.Want(LayoutRef), desired);
    }

    [Fact]
    public void Pair_presence_changes_do_not_change_its_subscribed_layout()
    {
        var pair = Pair();
        var original = PairDesire(pair);
        pair.SetOnlineState(new OnlineUserIdentDto(pair.UserData, "publisher-ident", null));
        Assert.True(pair.IsOnline);
        Assert.False(pair.IsVisible);
        Assert.Equal(original, PairDesire(pair));

        pair.MarkOffline();

        Assert.False(pair.IsOnline);
        Assert.Equal(original, PairDesire(pair));
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    public void Persistent_pair_layout_still_requires_unpaused_unblocked_relationship(
        bool ownPaused, bool otherPaused, bool blacklisted, bool unpaired)
    {
        var pair = Pair(ownPaused, otherPaused, unpaired);

        var desired = IntonerLayoutReceivePolicy.GetPairDesiredState(pair, blacklisted,
            catalogEntryKnown: false, catalogEntry: null);

        Assert.Equal(IntonerLayoutDesiredState.WantNone, desired);
    }

    [Fact]
    public void Removed_pair_is_ineligible_even_with_saved_subscription()
        => Assert.Equal(IntonerLayoutDesiredState.WantNone, PairDesire(null));

    [Fact]
    public void Offline_pair_preserves_unknown_catalog_but_honors_known_unsubscribe()
    {
        var pair = Pair();

        Assert.Equal(IntonerLayoutDesiredState.Unknown,
            IntonerLayoutReceivePolicy.GetPairDesiredState(pair, false, false, null));
        Assert.Equal(IntonerLayoutDesiredState.WantNone,
            IntonerLayoutReceivePolicy.GetPairDesiredState(pair, false, true,
                Entry(false, IntonerLayoutPublicationAvailability.Available)));
    }

    private static Pair Pair(bool ownPaused = false, bool otherPaused = false, bool unpaired = false)
        => new(NullLogger<Pair>.Instance,
            new UserFullPairDto(new UserData("user-a"),
                unpaired ? IndividualPairStatus.None : IndividualPairStatus.Bidirectional,
                [], ownPaused ? UserPermissions.Paused : UserPermissions.NoneSet,
                otherPaused ? UserPermissions.Paused : UserPermissions.NoneSet),
            null!, null!, null!, null!, null!);

    private static IntonerLayoutDesiredState PairDesire(Pair? pair)
        => IntonerLayoutReceivePolicy.GetPairDesiredState(pair, false, true,
            Entry(true, IntonerLayoutPublicationAvailability.Available));

    [Fact]
    public void Eligible_and_available_publication_is_wanted()
    {
        var desired = IntonerLayoutReceivePolicy.DeriveDesiredState(
            eligible: true,
            catalogEntryKnown: true,
            Entry(receiveIntent: true, IntonerLayoutPublicationAvailability.Available));

        Assert.Equal(IntonerLayoutDesiredKind.Want, desired.Kind);
        Assert.Equal(LayoutRef, desired.LayoutRef);
    }

    [Fact]
    public void Ineligible_source_is_removed_even_when_the_catalog_is_unknown()
    {
        var desired = IntonerLayoutReceivePolicy.DeriveDesiredState(
            eligible: false,
            catalogEntryKnown: false,
            entry: null);

        Assert.Equal(IntonerLayoutDesiredKind.WantNone, desired.Kind);
    }

    [Fact]
    public void Eligible_source_waits_for_an_unknown_catalog_entry()
    {
        var desired = IntonerLayoutReceivePolicy.DeriveDesiredState(
            eligible: true,
            catalogEntryKnown: false,
            entry: null);

        Assert.Equal(IntonerLayoutDesiredKind.Unknown, desired.Kind);
    }

    [Theory]
    [InlineData(false, IntonerLayoutPublicationAvailability.Available)]
    [InlineData(true, IntonerLayoutPublicationAvailability.Disabled)]
    public void Opt_out_or_disabled_publication_is_not_wanted(
        bool receiveIntent,
        IntonerLayoutPublicationAvailability availability)
    {
        var desired = IntonerLayoutReceivePolicy.DeriveDesiredState(
            eligible: true,
            catalogEntryKnown: true,
            Entry(receiveIntent, availability));

        Assert.Equal(IntonerLayoutDesiredKind.WantNone, desired.Kind);
    }

    [Fact]
    public void Missing_publication_is_not_wanted()
    {
        var entry = Entry(receiveIntent: true, IntonerLayoutPublicationAvailability.Available) with
        {
            Summary = null,
        };

        var desired = IntonerLayoutReceivePolicy.DeriveDesiredState(true, true, entry);

        Assert.Equal(IntonerLayoutDesiredKind.WantNone, desired.Kind);
    }

    [Fact]
    public void Unknown_publication_availability_does_not_change_the_current_layout()
    {
        var desired = IntonerLayoutReceivePolicy.DeriveDesiredState(
            eligible: true,
            catalogEntryKnown: true,
            Entry(receiveIntent: true, IntonerLayoutPublicationAvailability.Unknown));

        Assert.Equal(IntonerLayoutDesiredKind.Unknown, desired.Kind);
    }

    private static IntonerLayoutCatalogEntryDto Entry(
        bool receiveIntent,
        IntonerLayoutPublicationAvailability availability)
    {
        var key = new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Pair, "user-a");
        var summary = new IntonerLayoutSummaryDto(
            LayoutRef,
            "Layout",
            null,
            1,
            1,
            1,
            0,
            DateTimeOffset.UnixEpoch,
            availability);
        return new IntonerLayoutCatalogEntryDto(key, summary, receiveIntent, LayoutRef.PublicationRevision);
    }
}
