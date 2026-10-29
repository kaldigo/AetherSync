using Dalamud.Interface;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.Services.Intoner;
using LightlessSync.UI.Tooltips;

namespace LightlessSync.UI.Components;

internal static class IntonerLayoutUiText
{
    internal static string FormatLocationStatus(
        IntonerLayoutRuntimeState runtime,
        bool? affectsCurrentLocation)
        => runtime switch
        {
            IntonerLayoutRuntimeState.ActiveHere => "Active at this location",
            IntonerLayoutRuntimeState.PresentButInactive when affectsCurrentLocation == true =>
                "Inactive at this location",
            IntonerLayoutRuntimeState.PresentButInactive => "Present but inactive",
            IntonerLayoutRuntimeState.NotForCurrentLocation => "Does not affect this location",
            IntonerLayoutRuntimeState.DegradedHere => "Some objects failed to load at this location",
            IntonerLayoutRuntimeState.NotInstalled => "Not installed",
            _ when affectsCurrentLocation == true => "Affects this location",
            _ when affectsCurrentLocation == false => "Does not affect this location",
            _ => string.Empty,
        };

    internal static TooltipContent BuildTooltip(
        IntonerLayoutUiState state,
        string? action = null)
    {
        TooltipContent content = new(state.Summary?.Name, FontAwesomeIcon.Home);
        if (state.Summary is { } summary)
        {
            if (!string.IsNullOrWhiteSpace(summary.Description))
                content.Text(summary.Description);
            content.Section("Layout")
                .Row("Objects", summary.ObjectCount.ToString("N0"))
                .Row("Mod files", summary.ResourceCount.ToString("N0"))
                .Row("Download size", UiSharedService.ByteToString(summary.TotalResourceBytes))
                .Section("Location");
            if (state.Locations.Count > 0)
                IntonerLayoutLocations.AppendTooltip(content, state.Locations, summary.LocationCount);
            else
                content.Text(state.TerritorySummary.Length > 0
                    ? state.TerritorySummary
                    : $"{summary.LocationCount:N0} location{(summary.LocationCount == 1 ? string.Empty : "s")}", TooltipTone.Muted);
        }
        else
            content.Text("No layout is currently published.");

        if (!state.IsIntonerAvailable || !string.IsNullOrWhiteSpace(state.LocationStatus)
            || !string.IsNullOrWhiteSpace(state.StatusMessage) || !string.IsNullOrWhiteSpace(state.ServerUnavailableReason))
            content.Section("Status");
        if (!state.IsIntonerAvailable)
        {
            content.Row("Intoner", "Unavailable", tone: TooltipTone.Warning)
                .Row("Subscription", state.ReceiveIntent ? "Subscribed" : "Not subscribed")
                .Text(FormatDependencyHint(state), TooltipTone.Muted);
        }
        else
        {
            content.Text(state.LocationStatus, TooltipTone.Muted);
            if (!string.IsNullOrWhiteSpace(state.StatusMessage))
                content.Text(state.StatusMessage);
        }
        if (!string.IsNullOrWhiteSpace(state.ServerUnavailableReason))
            content.Warning(state.ServerUnavailableReason);
        if (!string.IsNullOrWhiteSpace(action))
            content.Shortcut("Left click", action);
        return content;
    }

    internal static string FormatDependencyHint(IntonerLayoutUiState state)
    {
        if (state.IsIntonerAvailable)
            return string.Empty;

        const string installHint = "Install Intoner to load this layout, or enable/update it if already installed. ";
        return installHint + (state.ReceiveIntent
            ? "Your subscription is saved; the layout can load once Intoner is available."
            : "You can subscribe now; the layout can load once Intoner is available.");
    }

    internal static string FormatTerritories(
        IntonerLayoutSummaryDto? summary,
        IReadOnlyDictionary<uint, string> territoryNames)
    {
        if (summary is null || summary.TerritoryCount <= 0)
            return string.Empty;

        var category = (summary.HasResidentialLocations, summary.HasNonResidentialLocations) switch
        {
            (true, true) => "Mixed",
            (true, false) => "Residential",
            (false, true) => "Non-residential",
            _ => "Locations",
        };
        var names = (summary.PreviewTerritoryIds ?? [])
            .Take(IntonerLayoutSummaryDto.MaxPreviewTerritories)
            .Select(id => territoryNames.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name)
                ? ShortName(name)
                : $"Territory #{id}")
            .ToArray();
        var remaining = Math.Max(0, summary.TerritoryCount - names.Length);
        var preview = string.Join(", ", names);
        if (names.Length == 0)
            return $"{category} · {summary.TerritoryCount:N0} territories";
        if (remaining > 0)
            preview = string.Concat(preview, ", ... (", remaining.ToString("N0"), " more)");

        return $"{category} · {preview}";
    }

    internal static string ShortName(string name)
    {
        var separator = name.LastIndexOf(" - ", StringComparison.Ordinal);
        return separator < 0 ? name : name[(separator + 3)..];
    }
}
