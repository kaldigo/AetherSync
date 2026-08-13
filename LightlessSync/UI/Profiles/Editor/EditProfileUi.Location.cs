using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lifestream.Enums;
using LightlessSync.Services.Profiles;
using LightlessSync.Utils;
using System.Numerics;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private void DrawProfileWorldControls(float scale)
    {
        DrawWorldControlsCore(
            "profile",
            ref _profileWorldEnabled,
            ref _profileWorldDataCenterId,
            ref _profileWorldId,
            ref _savedProfileWorld,
            SubmitProfileWorldInfo,
            UpdateProfilePresentationPreview,
            scale);
    }

    private void DrawProfileTimeControls(float scale)
    {
        DrawTimeControlsCore(
            "profile",
            ref _profileTimeEnabled,
            ref _profileTimeOffsetMinutes,
            ref _profileTimeUse24Hour,
            ref _profilePlayWindowEnabled,
            ref _profilePlayWindowStartMinutes,
            ref _profilePlayWindowEndMinutes,
            ref _profileTimeDaysEnabled,
            ref _profileTimeDaysMask,
            ref _savedProfileTime,
            SubmitProfileTimeInfo,
            UpdateProfilePresentationPreview,
            scale);
    }

    private void DrawProfileHousingControls(float scale)
    {
        DrawHousingControlsCore(
            "profile",
            ref _profileHousingEnabled,
            ref _profileHousingDistrict,
            ref _profileHousingWard,
            ref _profileHousingPlot,
            ref _profileHousingLocked,
            ref _savedProfileHousing,
            SubmitProfileHousingAddress,
            UpdateProfilePresentationPreview,
            scale);
    }

    private void SubmitProfileWorldInfo(ProfileWorldInfo? worldInfo)
    {
        if (string.IsNullOrEmpty(_apiController.UID))
            return;

        _ = SubmitUserUpdateAsync(
            new ProfileUpdate(World: ProfileDtoMapper.ToDto(worldInfo)),
            "update profile world");
    }

    private void SubmitProfileTimeInfo(ProfileTimeInfo? timeInfo)
    {
        if (string.IsNullOrEmpty(_apiController.UID))
            return;

        _ = SubmitUserUpdateAsync(
            new ProfileUpdate(Time: ProfileDtoMapper.ToDto(timeInfo)),
            "update profile time");
    }

    private void SubmitProfileHousingAddress(ProfileHousingAddress? address)
    {
        if (string.IsNullOrEmpty(_apiController.UID))
            return;

        _ = SubmitUserUpdateAsync(
            new ProfileUpdate(Housing: ProfileDtoMapper.ToDto(address)),
            "update profile housing");
    }

    private void DrawWorldControlsCore(
        string contextSuffix,
        ref bool enabled,
        ref uint dataCenterId,
        ref ushort worldId,
        ref ProfileWorldInfo? savedInfo,
        Action<ProfileWorldInfo?> saveAction,
        Action liveUpdateAction,
        float scale)
    {
        bool liveChanged = false;
        if (DrawCheckboxRow("Show data center & world", enabled, out var newEnabled))
        {
            enabled = newEnabled;
            if (enabled)
                EnsureWorldDefaults(ref dataCenterId, ref worldId);
            liveChanged = true;
        }

        ImGui.BeginDisabled(!enabled);

        var dataCenters = BuildDataCenterOptions();
        if (dataCenters.Count == 0)
        {
            ImGui.TextDisabled("No data centers available.");
        }
        else
        {
            int dcIndex = -1;
            for (int i = 0; i < dataCenters.Count; i++)
            {
                if (dataCenters[i].Key == dataCenterId)
                {
                    dcIndex = i;
                    break;
                }
            }

            if (dcIndex < 0)
            {
                dataCenterId = dataCenters[0].Key;
                dcIndex = 0;
                liveChanged = true;
            }

            var dcLabels = dataCenters.ConvertAll(dc => dc.Value);
            ImGui.SetNextItemWidth(220f * scale);
            if (ImGui.Combo($"Data Center##{contextSuffix}DataCenter", ref dcIndex, dcLabels.ToArray(), dcLabels.Count))
            {
                dataCenterId = dataCenters[dcIndex].Key;
                liveChanged = true;
            }

            var worldOptions = BuildWorldOptions(dataCenterId);
            if (worldOptions.Count == 0)
            {
                ImGui.TextDisabled("No worlds found for selected data center.");
            }
            else
            {
                bool worldValid = false;
                for (int i = 0; i < worldOptions.Count; i++)
                {
                    if (worldOptions[i].Key == worldId)
                    {
                        worldValid = true;
                        break;
                    }
                }

                if (worldId == 0 || !worldValid)
                {
                    worldId = worldOptions[0].Key;
                    liveChanged = true;
                }

                int worldIndex = 0;
                for (int i = 0; i < worldOptions.Count; i++)
                {
                    if (worldOptions[i].Key == worldId)
                    {
                        worldIndex = i;
                        break;
                    }
                }

                var worldLabels = worldOptions.ConvertAll(world => world.Value);
                ImGui.SetNextItemWidth(220f * scale);
                if (ImGui.Combo($"World/Server##{contextSuffix}World", ref worldIndex, worldLabels.ToArray(), worldLabels.Count))
                {
                    worldId = worldOptions[worldIndex].Key;
                    liveChanged = true;
                }
            }
        }

        ImGui.EndDisabled();

        ProfileWorldInfo? currentInfo = CreateWorldInfo(enabled, dataCenterId, worldId);

        bool hasChanges = savedInfo != currentInfo;
        if (liveChanged)
            liveUpdateAction();

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        if (!hasChanges)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Save World/Server"))
        {
            liveUpdateAction();
            saveAction(currentInfo);
        }

        if (!hasChanges)
            ImGui.EndDisabled();

        ImGui.SameLine();
        if (!hasChanges)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Reset World/Server"))
        {
            ApplyWorldState(savedInfo, ref enabled, ref dataCenterId, ref worldId);
            liveUpdateAction();
        }

        if (!hasChanges)
            ImGui.EndDisabled();
    }

    private void DrawTimeControlsCore(
        string contextSuffix,
        ref bool enabled,
        ref int utcOffsetMinutes,
        ref bool use24Hour,
        ref bool playWindowEnabled,
        ref int playWindowStartMinutes,
        ref int playWindowEndMinutes,
        ref bool daysEnabled,
        ref byte daysMask,
        ref ProfileTimeInfo? savedInfo,
        Action<ProfileTimeInfo?> saveAction,
        Action liveUpdateAction,
        float scale)
    {
        bool liveChanged = false;

        if (DrawCheckboxRow("Show time zone", enabled, out var newEnabled))
        {
            enabled = newEnabled;
            if (enabled)
                EnsureTimeDefaults(ref utcOffsetMinutes, ref playWindowEnabled, ref playWindowStartMinutes, ref playWindowEndMinutes, ref daysMask);
            liveChanged = true;
        }

        ImGui.BeginDisabled(!enabled);

        int offsetIndex = FindUtcOffsetIndex(utcOffsetMinutes);
        if (offsetIndex < 0 && UtcOffsetOptions.Count > 0)
        {
            utcOffsetMinutes = UtcOffsetOptions[0].Key;
            offsetIndex = 0;
            liveChanged = true;
        }

        if (UtcOffsetOptions.Count == 0)
        {
            ImGui.TextDisabled("No UTC offsets available.");
        }
        else
        {
            ImGui.SetNextItemWidth(180f * scale);
            if (ImGui.Combo($"UTC Offset##{contextSuffix}UtcOffset", ref offsetIndex, UtcOffsetLabels, UtcOffsetLabels.Length))
            {
                utcOffsetMinutes = UtcOffsetOptions[offsetIndex].Key;
                liveChanged = true;
            }
        }
        ImGui.Dummy(new Vector2(0f, 2f * scale));
        int formatIndex = use24Hour ? 0 : 1;
        ImGui.SetNextItemWidth(120f * scale);
        if (ImGui.Combo($"Time format##{contextSuffix}TimeFormat", ref formatIndex, TimeFormatOptions, TimeFormatOptions.Length))
        {
            use24Hour = formatIndex == 0;
            liveChanged = true;
        }

        if (DrawCheckboxRow("Show play time", playWindowEnabled, out var newPlayWindow))
        {
            playWindowEnabled = newPlayWindow;
            if (playWindowEnabled)
                EnsurePlayWindowDefaults(ref playWindowStartMinutes, ref playWindowEndMinutes);
            liveChanged = true;
        }

        if (playWindowEnabled)
        {
            var timeLabels = use24Hour ? TimeOptionLabels24 : TimeOptionLabels12;
            int startIndex = ClampTimeIndex(playWindowStartMinutes);
            int endIndex = ClampTimeIndex(playWindowEndMinutes);

            if (playWindowStartMinutes != startIndex * TimeOptionStepMinutes)
            {
                playWindowStartMinutes = startIndex * TimeOptionStepMinutes;
                liveChanged = true;
            }

            if (playWindowEndMinutes != endIndex * TimeOptionStepMinutes)
            {
                playWindowEndMinutes = endIndex * TimeOptionStepMinutes;
                liveChanged = true;
            }

            ImGui.TextUnformatted("Start");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(160f * scale);
            if (ImGui.Combo($"##{contextSuffix}PlayStart", ref startIndex, timeLabels, timeLabels.Length))
            {
                playWindowStartMinutes = startIndex * TimeOptionStepMinutes;
                liveChanged = true;
            }

            ImGui.SameLine();
            ImGui.TextUnformatted("->");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(160f * scale);
            if (ImGui.Combo($"##{contextSuffix}PlayEnd", ref endIndex, timeLabels, timeLabels.Length))
            {
                playWindowEndMinutes = endIndex * TimeOptionStepMinutes;
                liveChanged = true;
            }
            ImGui.SameLine();
            ImGui.TextUnformatted("End");
        }

        if (DrawCheckboxRow("Specify days", daysEnabled, out var newDaysEnabled))
        {
            daysEnabled = newDaysEnabled;
            daysMask = ProfileTimeInfo.NormalizeDaysMask(daysMask);
            if (daysEnabled && daysMask == 0)
                daysMask = ProfileTimeInfo.AllDaysMask;
            liveChanged = true;
        }

        if (daysEnabled)
        {
            daysMask = ProfileTimeInfo.NormalizeDaysMask(daysMask);
            ImGui.Dummy(new Vector2(0f, 2f * scale));
            if (DrawTimeDayAvailabilityRow($"##{contextSuffix}DayAvailability", ref daysMask, scale))
                liveChanged = true;
        }

        ImGui.EndDisabled();

        ProfileTimeInfo? currentInfo = CreateTimeInfo(
            enabled,
            utcOffsetMinutes,
            use24Hour,
            playWindowEnabled,
            playWindowStartMinutes,
            playWindowEndMinutes,
            daysEnabled,
            daysMask);

        bool hasChanges = savedInfo != currentInfo;
        if (liveChanged)
            liveUpdateAction();

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        if (!hasChanges)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Save Time Zone"))
        {
            liveUpdateAction();
            saveAction(currentInfo);
        }

        if (!hasChanges)
            ImGui.EndDisabled();

        ImGui.SameLine();
        if (!hasChanges)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Reset Time Zone"))
        {
            ApplyTimeState(savedInfo, ref enabled, ref utcOffsetMinutes, ref use24Hour, ref playWindowEnabled, ref playWindowStartMinutes, ref playWindowEndMinutes, ref daysEnabled, ref daysMask);
            liveUpdateAction();
        }

        if (!hasChanges)
            ImGui.EndDisabled();
    }

    private static int FindUtcOffsetIndex(int utcOffsetMinutes)
    {
        for (int i = 0; i < UtcOffsetOptions.Count; i++)
        {
            if (UtcOffsetOptions[i].Key == utcOffsetMinutes)
                return i;
        }

        return -1;
    }

    private static void EnsureTimeDefaults(
        ref int utcOffsetMinutes,
        ref bool playWindowEnabled,
        ref int playWindowStartMinutes,
        ref int playWindowEndMinutes,
        ref byte daysMask)
    {
        if (utcOffsetMinutes < ProfileTimeInfo.MinUtcOffsetMinutes || utcOffsetMinutes > ProfileTimeInfo.MaxUtcOffsetMinutes)
            utcOffsetMinutes = 0;

        if (playWindowEnabled)
            EnsurePlayWindowDefaults(ref playWindowStartMinutes, ref playWindowEndMinutes);

        daysMask = ProfileTimeInfo.NormalizeDaysMask(daysMask);
    }

    private static void EnsurePlayWindowDefaults(ref int playWindowStartMinutes, ref int playWindowEndMinutes)
    {
        if (!ProfileTimeInfo.IsValidTime(playWindowStartMinutes))
            playWindowStartMinutes = DefaultPlayWindowStartMinutes;

        if (!ProfileTimeInfo.IsValidTime(playWindowEndMinutes))
            playWindowEndMinutes = DefaultPlayWindowEndMinutes;
    }

    private static void ApplyTimeState(
        ProfileTimeInfo? info,
        ref bool enabled,
        ref int utcOffsetMinutes,
        ref bool use24Hour,
        ref bool playWindowEnabled,
        ref int playWindowStartMinutes,
        ref int playWindowEndMinutes,
        ref bool daysEnabled,
        ref byte daysMask)
    {
        if (info.HasValue && info.Value.IsValid)
        {
            enabled = true;
            utcOffsetMinutes = info.Value.UtcOffsetMinutes;
            use24Hour = info.Value.Use24Hour;
            playWindowEnabled = info.Value.HasPlayWindow;
            playWindowStartMinutes = Math.Clamp(info.Value.PlayWindowStartMinutes, 0, ProfileTimeInfo.MaxTimeMinutes);
            playWindowEndMinutes = Math.Clamp(info.Value.PlayWindowEndMinutes, 0, ProfileTimeInfo.MaxTimeMinutes);
            daysEnabled = info.Value.HasDayAvailability;
            daysMask = daysEnabled
                ? ProfileTimeInfo.NormalizeDaysMask(info.Value.AvailableDaysMask)
                : ProfileTimeInfo.AllDaysMask;
        }
        else
        {
            enabled = false;
            utcOffsetMinutes = 0;
            use24Hour = true;
            playWindowEnabled = false;
            playWindowStartMinutes = DefaultPlayWindowStartMinutes;
            playWindowEndMinutes = DefaultPlayWindowEndMinutes;
            daysEnabled = false;
            daysMask = ProfileTimeInfo.AllDaysMask;
        }
    }

    private static ProfileTimeInfo? CreateTimeInfo(
        bool enabled,
        int utcOffsetMinutes,
        bool use24Hour,
        bool playWindowEnabled,
        int playWindowStartMinutes,
        int playWindowEndMinutes,
        bool daysEnabled,
        byte daysMask)
        => enabled
            ? new ProfileTimeInfo(
                utcOffsetMinutes,
                use24Hour,
                playWindowEnabled,
                playWindowStartMinutes,
                playWindowEndMinutes,
                daysEnabled,
                ProfileTimeInfo.NormalizeDaysMask(daysMask))
            : null;

    private static int ClampTimeIndex(int minutes)
    {
        minutes = Math.Clamp(minutes, 0, ProfileTimeInfo.MaxTimeMinutes);
        var index = minutes / TimeOptionStepMinutes;
        if (index < 0)
            return 0;
        if (index >= TimeOptionsPerDay)
            return TimeOptionsPerDay - 1;
        return index;
    }

    private bool DrawTimeDayAvailabilityRow(string id, ref byte daysMask, float scale)
    {
        var style = ImGui.GetStyle();
        var drawList = ImGui.GetWindowDrawList();
        var boxSize = new Vector2(TimeDayBoxSize * scale, TimeDayBoxSize * scale);
        var borderColor = ImGui.GetColorU32(ImGuiCol.Border);
        var activeColor = ImGui.GetColorU32(UIColors.Get("LightlessPurple"));
        var inactiveFill = UIColors.Get("LightlessGrey");
        inactiveFill.W = 0.35f;
        var inactiveColor = ImGui.GetColorU32(inactiveFill);
        var textColor = ImGui.GetColorU32(ImGuiCol.Text);
        var textDisabledColor = ImGui.GetColorU32(ImGuiCol.TextDisabled);
        var changed = false;

        using (ImRaii.PushId(id))
        {
            for (int i = 0; i < TimeDayShortLabels.Length; i++)
            {
                if (i > 0)
                    ImGui.SameLine(0f, style.ItemSpacing.X);

                ImGui.InvisibleButton($"##day{i}", boxSize);
                var rectMin = ImGui.GetItemRectMin();
                var rectMax = ImGui.GetItemRectMax();

                byte dayBit = (byte)(1 << i);
                bool selected = (daysMask & dayBit) != 0;
                if (ImGui.IsItemClicked())
                {
                    byte updatedMask = ProfileTimeInfo.ToggleAvailableDay(daysMask, i);
                    if (updatedMask != daysMask)
                    {
                        daysMask = updatedMask;
                        changed = true;
                        selected = !selected;
                    }
                }

                drawList.AddRectFilled(rectMin, rectMax, selected ? activeColor : inactiveColor, style.FrameRounding);
                drawList.AddRect(rectMin, rectMax, borderColor, style.FrameRounding);

                var label = TimeDayShortLabels[i];
                var textSize = ImGui.CalcTextSize(label);
                var textPos = new Vector2(
                    rectMin.X + (boxSize.X - textSize.X) * 0.5f,
                    rectMin.Y + (boxSize.Y - textSize.Y) * 0.5f);
                drawList.AddText(textPos, selected ? textColor : textDisabledColor, label);

                if (ImGui.IsItemHovered())
                {
                    var stateLabel = selected ? "Available" : "Unavailable";
                    ImGui.BeginTooltip();
                    ImGui.TextUnformatted($"{TimeDayFullLabels[i]} \u00B7 {stateLabel}");
                    ImGui.EndTooltip();
                }
            }
        }

        return changed;
    }

    private static IReadOnlyList<KeyValuePair<int, string>> BuildUtcOffsetOptions()
    {
        var entries = new List<KeyValuePair<int, string>>();
        for (int offset = ProfileTimeInfo.MinUtcOffsetMinutes; offset <= ProfileTimeInfo.MaxUtcOffsetMinutes; offset += 60)
        {
            entries.Add(new KeyValuePair<int, string>(offset, FormatUtcOffsetLabel(offset)));
        }

        return entries;
    }

    private static string[] BuildUtcOffsetLabels()
    {
        var labels = new string[UtcOffsetOptions.Count];
        for (int i = 0; i < UtcOffsetOptions.Count; i++)
            labels[i] = UtcOffsetOptions[i].Value;
        return labels;
    }

    private static string[] BuildTimeOptionLabels(bool use24Hour)
    {
        var labels = new string[TimeOptionsPerDay];
        for (int i = 0; i < TimeOptionsPerDay; i++)
        {
            var minutes = i * TimeOptionStepMinutes;
            labels[i] = FormatTimeLabel(minutes, use24Hour);
        }

        return labels;
    }

    private static string FormatUtcOffsetLabel(int utcOffsetMinutes)
    {
        var sign = utcOffsetMinutes >= 0 ? "+" : "-";
        var totalMinutes = Math.Abs(utcOffsetMinutes);
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;
        if (minutes == 0)
            return $"UTC{sign}{hours}";

        return $"UTC{sign}{hours}:{minutes:00}";
    }

    private static string FormatTimeLabel(int totalMinutes, bool use24Hour)
    {
        totalMinutes = Math.Clamp(totalMinutes, 0, ProfileTimeInfo.MaxTimeMinutes);
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;

        if (use24Hour)
            return $"{hours:00}:{minutes:00}";

        var period = hours >= 12 ? "PM" : "AM";
        var hour12 = hours % 12;
        if (hour12 == 0)
            hour12 = 12;

        return $"{hour12}:{minutes:00} {period}";
    }

    private void EnsureWorldDefaults(ref uint dataCenterId, ref ushort worldId)
    {
        var worldDataCenters = _uiSharedService.WorldDataCenters;
        if (worldId == 0)
        {
            var homeWorld = (ushort)_uiSharedService.WorldId;
            if (homeWorld != 0 && worldDataCenters.TryGetValue(homeWorld, out var homeDc))
            {
                worldId = homeWorld;
                dataCenterId = homeDc;
                return;
            }
        }

        if (dataCenterId == 0 || !_uiSharedService.DataCenterData.ContainsKey(dataCenterId))
        {
            var ordered = BuildDataCenterOptions();
            if (ordered.Count > 0)
                dataCenterId = ordered[0].Key;
        }

        if (dataCenterId != 0)
        {
            var worlds = BuildWorldOptions(dataCenterId);
            if (worlds.Count > 0)
            {
                bool worldValid = false;
                for (int i = 0; i < worlds.Count; i++)
                {
                    if (worlds[i].Key == worldId)
                    {
                        worldValid = true;
                        break;
                    }
                }

                if (worldId == 0 || !worldValid)
                    worldId = worlds[0].Key;
            }
        }
    }

    private List<KeyValuePair<uint, string>> BuildDataCenterOptions()
    {
        var dataCenters = _uiSharedService.DataCenterData;
        var list = new List<KeyValuePair<uint, string>>(dataCenters.Count);
        foreach (var kvp in dataCenters)
        {
            var name = kvp.Value.Trim();
            if (_hiddenDataCenters.Contains(name))
                continue;

            list.Add(new KeyValuePair<uint, string>(kvp.Key, name));
        }

        list.Sort((a, b) => string.Compare(a.Value, b.Value, StringComparison.Ordinal));
        return list;
    }

    private List<KeyValuePair<ushort, string>> BuildWorldOptions(uint dataCenterId)
    {
        var worldData = _uiSharedService.WorldData;
        var worldDataCenters = _uiSharedService.WorldDataCenters;
        var list = new List<KeyValuePair<ushort, string>>();
        foreach (var kvp in worldData)
        {
            if (worldDataCenters.TryGetValue(kvp.Key, out var dcId) && dcId == dataCenterId)
                list.Add(new KeyValuePair<ushort, string>(kvp.Key, kvp.Value));
        }

        list.Sort((a, b) => string.Compare(a.Value, b.Value, StringComparison.Ordinal));
        return list;
    }

    private void DrawHousingControlsCore(
        string contextSuffix,
        ref bool enabled,
        ref ProfileHousingDistrict district,
        ref int ward,
        ref int plot,
        ref bool isLocked,
        ref ProfileHousingAddress? savedAddress,
        Action<ProfileHousingAddress?> saveAction,
        Action liveUpdateAction,
        float scale)
    {
        bool liveChanged = false;
        if (DrawCheckboxRow("Show house address", enabled, out var newEnabled))
        {
            enabled = newEnabled;
            if (enabled && ward <= 0)
                ward = 1;
            if (enabled && plot <= 0)
                plot = 1;
            liveChanged = true;
        }

        ImGui.BeginDisabled(!enabled);

        if (DrawHousingDistrictSelector($"##{contextSuffix}HousingDistrict", ref district))
            liveChanged = true;

        var size = ProfileHousingAddress.GetSize(district, plot);
        DrawHousingSizeIndicator(size, isLocked, scale);

        if (DrawCheckboxRow("House is locked", isLocked, out var newLocked, "Toggle the locked/unlocked house icon."))
        {
            isLocked = newLocked;
            liveChanged = true;
        }

        ImGui.SetNextItemWidth(120f * scale);
        if (ImGui.DragInt("Ward", ref ward, 1f, 1, 30))
        {
            ward = Math.Clamp(ward, 1, 30);
            liveChanged = true;
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(120f * scale);
        if (ImGui.DragInt("Plot", ref plot, 1f, 1, 60))
        {
            plot = Math.Clamp(plot, 1, 60);
            liveChanged = true;
        }

        if (ImGui.Button("Load your personal Estate"))
        {
            var houseId = _dalamudUtilService.GetOwnedHouse(EstateType.PersonalEstate);
            if (houseId.TerritoryTypeId != 0xFFFF
                && ProfileHousingAddress.TryGetDistrict((TerritoryTypeIdHousing)houseId.TerritoryTypeId, out district))
            {
                ward = houseId.WardIndex + 1;
                plot = houseId.PlotIndex + 1;
                liveChanged = true;
            }
            else
            {
                _notificationService.ShowErrorNotification("Estate Loading failed.", "Can't load your personal estate, please retry on your homeworld.");
            }
        }

        ImGui.SameLine();

        if (ImGui.Button("Load your freecompany Estate"))
        {
            var houseId = _dalamudUtilService.GetOwnedHouse(EstateType.FreeCompanyEstate);
            if (houseId.TerritoryTypeId != 0xFFFF
                && ProfileHousingAddress.TryGetDistrict((TerritoryTypeIdHousing)houseId.TerritoryTypeId, out district))
            {
                ward = houseId.WardIndex + 1;
                plot = houseId.PlotIndex + 1;
                liveChanged = true;
            }
            else
            {
                _notificationService.ShowErrorNotification("Estate Loading failed.", "Can't load your freecompany estate, please retry on your homeworld.");
            }
        }

        ImGui.EndDisabled();

        ProfileHousingAddress? currentAddress = CreateHousingAddress(enabled, district, ward, plot, isLocked);

        bool hasChanges = savedAddress != currentAddress;
        if (liveChanged)
            liveUpdateAction();

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        if (!hasChanges)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Save House Address"))
        {
            liveUpdateAction();
            saveAction(currentAddress);
        }

        if (!hasChanges)
            ImGui.EndDisabled();

        ImGui.SameLine();
        if (!hasChanges)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Reset House Address"))
        {
            ApplyHousingState(savedAddress, ref enabled, ref district, ref ward, ref plot, ref isLocked);
            liveUpdateAction();
        }

        if (!hasChanges)
            ImGui.EndDisabled();
    }

    private static void ApplyWorldState(
        ProfileWorldInfo? info,
        ref bool enabled,
        ref uint dataCenterId,
        ref ushort worldId)
    {
        if (info.HasValue && info.Value.IsValid)
        {
            enabled = true;
            dataCenterId = info.Value.DataCenterId;
            worldId = info.Value.WorldId;
        }
        else
        {
            enabled = false;
            dataCenterId = 0;
            worldId = 0;
        }
    }

    private static ProfileWorldInfo? CreateWorldInfo(bool enabled, uint dataCenterId, ushort worldId)
        => enabled && dataCenterId != 0 && worldId != 0
            ? new ProfileWorldInfo(dataCenterId, worldId)
            : null;

    private static void ApplyHousingState(
        ProfileHousingAddress? address,
        ref bool enabled,
        ref ProfileHousingDistrict district,
        ref int ward,
        ref int plot,
        ref bool isLocked)
    {
        if (address.HasValue)
        {
            enabled = true;
            district = address.Value.District;
            ward = Math.Clamp(address.Value.Ward, 1, 30);
            plot = Math.Clamp(address.Value.Plot, 1, 60);
            isLocked = address.Value.IsLocked;
        }
        else
        {
            enabled = false;
            district = ProfileHousingDistrict.Mist;
            ward = 1;
            plot = 1;
            isLocked = false;
        }
    }

    private static ProfileHousingAddress? CreateHousingAddress(
        bool enabled,
        ProfileHousingDistrict district,
        int ward,
        int plot,
        bool isLocked)
        => enabled
            ? new ProfileHousingAddress(district, ward, plot, ProfileHousingAddress.GetSize(district, plot), isLocked)
            : null;

    private static bool DrawHousingDistrictSelector(string id, ref ProfileHousingDistrict district)
    {
        var currentIndex = district switch
        {
            ProfileHousingDistrict.Mist => 0,
            ProfileHousingDistrict.Empyreum => 1,
            ProfileHousingDistrict.Shirogane => 2,
            ProfileHousingDistrict.LavenderBeds => 3,
            ProfileHousingDistrict.Goblet => 4,
            _ => 0
        };

        var options = new[]
        {
            "Mist",
            "Empyreum",
            "Shirogane",
            "Lavender Beds",
            "The Goblet"
        };

        if (ImGui.Combo($"Residential District{id}", ref currentIndex, options, options.Length))
        {
            district = currentIndex switch
            {
                1 => ProfileHousingDistrict.Empyreum,
                2 => ProfileHousingDistrict.Shirogane,
                3 => ProfileHousingDistrict.LavenderBeds,
                4 => ProfileHousingDistrict.Goblet,
                _ => ProfileHousingDistrict.Mist
            };
            return true;
        }

        return false;
    }

    private void DrawHousingSizeIndicator(ProfileHousingSize size, bool isLocked, float scale)
    {
        ImGui.TextDisabled("House Size");
        ImGui.SameLine(0f, ImGui.GetStyle().ItemSpacing.X * 0.5f);
        if (!DrawHousingIcon(ProfileHousingAddress.GetIconId(size, isLocked), scale))
            ImGui.Dummy(new Vector2(ImGui.GetTextLineHeight(), ImGui.GetTextLineHeight()));
        ImGui.SameLine(0f, ImGui.GetStyle().ItemSpacing.X * 0.5f);
        ImGui.TextUnformatted(size.ToString());
    }

    private bool DrawHousingIcon(uint iconId, float scale)
    {
        if (!_uiSharedService.TryGetIcon(iconId, out var wrap) || wrap is null)
            return false;

        var iconSize = SeStringUtils.GetIconSize(wrap, scale);
        var lineHeight = ImGui.GetTextLineHeight();
        var cursor = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList();
        var yOffset = MathF.Max(0f, (lineHeight - iconSize.Y) * 0.5f);
        var min = cursor + new Vector2(0f, yOffset);
        var max = min + iconSize;
        var alpha = ImGui.GetStyle().Alpha;
        var tint = new Vector4(1f, 1f, 1f, alpha);
        drawList.AddImage(wrap.Handle, min, max, Vector2.Zero, Vector2.One, ImGui.ColorConvertFloat4ToU32(tint));
        ImGui.Dummy(new Vector2(iconSize.X, lineHeight));
        return true;
    }
}
