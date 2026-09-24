using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Enum;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.UI.Style;
using System.Linq;
using System.Numerics;

namespace LightlessSync.UI.CommunityBoard;

public partial class CommunityBoardUi
{
    private static readonly string[] NsfwLabels = { "Show all", "SFW only", "NSFW only" };

    private void DrawToolbar()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var accent = UIColors.Get("LightlessPurple");

        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(10f, 7f) * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(10f, 6f) * scale))
        using (ImRaii.PushColor(ImGuiCol.FrameBg, new Vector4(0.10f, 0.10f, 0.13f, 0.85f)))
        using (ImRaii.PushColor(ImGuiCol.Border, accent with { W = 0.20f }))
        {
            DrawWorldFilterCombo();
            ImGui.SameLine();
            DrawSearch();
            ImGui.SameLine();
            DrawNsfwCombo();
            ImGui.SameLine();
            DrawResetFiltersButton();
            ImGui.SameLine();
            DrawRefreshButton();

            if (_apiController.IsModeratorOrAdmin)
            {
                ImGui.SameLine();
                DrawAdminViewToggle();
            }
        }
    }

    private void DrawAdminViewToggle()
    {
        var label = _adminView ? "Admin View: ON" : "Admin View";
        using (ImRaii.PushColor(ImGuiCol.Button, _adminView
                   ? UIColors.Get("LightlessYellow") with { W = 0.30f }
                   : new Vector4(0.18f, 0.18f, 0.21f, 0.85f)))
        using (ImRaii.PushColor(ImGuiCol.ButtonHovered, UIColors.Get("LightlessYellow") with { W = 0.40f }))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.UserShield, label))
            {
                _adminView = !_adminView;
                RecomputeEffectiveWorldFilters();
            }
        }
        if (ImGui.IsItemHovered())
        {
            UiSharedService.DrawLightlessTooltipText(_adminView
                ? "Admin View is ON. Showing every posting regardless of world. Click to return to normal."
                : "Show every posting (bypasses world filtering). Available because you are a moderator/admin.");
        }
    }

    private void DrawWorldFilterCombo()
    {
        var scale = ImGuiHelpers.GlobalScale;
        IReadOnlySet<World> visible = _manager.VisibleWorlds;
        var unreachable = _worldFilters.Count - _effectiveWorldFilters.Count;
        var inactive = _worldFilters.Count > 0 && _effectiveWorldFilters.Count == 0;

        var preview = (_worldFilters.Count, inactive) switch
        {
            (0, _) => "All worlds",
            (_, true) => "All worlds (saved filter unavailable)",
            (1, _) => _worldFilters.First().ToString(),
            _ => $"{_worldFilters.Count} worlds selected",
        };

        ImGui.SetNextItemWidth(220f * scale);
        if (!ImGui.BeginCombo("##posting_world_filter", preview))
        {
            if (unreachable > 0 && ImGui.IsItemHovered())
            {
                UiSharedService.DrawLightlessTooltipText(inactive
                    ? "Your saved world filter is not reachable from this world, so every visible posting is shown. Open the list to clear it."
                    : $"{unreachable} saved world(s) are not reachable from this world and are being ignored.");
            }

            return;
        }

        if (ImGui.Selectable("All worlds (clear)", _worldFilters.Count == 0))
        {
            _worldFilters.Clear();
            OnWorldFiltersChanged();
        }
        ImGui.Separator();

        foreach (var (datacenter, dcWorlds) in FfxivTravelMap.WorldsByDatacenter)
        {
            var worldsHere = dcWorlds.Where(visible.Contains).ToList();
            if (worldsHere.Count == 0)
                continue;

            DrawDatacenterRow(datacenter, worldsHere);

            using (ImRaii.PushIndent())
            {
                foreach (var world in worldsHere)
                {
                    var selected = _worldFilters.Contains(world);
                    if (ImGui.Checkbox($"{world}##world_filter_{world}", ref selected))
                    {
                        if (selected) _worldFilters.Add(world);
                        else _worldFilters.Remove(world);
                        OnWorldFiltersChanged();
                    }
                }
            }
        }

        DrawUnreachableWorldFilters(visible);

        ImGui.EndCombo();
    }

    private void DrawUnreachableWorldFilters(IReadOnlySet<World> visible)
    {
        if (visible.Count == 0 || (_adminView && _apiController.IsModeratorOrAdmin))
            return;

        var stale = _worldFilters.Where(w => !visible.Contains(w)).ToList();
        if (stale.Count == 0)
            return;

        ImGui.Separator();
        using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
            ImGui.TextUnformatted("Not reachable from this world");

        using (ImRaii.PushIndent())
        {
            foreach (var world in stale)
            {
                var selected = true;
                if (ImGui.Checkbox($"{world}##world_filter_stale_{world}", ref selected))
                {
                    _worldFilters.Remove(world);
                    OnWorldFiltersChanged();
                }
            }
        }
    }

    private void DrawDatacenterRow(Datacenter datacenter, IReadOnlyList<World> worldsHere)
    {
        var selectedCount = worldsHere.Count(_worldFilters.Contains);
        var allSelected = selectedCount == worldsHere.Count;
        var label = selectedCount == 0
            ? datacenter.ToString()
            : $"{datacenter} ({selectedCount}/{worldsHere.Count})";

        var dcChecked = allSelected;
        using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessPurpleActive")))
        {
            if (ImGui.Checkbox($"{label}##dc_filter_{datacenter}", ref dcChecked))
            {
                if (dcChecked)
                {
                    foreach (var world in worldsHere) _worldFilters.Add(world);
                }
                else
                {
                    foreach (var world in worldsHere) _worldFilters.Remove(world);
                }

                OnWorldFiltersChanged();
            }
        }
        if (ImGui.IsItemHovered())
        {
            UiSharedService.DrawLightlessTooltipText(allSelected
                ? $"Deselect all worlds in {datacenter}."
                : $"Select all worlds in {datacenter}.");
        }
    }

    private void DrawSearch()
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.SetNextItemWidth(240f * scale);
        ImGui.InputTextWithHint("##posting_search", "Search titles…", ref _searchQuery, 80);
    }

    private void DrawNsfwCombo()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var idx = (int)_nsfwFilter;
        ImGui.SetNextItemWidth(130f * scale);
        if (ImGui.Combo("##posting_nsfw_filter", ref idx, NsfwLabels, NsfwLabels.Length))
        {
            _nsfwFilter = (CommunityBoardNsfwFilter)idx;
            PersistFilters();
        }
    }

    private void DrawResetFiltersButton()
    {
        var hasFilters = HasActiveFilters;
        using (ImRaii.Disabled(!hasFilters))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Eraser, "Reset"))
                ResetFilters();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            UiSharedService.DrawLightlessTooltipText(hasFilters
                ? "Clear the world, search and SFW/NSFW filters, and forget the saved defaults."
                : "No filters are active.");
        }
    }

    private void DrawRefreshButton()
    {
        var remaining = _manager.TimeUntilNextRefresh();
        var onCooldown = remaining > TimeSpan.Zero;
        var seconds = (int)Math.Ceiling(remaining.TotalSeconds);

        var label = _isManualRefreshing
            ? "Refreshing…"
            : onCooldown
                ? $"Refresh ({seconds}s)"
                : "Refresh";

        using (ImRaii.Disabled(_isManualRefreshing || onCooldown))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Sync, label))
                _ = RefreshAsync();
        }

        if (onCooldown && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            UiSharedService.DrawLightlessTooltipText($"To prevent spam, you can refresh again in {seconds}s.");
        }
    }

}
