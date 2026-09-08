using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.Dto.Intoner.Snapshot;
using LightlessSync.Services.Intoner;
using LightlessSync.UI.Components;

namespace LightlessSync.Tests;

public sealed class IntonerLayoutUiTextTests
{
    private static readonly IReadOnlyDictionary<uint, string> TerritoryNames =
        new Dictionary<uint, string>
        {
            [129] = "La Noscea - Limsa Lominsa Lower Decks",
            [339] = "La Noscea - Mist",
            [1041] = "Norvrandt - The Dead Ends",
        };

    [Fact]
    public void Territory_summary_uses_the_short_residential_label()
    {
        var summary = Summary([339], 1, residential: true, nonResidential: false);

        Assert.Equal(
            "Residential · Mist",
            IntonerLayoutUiText.FormatTerritories(summary, TerritoryNames));
    }

    [Fact]
    public void Territory_summary_uses_the_short_non_residential_label()
    {
        var summary = Summary([129], 1, residential: false, nonResidential: true);

        Assert.Equal(
            "Non-residential · Limsa Lominsa Lower Decks",
            IntonerLayoutUiText.FormatTerritories(summary, TerritoryNames));
    }

    [Fact]
    public void Territory_summary_clips_after_three_names()
    {
        var summary = Summary([339, 129, 1041], 28, residential: true, nonResidential: true);

        Assert.Equal(
            "Mixed · Mist, Limsa Lominsa Lower Decks, The Dead Ends, ... (25 more)",
            IntonerLayoutUiText.FormatTerritories(summary, TerritoryNames));
    }

    [Fact]
    public void Authored_location_summary_includes_the_full_house_address()
    {
        var locations = new[]
        {
            new IntonerLayoutLocationDto(
                73,
                "Adamantoise",
                649,
                "Hingashi - Shirogane",
                1,
                24,
                12,
                3),
        };

        Assert.Equal(
            "Residential: Adamantoise · Shirogane · Ward 24 · Plot 12 · Room 3",
            IntonerLayoutUiText.FormatAuthoredLocations(locations, TerritoryNames, 20));
    }

    [Fact]
    public void Authored_location_summary_clips_after_twenty_locations()
    {
        var locations = Enumerable.Range(1, 21)
            .Select(index => new IntonerLayoutLocationDto(
                73,
                "Adamantoise",
                (uint)(1000 + index),
                $"Region - Location {index}",
                0,
                0,
                0,
                0))
            .ToArray();

        var result = IntonerLayoutUiText.FormatAuthoredLocations(
            locations,
            new Dictionary<uint, string>(),
            20);

        Assert.Contains("Location 20", result);
        Assert.DoesNotContain("Location 21", result);
        Assert.EndsWith("... (1 more)", result);
    }

    [Theory]
    [InlineData((int)IntonerLayoutRuntimeState.ActiveHere, true, "Active at this location")]
    [InlineData((int)IntonerLayoutRuntimeState.PresentButInactive, true, "Inactive at this location")]
    [InlineData((int)IntonerLayoutRuntimeState.PresentButInactive, false, "Present but inactive")]
    [InlineData((int)IntonerLayoutRuntimeState.NotForCurrentLocation, false, "Does not affect this location")]
    [InlineData((int)IntonerLayoutRuntimeState.DegradedHere, true, "Some objects failed to load at this location")]
    [InlineData((int)IntonerLayoutRuntimeState.NotInstalled, null, "Not installed")]
    [InlineData((int)IntonerLayoutRuntimeState.Unknown, true, "Affects this location")]
    [InlineData((int)IntonerLayoutRuntimeState.Unknown, false, "Does not affect this location")]
    [InlineData((int)IntonerLayoutRuntimeState.Unknown, null, "Runtime state unknown")]
    public void Location_status_combines_catalog_and_runtime_observations(
        int runtime,
        bool? affectsCurrentLocation,
        string expected)
    {
        Assert.Equal(
            expected,
            IntonerLayoutUiText.FormatLocationStatus(
                (IntonerLayoutRuntimeState)runtime,
                affectsCurrentLocation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_Intoner_tooltip_explains_installation_and_saved_subscriptions(bool subscribed)
    {
        var state = new IntonerLayoutUiState(
            Summary([339], 1, residential: true, nonResidential: false),
            subscribed, false, false, null, "Runtime state unknown", string.Empty, null);

        var hint = IntonerLayoutUiText.FormatDependencyHint(state);

        Assert.Contains("Install Intoner to load this layout", hint, StringComparison.Ordinal);
        Assert.Contains("enable/update it if already installed", hint, StringComparison.Ordinal);
        Assert.Contains(subscribed ? "Your subscription is saved" : "You can subscribe now", hint, StringComparison.Ordinal);
        Assert.True(IntonerLayoutReceiveIntentUi.CanToggle(state));
        Assert.Equal(subscribed
                ? "Click to unsubscribe from this layout."
                : "Click to subscribe to this published layout.",
            IntonerLayoutReceiveIntentUi.FormatToggleAction(state, inputEnabled: true));
        Assert.Empty(IntonerLayoutUiText.FormatDependencyHint(state with { IsIntonerAvailable = true }));
    }

    private static IntonerLayoutSummaryDto Summary(
        IReadOnlyList<uint> previewTerritoryIds,
        int territoryCount,
        bool residential,
        bool nonResidential)
        => new(
            new IntonerLayoutRefDto(Guid.NewGuid(), 1, 1, new string('a', 64)),
            "Layout",
            null,
            1,
            0,
            0,
            1,
            DateTimeOffset.UnixEpoch,
            IntonerLayoutPublicationAvailability.Available,
            PreviewTerritoryIds: previewTerritoryIds,
            TerritoryCount: territoryCount,
            HasResidentialLocations: residential,
            HasNonResidentialLocations: nonResidential);
}
