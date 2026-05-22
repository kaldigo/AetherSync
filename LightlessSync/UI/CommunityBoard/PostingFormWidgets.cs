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

        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextWithHint(id, "What's happening?", ref title, MaxTitleLength);

        if (len >= MaxTitleLength)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
                ImGui.TextUnformatted("Title is at the 60 character limit.");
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

    private static readonly string[] MonthLabels =
    {
        "January", "February", "March", "April", "May", "June",
        "July", "August", "September", "October", "November", "December",
    };

    private static readonly string[] HourLabels = BuildHourLabels();
    private static readonly string[] MinuteLabels = BuildMinuteLabels();

    private static string[] BuildHourLabels()
    {
        var labels = new string[24];
        for (var i = 0; i < 24; i++)
            labels[i] = i.ToString("00", System.Globalization.CultureInfo.InvariantCulture);
        return labels;
    }

    private static string[] BuildMinuteLabels()
    {
        var labels = new string[12];
        for (var i = 0; i < 12; i++)
            labels[i] = (i * 5).ToString("00", System.Globalization.CultureInfo.InvariantCulture);
        return labels;
    }

    public static void DateTimeRow(string label, ref DateTime value, bool disabled = false)
    {
        using var _ = ImRaii.PushId($"##dt_{label}");
        var scale = ImGuiHelpers.GlobalScale;

        ImGui.TextUnformatted(label);

        using (ImRaii.Disabled(disabled))
        {
            DateTimeSelectionWidgets.DateTimePickerInLocalZone($"##dtselector_{label}", ref value);
        }

        // using (ImRaii.Disabled(disabled))
        // {
        //     var total = ImGui.GetContentRegionAvail().X;
        //     var spacing = ImGui.GetStyle().ItemSpacing.X;
        //     var monthWidth = 130f * scale;
        //     var dayWidth = 60f * scale;
        //     var yearWidth = 75f * scale;
        //     var timeWidth = MathF.Max(80f * scale, total - monthWidth - dayWidth - yearWidth - (spacing * 4f) - (110f * scale));
        //
        //     var monthIdx = value.Month - 1;
        //     ImGui.SetNextItemWidth(monthWidth);
        //     if (ImGui.Combo("##month", ref monthIdx, MonthLabels, MonthLabels.Length))
        //         value = SetSafeDate(value, value.Year, monthIdx + 1, value.Day, value.Hour, value.Minute);
        //     ImGui.SameLine();
        //
        //     var dayIdx = value.Day - 1;
        //     var daysInMonth = DateTime.DaysInMonth(value.Year, value.Month);
        //     var dayLabels = new string[daysInMonth];
        //     for (var i = 0; i < daysInMonth; i++)
        //         dayLabels[i] = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        //     ImGui.SetNextItemWidth(dayWidth);
        //     if (ImGui.Combo("##day", ref dayIdx, dayLabels, dayLabels.Length))
        //         value = SetSafeDate(value, value.Year, value.Month, dayIdx + 1, value.Hour, value.Minute);
        //     ImGui.SameLine();
        //
        //     var year = value.Year;
        //     ImGui.SetNextItemWidth(yearWidth);
        //     if (ImGui.InputInt("##year", ref year, 0))
        //         value = SetSafeDate(value, year, value.Month, value.Day, value.Hour, value.Minute);
        //     ImGui.SameLine();
        //
        //     ImGui.TextUnformatted("at");
        //     ImGui.SameLine();
        //
        //     var hour = value.Hour;
        //     ImGui.SetNextItemWidth(timeWidth * 0.42f);
        //     if (ImGui.Combo("##hour", ref hour, HourLabels, HourLabels.Length))
        //         value = SetSafeDate(value, value.Year, value.Month, value.Day, hour, value.Minute);
        //     ImGui.SameLine();
        //
        //     ImGui.TextUnformatted(":");
        //     ImGui.SameLine();
        //
        //     var minuteIdx = NearestMinuteIndex(value.Minute);
        //     ImGui.SetNextItemWidth(timeWidth * 0.42f);
        //     if (ImGui.Combo("##min", ref minuteIdx, MinuteLabels, MinuteLabels.Length))
        //         value = SetSafeDate(value, value.Year, value.Month, value.Day, value.Hour, minuteIdx * 5);
        // }

        var delta = value - DateTime.Now;
        var relative = FormatRelative(delta);
        using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.7f))
            ImGui.TextUnformatted($"{value:dddd, MMMM d yyyy 'at' h:mm tt}  ({relative})");
    }

    private static int NearestMinuteIndex(int minute)
    {
        var idx = (int)MathF.Round(minute / 5f);
        if (idx < 0) idx = 0;
        if (idx > 11) idx = 11;
        return idx;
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

    private static DateTime SetSafeDate(DateTime current, int y, int m, int d, int h, int min)
    {
        y = Math.Clamp(y, 1970, 9999);
        m = Math.Clamp(m, 1, 12);
        var maxDay = DateTime.DaysInMonth(y, m);
        d = Math.Clamp(d, 1, maxDay);
        h = Math.Clamp(h, 0, 23);
        min = Math.Clamp(min, 0, 59);
        return new DateTime(y, m, d, h, min, 0, DateTimeKind.Local);
    }

    public static void TagPicker(string id, HashSet<int> selected)
    {
        var lib = ProfileTagService.GetTagLibrary();
        using var pad = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12f, 12f) * ImGuiHelpers.GlobalScale);
        using var box = ImRaii.Child(id, new Vector2(-1, 176f * ImGuiHelpers.GlobalScale), true);
        if (!box) return;

        var rowWidth = ImGui.GetContentRegionAvail().X;
        var pillPad = 8f * ImGuiHelpers.GlobalScale;
        var cursorX = 0f;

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
                    else selected.Add(tagId);
                }
            }
            ImGui.SameLine(0f, 4f);
            cursorX += w + 4f;
        }
        ImGui.NewLine();
    }

    public static void GroupAttachSection(
        UiSharedService ui,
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
                ImGui.TextWrapped("Heads up — once you save this posting with a syncshell attached, you won't be able to remove or swap it.");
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
                DrawCustomLocation(state, scale);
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
                if (houseId.TerritoryTypeId != 0xFFFF)
                {
                    state.HouseDistrict = ProfileHousingAddress.GetDistrict((TerritoryTypeIdHousing)houseId.TerritoryTypeId);
                    state.HouseWard = houseId.WardIndex + 1;
                    state.HousePlot = houseId.PlotIndex + 1;
                    state.HouseKind = PostingHouseKind.Plot;
                }
            }
            
            ImGui.SameLine();

            if (ImGui.Button("Load Freecompany Estate"))
            {
                var houseId = HousingManager.GetOwnedHouseId(EstateType.FreeCompanyEstate);
                if (houseId.TerritoryTypeId != 0xFFFF)
                {
                    state.HouseDistrict = ProfileHousingAddress.GetDistrict((TerritoryTypeIdHousing)houseId.TerritoryTypeId);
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
                if (houseId.TerritoryTypeId != 0xFFFF)
                {
                    state.HouseDistrict = ProfileHousingAddress.GetDistrict((TerritoryTypeIdHousing)houseId.TerritoryTypeId);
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
                    ImGui.SetTooltip($"{venue.Zone}, {venue.Region}");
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

    private static void DrawCustomLocation(PostingFormState state, float scale)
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
