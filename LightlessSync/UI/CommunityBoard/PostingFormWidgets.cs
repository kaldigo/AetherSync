using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lifestream.Enums;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Group;
using LightlessSync.Services.Profiles;
using LightlessSync.UI.Style;
using LightlessSync.UI.Tags;
using LightlessSync.WebAPI;
using System.Numerics;

namespace LightlessSync.UI.CommunityBoard;

internal static class PostingFormWidgets
{
    public const int MaxTitleLength = 60;
    public const int MaxDescriptionLength = 1500;
    public const int MaxSelectedTags = 5;

    private static readonly string[] _titleHints =
    [
        "ie. Party at Bunny's House!",
        "ie. Bunny's Bonfire Bonanza!",
        "ie. Raccoon's Cyberpunk Beach Party",
        "ie. Goblin Forest Feast",
        "ie. Honk Music Festival",
        "ie. Cake Eating Contest",
        "ie. Zura's DSR prog",
    ];
    private static string _titleHint = _titleHints[Random.Shared.Next(_titleHints.Length)];

    public static void RerollTitleHint()
        => _titleHint = _titleHints[Random.Shared.Next(_titleHints.Length)];

    public static void TitleInput(string id, ref string title)
    {
        ImGui.TextUnformatted("Title");
        ImGui.SameLine();
        var len = title?.Length ?? 0;

        var color = len >= MaxTitleLength
            ? UIColors.Get("LightlessYellow")
            : len >= MaxTitleLength - 10
                ? UIColors.Get("LightlessYellow") with { W = 0.7f }
                : new Vector4(0.55f, 0.55f, 0.62f, 0.75f);
        using (ImRaii.PushColor(ImGuiCol.Text, color))
            ImGui.TextUnformatted($"({len} / {MaxTitleLength})");

        title ??= string.Empty;
        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextWithHint(id, _titleHint, ref title, MaxTitleLength);

        if (len >= MaxTitleLength)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
                ImGui.TextUnformatted("Title is at the 60 character limit.");
        }
    }

    public static void DescriptionInput(string id, ref string description)
    {
        ImGui.TextUnformatted("Description");
        ImGui.SameLine();
        var len = description?.Length ?? 0;

        var color = len >= MaxDescriptionLength
            ? UIColors.Get("LightlessYellow")
            : len >= MaxDescriptionLength - 150
                ? UIColors.Get("LightlessYellow") with { W = 0.7f }
                : new Vector4(0.55f, 0.55f, 0.62f, 0.75f);
        using (ImRaii.PushColor(ImGuiCol.Text, color))
            ImGui.TextUnformatted($"({len} / {MaxDescriptionLength})");

        description ??= string.Empty;
        ImGui.InputTextMultiline(id, ref description, MaxDescriptionLength,
            new Vector2(-1f, 120f * ImGuiHelpers.GlobalScale));

        if (len >= MaxDescriptionLength)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
                ImGui.TextUnformatted($"Description is at the {MaxDescriptionLength} character limit.");
        }
    }

    public static void WorldPicker(string id, ref World selected, IReadOnlyList<World> visibleWorlds)
    {
        var visibleSet = visibleWorlds as HashSet<World> ?? visibleWorlds.ToHashSet();
        var preview = visibleSet.Contains(selected) ? selected.ToString() : "Select a world";

        ImGui.SetNextItemWidth(-1f);
        if (!ImGui.BeginCombo(id, preview))
            return;

        var first = true;
        foreach (var (datacenter, dcWorlds) in FfxivTravelMap.WorldsByDatacenter)
        {
            var worldsHere = dcWorlds.Where(visibleSet.Contains).ToList();
            if (worldsHere.Count == 0)
                continue;

            if (!first)
                ImGuiHelpers.ScaledDummy(3f);
            first = false;

            using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessPurpleActive") with { W = 0.9f }))
                ImGui.TextUnformatted(datacenter.ToString().ToUpperInvariant());
            ImGui.Separator();

            using (ImRaii.PushIndent())
            {
                foreach (var world in worldsHere)
                {
                    if (ImGui.Selectable($"{world}##wp_{world}", world == selected))
                        selected = world;
                }
            }
        }

        ImGui.EndCombo();
    }

    public static void Section(string label, Action drawBody)
    {
        using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.70f, 0.72f, 0.80f, 0.95f)))
            ImGui.TextUnformatted(label.ToUpperInvariant());
        ImGuiHelpers.ScaledDummy(4f);
        drawBody();
        ImGuiHelpers.ScaledDummy(8f);
    }

    public static void DateTimeRow(string label, ref DateTimeOffset value, bool disabled = false)
    {
        using var _ = ImRaii.PushId($"##dt_{label}");

        ImGui.TextUnformatted(label);

        using (ImRaii.Disabled(disabled))
        {
            DateTimeSelectionWidgets.DateTimePickerInLocalZone($"##dtselector_{label}", ref value);
        }

        var relative = FormatRelative(value - DateTimeOffset.Now);
        using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.7f))
            ImGui.TextUnformatted($"{value.ToLocalTime():dddd, MMMM d yyyy 'at' h:mm tt}  ({relative})");
    }

    private static string FormatRelative(TimeSpan delta)
    {
        if (delta.TotalSeconds < 0)
            return "in the past";
        if (delta.TotalMinutes < 1)
            return "any moment";
        if (delta.TotalHours < 1)
            return $"in {(int)delta.TotalMinutes} min";
        if (delta.TotalHours < 24)
            return $"in {(int)delta.TotalHours} h {delta.Minutes} min";
        return $"in {(int)delta.TotalDays} d {delta.Hours} h";
    }
    

    public static void TagPicker(string id, HashSet<int> selected)
    {
        var counterColor = selected.Count >= MaxSelectedTags
            ? UIColors.Get("LightlessYellow")
            : new Vector4(0.55f, 0.55f, 0.62f, 0.75f);
        using (ImRaii.PushColor(ImGuiCol.Text, counterColor))
            ImGui.TextUnformatted($"({selected.Count} / {MaxSelectedTags})");

        var lib = ProfileTagService.GetTagLibrary();
        using var pad = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12f, 12f) * ImGuiHelpers.GlobalScale);
        using var box = ImRaii.Child(id, new Vector2(-1, 176f * ImGuiHelpers.GlobalScale), true);
        if (!box) return;

        var rowWidth = ImGui.GetContentRegionAvail().X;
        var pillPad = 8f * ImGuiHelpers.GlobalScale;
        var cursorX = 0f;
        var atLimit = selected.Count >= MaxSelectedTags;

        foreach (var (tagId, def) in lib)
        {
            var label = !string.IsNullOrEmpty(def.Text) ? def.Text! : $"#{tagId}";
            var size = ImGui.CalcTextSize(label);
            var w = size.X + (pillPad * 2f) + (16f * ImGuiHelpers.GlobalScale);
            if (cursorX > 0 && cursorX + w > rowWidth)
            {
                ImGui.NewLine();
                cursorX = 0f;
            }

            var isSelected = selected.Contains(tagId);
            var disabled = atLimit && !isSelected;
            using (ImRaii.Disabled(disabled))
            using (ImRaii.PushColor(ImGuiCol.Button, isSelected
                       ? (def.BorderColor ?? new Vector4(0.42f, 0.42f, 0.66f, 0.85f))
                       : new Vector4(0.16f, 0.16f, 0.19f, 0.85f)))
            using (ImRaii.PushColor(ImGuiCol.ButtonHovered, def.BorderColor ?? new Vector4(0.55f, 0.55f, 0.78f, 0.85f)))
            using (ImRaii.PushColor(ImGuiCol.ButtonActive, def.BorderColor ?? new Vector4(0.55f, 0.55f, 0.78f, 0.9f)))
            using (ImRaii.PushColor(ImGuiCol.Text, isSelected
                       ? new Vector4(1f, 1f, 1f, 1f)
                       : (def.TextColor ?? new Vector4(0.85f, 0.85f, 0.92f, 1f))))
            {
                if (ImGui.Button($"{(isSelected ? "✓ " : string.Empty)}{label}##pick_{tagId}"))
                {
                    if (isSelected) selected.Remove(tagId);
                    else if (selected.Count < MaxSelectedTags) selected.Add(tagId);
                }
            }
            ImGui.SameLine(0f, 4f);
            cursorX += w + 4f;
        }
        ImGui.NewLine();
    }

    public static void GroupAttachSection(
        PostingFormState state,
        IReadOnlyList<GroupFullInfoDto> ownedGroups,
        bool editMode,
        bool originallyAttached = false)
    {
        var locked = editMode && originallyAttached;
        var canDetach = !editMode;

        using (ImRaii.Disabled(locked))
        {
            var attachToggle = state.AttachGroup;
            if (ImGui.Checkbox("Attach a syncshell", ref attachToggle))
            {
                if (canDetach || attachToggle)
                    state.AttachGroup = attachToggle;
            }
        }

        if (locked)
        {
            using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.6f))
                ImGui.TextWrapped("The syncshell is locked once a post has one attached. Only the temporary password is editable below.");
        }
        else if (editMode && state.AttachGroup)
        {
            using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.6f))
                ImGui.TextWrapped("Heads up - once you save this posting with a syncshell attached, you won't be able to remove or swap it.");
        }

        if (!state.AttachGroup) return;

        using (ImRaii.Disabled(locked))
        {
            if (ImGui.RadioButton("Owned syncshell", !state.AttachTempGroup))
                state.AttachTempGroup = false;
            ImGui.SameLine();
            if (ImGui.RadioButton("Temporary syncshell", state.AttachTempGroup))
                state.AttachTempGroup = true;
        }

        ImGuiHelpers.ScaledDummy(2f);

        if (!state.AttachTempGroup)
        {
            using (ImRaii.Disabled(locked))
            {
                if (ownedGroups.Count == 0)
                {
                    using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.65f))
                        ImGui.TextWrapped("You don't own any syncshells yet. Create one first.");
                    return;
                }

                var labels = ownedGroups.Select(g => g.GroupAliasOrGID).ToArray();
                var values = ownedGroups.Select(g => g.Group.GID).ToArray();
                var current = Array.IndexOf(values, state.SelectedOwnedGroupGid);
                if (current < 0) { current = 0; state.SelectedOwnedGroupGid = values[0]; }

                ImGui.SetNextItemWidth(-1f);
                if (ImGui.Combo("##posting_group_combo", ref current, labels, labels.Length))
                {
                    state.SelectedOwnedGroupGid = values[current];
                }
            }
        }
        else
        {
            using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.85f))
            using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
                ImGui.TextWrapped("A temporary syncshell will be created 12 hours before the start time of the posting, or at the moment of posting if the event is sooner (max lifetime 36 hours).");
            using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.75f))
            {
                ImGui.BulletText("It will appear as \"EVT-\" instead of \"LLS-\" in syncshell lists.");
                ImGui.BulletText("It starts OPEN for invite; you can restrict joining from the syncshell admin menu after it is created.");
                ImGui.BulletText("There is no user cap for temporary syncshells.");
            }
            ImGuiHelpers.ScaledDummy(4f);

            ImGui.TextUnformatted("Temporary syncshell password");
            ImGui.SameLine();
            using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.55f, 0.55f, 0.60f, 0.85f)))
                ImGui.TextUnformatted("(optional)");
            ImGui.SetNextItemWidth(-1f);
            ImGui.InputTextWithHint("##temp_group_pw", "Leave empty for no password", ref state.TempGroupPassword, 64);
        }
    }

    private static readonly string[] LocationKindLabels = { "None", "House", "Aetheryte", "Custom" };
    private static readonly string[] HouseKindLabels = { "Plot", "Apartment" };
    private static readonly string[] DistrictLabels =
    {
        "Mist", "Empyreum", "Shirogane", "Lavender Beds", "Goblet",
    };
    private static readonly ProfileHousingDistrict[] DistrictOrder =
    {
        ProfileHousingDistrict.Mist,
        ProfileHousingDistrict.Empyreum,
        ProfileHousingDistrict.Shirogane,
        ProfileHousingDistrict.LavenderBeds,
        ProfileHousingDistrict.Goblet,
    };

    public static void LocationSection(PostingFormState state)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var kindIdx = (int)state.LocationKind;
        ImGui.SetNextItemWidth(180f * scale);
        if (ImGui.Combo("Location type##posting_loc_kind", ref kindIdx, LocationKindLabels, LocationKindLabels.Length))
            state.LocationKind = (PostingLocationKind)kindIdx;

        switch (state.LocationKind)
        {
            case PostingLocationKind.None:
                using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.55f))
                    ImGui.TextWrapped("No location attached.");
                break;
            case PostingLocationKind.House:
                DrawHouseLocation(state, scale);
                break;
            case PostingLocationKind.Aetheryte:
                DrawAetheryteLocation(state, scale);
                break;
            case PostingLocationKind.Custom:
                DrawCustomLocation(state);
                break;
        }
    }

    private static void DrawHouseLocation(PostingFormState state, float scale)
    {
        ImGuiHelpers.ScaledDummy(2f);

        var kindIdx = (int)state.HouseKind;
        ImGui.SetNextItemWidth(150f * scale);
        if (ImGui.Combo("Type##posting_house_kind", ref kindIdx, HouseKindLabels, HouseKindLabels.Length))
            state.HouseKind = (PostingHouseKind)kindIdx;

        var districtIdx = Array.IndexOf(DistrictOrder, state.HouseDistrict);
        if (districtIdx < 0) districtIdx = 0;
        ImGui.SetNextItemWidth(180f * scale);
        if (ImGui.Combo("District##posting_house_district", ref districtIdx, DistrictLabels, DistrictLabels.Length))
            state.HouseDistrict = DistrictOrder[districtIdx];

        var ward = state.HouseWard;
        ImGui.SetNextItemWidth(120f * scale);
        if (ImGui.InputInt("Ward##posting_house_ward", ref ward, 1, 1))
            state.HouseWard = Math.Clamp(ward, 1, 30);

        if (state.HouseKind == PostingHouseKind.Plot)
        {
            var plot = state.HousePlot;
            ImGui.SetNextItemWidth(120f * scale);
            if (ImGui.InputInt("Plot##posting_house_plot", ref plot, 1, 1))
                state.HousePlot = Math.Clamp(plot, 1, 60);
        }
        else
        {
            var room = state.HouseRoom;
            ImGui.SetNextItemWidth(120f * scale);
            if (ImGui.InputInt("Room##posting_house_room", ref room, 1, 1))
                state.HouseRoom = Math.Max(1, room);

            ImGui.Checkbox("Subdivision apartment##posting_apt_sub", ref state.ApartmentSubdivision);
        }

        ImGui.Checkbox("Locked##posting_house_locked", ref state.HouseLocked);

        if (state.HouseKind == PostingHouseKind.Plot)
        {
            if (ImGui.Button("Load Personal Estate"))
            {
                var houseId = HousingManager.GetOwnedHouseId(EstateType.PersonalEstate);
                if (houseId.TerritoryTypeId != 0xFFFF
                    && ProfileHousingAddress.TryGetDistrict((TerritoryTypeIdHousing)houseId.TerritoryTypeId, out var district))
                {
                    state.HouseDistrict = district;
                    state.HouseWard = houseId.WardIndex + 1;
                    state.HousePlot = houseId.PlotIndex + 1;
                    state.HouseKind = PostingHouseKind.Plot;
                }
            }
            
            ImGui.SameLine();

            if (ImGui.Button("Load Freecompany Estate"))
            {
                var houseId = HousingManager.GetOwnedHouseId(EstateType.FreeCompanyEstate);
                if (houseId.TerritoryTypeId != 0xFFFF
                    && ProfileHousingAddress.TryGetDistrict((TerritoryTypeIdHousing)houseId.TerritoryTypeId, out var district))
                {
                    state.HouseDistrict = district;
                    state.HouseWard = houseId.WardIndex + 1;
                    state.HousePlot = houseId.PlotIndex + 1;
                    state.HouseKind = PostingHouseKind.Plot;
                }
            }
        }
        else if (state.HouseKind == PostingHouseKind.Apartment)
        {
            if (ImGui.Button("Load Apartment"))
            {
                var houseId = HousingManager.GetOwnedHouseId(EstateType.ApartmentRoom);
                if (houseId.TerritoryTypeId != 0xFFFF
                    && ProfileHousingAddress.TryGetDistrict((TerritoryTypeIdHousing)houseId.TerritoryTypeId, out var district))
                {
                    state.HouseDistrict = district;
                    state.HouseWard = houseId.WardIndex + 1;
                    state.HousePlot = houseId.PlotIndex + 1;
                    state.ApartmentSubdivision = houseId.ApartmentDivision != 0;
                    state.HouseKind = PostingHouseKind.Apartment;
                }
            }
        }
    }

    private static void DrawAetheryteLocation(PostingFormState state, float scale)
    {
        ImGuiHelpers.ScaledDummy(2f);

        var selected = PostingAetheryteCatalog.Find(state.AetheryteId);
        var preview = selected is { } current ? current.Name : "Select a location";

        ImGui.TextUnformatted("Location");
        ImGui.SetNextItemWidth(260f * scale);
        if (ImGui.BeginCombo("##posting_aetheryte_venue", preview))
        {
            foreach (var venue in PostingAetheryteCatalog.Venues)
            {
                if (ImGui.Selectable($"{venue.Name}##av_{venue.AetheryteId}", venue.AetheryteId == state.AetheryteId))
                    state.AetheryteId = venue.AetheryteId;
                if (ImGui.IsItemHovered())
                    UiSharedService.DrawLightlessTooltipText($"{venue.Zone}, {venue.Region}");
            }
            ImGui.EndCombo();
        }

        if (selected is { } shown)
        {
            ImGuiHelpers.ScaledDummy(2f);
            using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.7f))
                ImGui.TextUnformatted($"Shown on the posting as: {shown.Zone}, {shown.Region}");
        }

        ImGuiHelpers.ScaledDummy(4f);
        ImGui.TextUnformatted("Instance");
        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.55f, 0.55f, 0.60f, 0.85f)))
            ImGui.TextUnformatted("(1 unless the zone has multiple instances)");

        var instance = (int)state.LocationInstanceId;
        ImGui.SetNextItemWidth(120f * scale);
        if (ImGui.InputInt("##posting_aetheryte_instance", ref instance, 1, 1))
            state.LocationInstanceId = (uint)Math.Clamp(instance, 1, 9);
    }

    private static void DrawCustomLocation(PostingFormState state)
    {
        ImGuiHelpers.ScaledDummy(2f);
        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextWithHint("##posting_loc_custom", "e.g. \"Mist Ward 3 Plot 12 subdivision\"", ref state.LocationCustomString, 200);
    }

    public static void DrawImageSlot(UiSharedService ui, PostingFormState state, Action onPickFile)
        => DrawAssetSlot(ui, "Image", "up to 512×512", "Image rejected. Use PNG/JPG/WEBP ≤ 512×512 and under 2 MiB.",
            state.QueuedImage, () => state.QueuedImage = null, state.ImageError, state.ExistingImageUrl,
            "##posting_image_pick", onPickFile);

    public static void DrawBannerSlot(UiSharedService ui, PostingFormState state, Action onPickFile)
        => DrawAssetSlot(ui, "Banner", "up to 840×260", "Banner rejected. Use PNG/JPG/WEBP ≤ 840×260 and under 2 MiB.",
            state.QueuedBanner, () => state.QueuedBanner = null, state.BannerError, state.ExistingBannerUrl,
            "##posting_banner_pick", onPickFile);

    private static void DrawAssetSlot(UiSharedService ui, string label, string sizeHint, string errorText,
        byte[]? queued, Action clearQueued, bool error, string? existingUrl, string idSuffix, Action onPickFile)
    {
        ImGui.TextUnformatted(label);
        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.55f, 0.55f, 0.60f, 0.85f)))
            ImGui.TextUnformatted($"(optional, {sizeHint}, ≤ 2 MiB)");

        if (error)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
                ImGui.TextWrapped(errorText);
        }

        using (ImRaii.PushId(idSuffix))
        {
            if (ui.IconTextButton(FontAwesomeIcon.Upload, $"Choose {label.ToLowerInvariant()}…"))
                onPickFile();

            if (queued is { Length: > 0 })
            {
                ImGui.SameLine();
                using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.7f))
                    ImGui.TextUnformatted($"{queued.Length / 1024} KiB queued");
                ImGui.SameLine();
                if (ui.IconTextButton(FontAwesomeIcon.Times, "Clear"))
                    clearQueued();
            }
            else if (!string.IsNullOrEmpty(existingUrl))
            {
                ImGui.SameLine();
                using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.7f))
                    ImGui.TextUnformatted($"(current {label.ToLowerInvariant()} kept)");
            }
        }
    }
}
