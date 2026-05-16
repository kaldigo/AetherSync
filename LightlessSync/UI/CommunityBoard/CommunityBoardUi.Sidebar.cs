using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Enum;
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
            }
        }
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(_adminView
                ? "Admin View is ON. Showing every posting regardless of world. Click to return to normal."
                : "Show every posting (bypasses world filtering). Available because you are a moderator/admin.");
        }
    }

    private void DrawWorldFilterCombo()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var visible = ResolveVisibleWorlds();

        var preview = _worldFilters.Count switch
        {
            0 => "All worlds",
            1 => _worldFilters.First().ToString(),
            _ => $"{_worldFilters.Count} worlds selected",
        };

        ImGui.SetNextItemWidth(220f * scale);
        if (!ImGui.BeginCombo("##posting_world_filter", preview))
            return;

        if (ImGui.Selectable("All worlds (clear)", _worldFilters.Count == 0))
            _worldFilters.Clear();
        ImGui.Separator();

        foreach (var world in visible)
        {
            var selected = _worldFilters.Contains(world);
            if (ImGui.Checkbox($"{world}##world_filter_{world}", ref selected))
            {
                if (selected) _worldFilters.Add(world);
                else _worldFilters.Remove(world);
            }
        }

        ImGui.EndCombo();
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
            _nsfwFilter = (NsfwFilter)idx;
    }

    private void DrawRefreshButton()
    {
        var label = _isManualRefreshing ? "Refreshing…" : "Refresh";
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Sync, label))
            _ = RefreshAsync();
    }

    private IReadOnlyList<World> ResolveVisibleWorlds()
    {
        var player = ResolvePlayerWorld();
        if (player is null) return Array.Empty<World>();
        return FfxivTravelMap.GetVisibleWorlds(player.Value);
    }
}
