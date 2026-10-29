using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Lifestream.Enums;
using LightlessSync.API.Dto.Intoner.Snapshot;
using LightlessSync.Services;
using LightlessSync.UI.Tooltips;

namespace LightlessSync.UI.Components;

internal sealed record IntonerLocationView(string Address, IReadOnlyList<IntonerWorldRuleView> Rules);
internal sealed record IntonerWorldRuleView(string DataCenter, string Summary)
{
    internal string Details { get; init; } = string.Empty;
}

internal static class IntonerLayoutLocations
{
    private const int VisibleLocations = 20;

    internal static IntonerLocationView[] Format(IReadOnlyList<IntonerLayoutLocationDto> locations, DalamudUtilService data)
        => locations.Select(location => new IntonerLocationView(FormatAddress(location, data.TerritoryData.Value),
            FormatWorlds(location.Worlds, data.DataCenterData.Value, data.WorldData.Value, data.WorldDataCenters.Value)))
            .ToArray();

    internal static string FormatAddress(IntonerLayoutLocationDto location, IReadOnlyDictionary<uint, string> territoryNames)
    {
        var district = ((TerritoryTypeIdHousing)location.TerritoryId).GetResidentialDistrict();
        var territoryId = district == TerritoryTypeIdHousing.None ? location.TerritoryId : (uint)district;
        var name = territoryNames.GetValueOrDefault(territoryId, location.TerritoryName);
        if (string.IsNullOrWhiteSpace(name))
            name = $"Territory #{territoryId}";
        List<string> parts = [IntonerLayoutUiText.ShortName(name)];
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
            if (district != TerritoryTypeIdHousing.None && location.TerritoryId != territoryId)
                parts.Add("Interior");
        }
        return string.Join(" · ", parts);
    }

    internal static IReadOnlyList<IntonerWorldRuleView> FormatWorlds(IntonerLayoutWorldSelectionDto selection,
        IReadOnlyDictionary<uint, string> dataCenterNames, IReadOnlyDictionary<ushort, string> worldNames,
        IReadOnlyDictionary<ushort, uint> worldDataCenters)
    {
        if (selection.AllDataCenters)
            return [new("All data centers", "All worlds")];

        var allWorlds = selection.DataCenterIds.ToHashSet();
        var selectedWorlds = selection.WorldIds.GroupBy(world => worldDataCenters.GetValueOrDefault(world))
            .ToDictionary(static group => group.Key, static group => group.ToArray());
        List<IntonerWorldRuleView> rules = [];
        foreach (var dataCenter in allWorlds.Union(selectedWorlds.Keys))
        {
            var label = dataCenter == 0 ? "Other worlds"
                : dataCenterNames.GetValueOrDefault(dataCenter, $"Data center #{dataCenter}");
            var ids = allWorlds.Contains(dataCenter)
                ? worldDataCenters.Where(pair => pair.Value == dataCenter).Select(static pair => pair.Key)
                : selectedWorlds[dataCenter];
            var names = ids.Distinct().Select(id => id == 0 ? "Unspecified world" : worldNames.GetValueOrDefault(id, $"World #{id}"))
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var worlds = string.Join(", ", names);
            rules.Add(allWorlds.Contains(dataCenter)
                ? new(label, "All worlds") { Details = worlds }
                : names.Length > 4 ? new(label, $"{names.Length:N0} worlds") { Details = worlds } : new(label, worlds));
        }
        return rules.OrderBy(static rule => rule.DataCenter, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static void Draw(string id, IReadOnlyList<IntonerLocationView> locations, int totalLocations)
    {
        using var scope = ImRaii.PushId(id);
        if (locations.Count == 0)
        {
            ImGui.TextDisabled(totalLocations == 0 ? "No authored locations." : $"{totalLocations:N0} locations (details unavailable).");
            return;
        }
        DrawRange(locations, 0, Math.Min(locations.Count, VisibleLocations));
        if (locations.Count > VisibleLocations)
        {
            using var remaining = ImRaii.TreeNode($"{locations.Count - VisibleLocations:N0} more locations");
            if (remaining)
                DrawRange(locations, VisibleLocations, locations.Count);
        }
        if (totalLocations > locations.Count)
            ImGui.TextDisabled($"{totalLocations - locations.Count:N0} more locations");
    }

    internal static void AppendTooltip(TooltipContent content, IReadOnlyList<IntonerLocationView> locations, int totalLocations)
    {
        foreach (var location in locations.Take(VisibleLocations))
        {
            content.Text(location.Address);
            foreach (var rule in location.Rules)
                content.Row(rule.DataCenter, rule.Summary, secondary: true, tone: TooltipTone.Muted);
        }
        var remaining = totalLocations - Math.Min(locations.Count, VisibleLocations);
        if (remaining > 0)
            content.Text($"{remaining:N0} more locations", TooltipTone.Muted);
    }

    private static void DrawRange(IReadOnlyList<IntonerLocationView> locations, int start, int end)
    {
        for (var index = start; index < end; index++)
        {
            using var id = ImRaii.PushId(index);
            var location = locations[index];
            UiSharedService.TextWrapped(location.Address);
            using var table = ImRaii.Table("##worlds", 2, ImGuiTableFlags.SizingStretchProp);
            if (!table)
                continue;
            ImGui.TableSetupColumn("Data center", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("Worlds", ImGuiTableColumnFlags.WidthStretch);
            foreach (var rule in location.Rules)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextDisabled(rule.DataCenter);
                ImGui.TableNextColumn();
                using var ruleId = ImRaii.PushId(rule.DataCenter);
                if (rule.Details.Length == 0)
                    UiSharedService.TextWrapped(rule.Summary);
                else
                {
                    using var expanded = ImRaii.TreeNode(rule.Summary);
                    if (expanded)
                        UiSharedService.TextWrapped(rule.Details);
                }
            }
        }
    }
}
