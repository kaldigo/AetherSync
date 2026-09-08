using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Lifestream.Enums;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.Dto.Intoner.Snapshot;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Intoner;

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
            _ => "Runtime state unknown",
        };

    internal static void DrawTooltip(
        UiSharedService uiSharedService,
        IntonerLayoutUiState state,
        string? action = null)
    {
        var wrapPosition = ImGui.GetCursorPosX() + (ImGui.GetFontSize() * 16f);
        ImGui.PushTextWrapPos(wrapPosition);
        try
        {
            if (state.Summary is { } summary)
            {
                using (uiSharedService.TooltipTitleFont.Push())
                    ImGui.TextUnformatted(summary.Name);
                if (!string.IsNullOrWhiteSpace(summary.Description))
                    ImGui.TextUnformatted(summary.Description);

                using (ImRaii.PushColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]))
                {
                    ImGui.TextUnformatted(
                        $"{summary.ObjectCount:N0} objects · {summary.ResourceCount:N0} mod files · {UiSharedService.ByteToString(summary.TotalResourceBytes)}{Environment.NewLine}"
                        + (state.TerritorySummary.Length > 0
                            ? state.TerritorySummary
                            : $"{summary.LocationCount:N0} location{(summary.LocationCount == 1 ? string.Empty : "s")}"));
                }
            }
            else
            {
                ImGui.TextUnformatted("No layout is currently published.");
            }

            DrawGap();
            ImGui.TextUnformatted(state.LocationStatus);
            var dependencyHint = FormatDependencyHint(state);
            if (dependencyHint.Length > 0)
                ImGui.TextUnformatted(dependencyHint);
            if (!string.IsNullOrWhiteSpace(state.ServerUnavailableReason))
                ImGui.TextUnformatted(state.ServerUnavailableReason);
            if (!string.IsNullOrWhiteSpace(state.StatusMessage))
                ImGui.TextUnformatted(state.StatusMessage);

            if (!string.IsNullOrWhiteSpace(action))
            {
                DrawGap();
                ImGui.TextUnformatted(action);
            }
        }
        finally
        {
            ImGui.PopTextWrapPos();
        }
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

    private static void DrawGap()
        => ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (3f * ImGuiHelpers.GlobalScale));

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
        if (remaining > 0)
            preview = string.Concat(preview, ", ... (", remaining.ToString("N0"), " more)");

        return preview.Length == 0 ? category : $"{category} · {preview}";
    }

    internal static string FormatAuthoredLocations(
        IReadOnlyList<IntonerLayoutLocationDto> locations,
        IReadOnlyDictionary<uint, string> territoryNames,
        int maximumLocations)
    {
        if (locations.Count == 0)
            return string.Empty;

        var residential = locations.Any(IsResidential);
        var nonResidential = locations.Any(location => !IsResidential(location));
        var category = (residential, nonResidential) switch
        {
            (true, true) => "Mixed",
            (true, false) => "Residential",
            (false, true) => "Non-residential",
            _ => "Locations",
        };
        var displayed = locations
            .Take(maximumLocations)
            .Select(location => FormatLocation(location, territoryNames))
            .ToArray();
        var remaining = locations.Count - displayed.Length;
        var result = $"{category}: {string.Join(", ", displayed)}";
        if (remaining > 0)
            result += $", ... ({remaining:N0} more)";
        return result;
    }

    private static string FormatLocation(
        IntonerLayoutLocationDto location,
        IReadOnlyDictionary<uint, string> territoryNames)
    {
        var district = ((TerritoryTypeIdHousing)location.TerritoryId).GetResidentialDistrict();
        if (TryFormatEstateAddress(location, district, out var estateAddress))
            return estateAddress;

        var territoryId = district == TerritoryTypeIdHousing.None
            ? location.TerritoryId
            : (uint)district;
        var territory = territoryNames.TryGetValue(territoryId, out var knownName)
                        && !string.IsNullOrWhiteSpace(knownName)
            ? ShortName(knownName)
            : !string.IsNullOrWhiteSpace(location.TerritoryName)
                ? ShortName(location.TerritoryName)
                : $"Territory #{territoryId}";
        var parts = new List<string>
        {
            string.IsNullOrWhiteSpace(location.WorldName)
                ? $"World #{location.WorldId}"
                : location.WorldName.Trim(),
            territory,
        };
        if (location.WardId != 0)
            parts.Add($"Ward {location.WardId:N0}");
        if (location.DivisionId == 2)
            parts.Add("Subdivision");
        else if (location.DivisionId > 2)
            parts.Add($"Division {location.DivisionId:N0}");
        if (location.HouseId == 100)
            parts.Add(location.RoomId == 0 ? "Apartments" : $"Apartment {location.RoomId:N0}");
        else
        {
            if (location.HouseId != 0)
                parts.Add($"Plot {location.HouseId:N0}");
            if (location.RoomId != 0)
                parts.Add($"Room {location.RoomId:N0}");
        }
        return string.Join(" · ", parts);
    }

    private static bool TryFormatEstateAddress(
        IntonerLayoutLocationDto location,
        TerritoryTypeIdHousing district,
        out string formatted)
    {
        formatted = string.Empty;
        if (location.WorldId == 0
            || district == TerritoryTypeIdHousing.None
            || location.WardId is 0 or > byte.MaxValue)
        {
            return false;
        }

        EstateAddress address;
        if (location.HouseId is >= 1 and <= 60)
        {
            address = EstateAddress.House(
                location.WorldId,
                district,
                (byte)location.WardId,
                (byte)location.HouseId);
        }
        else if (location.HouseId == 100
                 && location.RoomId <= ushort.MaxValue
                 && location.DivisionId is 1 or 2)
        {
            address = EstateAddress.Apartment(
                location.WorldId,
                district,
                (byte)location.WardId,
                location.DivisionId == 2
                    ? EstateApartmentDivision.Subdivision
                    : EstateApartmentDivision.Main,
                (ushort)location.RoomId);
        }
        else
        {
            return false;
        }

        if (!address.IsValid)
            return false;

        formatted = address.ToDisplayString(location.WorldName);
        if (address.Kind == EstateKind.House && location.RoomId != 0)
            formatted += $" · Room {location.RoomId:N0}";
        return true;
    }

    private static bool IsResidential(IntonerLayoutLocationDto location)
        => ((TerritoryTypeIdHousing)location.TerritoryId).GetResidentialDistrict()
               != TerritoryTypeIdHousing.None
           || location.DivisionId != 0
           || location.WardId != 0
           || location.HouseId != 0
           || location.RoomId != 0;

    private static string ShortName(string name)
    {
        var separator = name.LastIndexOf(" - ", StringComparison.Ordinal);
        return separator < 0 ? name : name[(separator + 3)..];
    }
}
