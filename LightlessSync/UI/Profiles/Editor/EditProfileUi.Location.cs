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
    private List<KeyValuePair<uint, string>>? _dataCenterOptions;
    private string[] _dataCenterLabels = [];
    private readonly Dictionary<uint, (List<KeyValuePair<ushort, string>> Values, string[] Labels)> _worldOptions = [];
    private static readonly string[] HousingDistrictLabels = ["Mist", "Empyreum", "Shirogane", "Lavender Beds", "The Goblet"];

    private void DrawWorldControls(ProfileWorldDraft draft, float scale)
    {
        const string contextSuffix = "profile";
        if (DrawCheckboxRow("Show data center & world", draft.Enabled, out var newEnabled))
        {
            draft.Enabled = newEnabled;
            if (draft.Enabled)
                EnsureWorldDefaults(draft);
        }

        using var disabled = ImRaii.Disabled(!draft.Enabled);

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
                if (dataCenters[i].Key == draft.DataCenterId)
                {
                    dcIndex = i;
                    break;
                }
            }

            if (dcIndex < 0)
            {
                draft.DataCenterId = dataCenters[0].Key;
                dcIndex = 0;
            }

            ImGui.SetNextItemWidth(220f * scale);
            if (ImGui.Combo($"Data Center##{contextSuffix}DataCenter", ref dcIndex, _dataCenterLabels, _dataCenterLabels.Length))
            {
                draft.DataCenterId = dataCenters[dcIndex].Key;
            }

            var worldOptions = BuildWorldOptions(draft.DataCenterId);
            if (worldOptions.Count == 0)
            {
                ImGui.TextDisabled("No worlds found for selected data center.");
            }
            else
            {
                bool worldValid = false;
                for (int i = 0; i < worldOptions.Count; i++)
                {
                    if (worldOptions[i].Key == draft.WorldId)
                    {
                        worldValid = true;
                        break;
                    }
                }

                if (draft.WorldId == 0 || !worldValid)
                {
                    draft.WorldId = worldOptions[0].Key;
                }

                int worldIndex = 0;
                for (int i = 0; i < worldOptions.Count; i++)
                {
                    if (worldOptions[i].Key == draft.WorldId)
                    {
                        worldIndex = i;
                        break;
                    }
                }

                string[] worldLabels = _worldOptions[draft.DataCenterId].Labels;
                ImGui.SetNextItemWidth(220f * scale);
                if (ImGui.Combo($"World/Server##{contextSuffix}World", ref worldIndex, worldLabels, worldLabels.Length))
                {
                    draft.WorldId = worldOptions[worldIndex].Key;
                }
            }
        }
    }

    private void DrawTimeControls(ProfileTimeDraft draft, float scale)
    {
        const string contextSuffix = "profile";

        if (DrawCheckboxRow("Show time zone", draft.Enabled, out var newEnabled))
        {
            draft.Enabled = newEnabled;
            if (draft.Enabled)
                draft.EnsureDefaults();
        }

        using var disabled = ImRaii.Disabled(!draft.Enabled);

        int offsetIndex = FindUtcOffsetIndex(draft.OffsetMinutes);
        if (offsetIndex < 0 && UtcOffsetOptions.Count > 0)
        {
            draft.OffsetMinutes = UtcOffsetOptions[0].Key;
            offsetIndex = 0;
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
                draft.OffsetMinutes = UtcOffsetOptions[offsetIndex].Key;
            }
        }
        ImGui.Dummy(new Vector2(0f, 2f * scale));
        int formatIndex = draft.Use24Hour ? 0 : 1;
        ImGui.SetNextItemWidth(120f * scale);
        if (ImGui.Combo($"Time format##{contextSuffix}TimeFormat", ref formatIndex, TimeFormatOptions, TimeFormatOptions.Length))
        {
            draft.Use24Hour = formatIndex == 0;
        }

        if (DrawCheckboxRow("Show play time", draft.PlayWindowEnabled, out var newPlayWindow))
        {
            draft.PlayWindowEnabled = newPlayWindow;
            if (draft.PlayWindowEnabled)
                draft.EnsurePlayWindowDefaults();
        }

        if (draft.PlayWindowEnabled)
        {
            var timeLabels = draft.Use24Hour ? TimeOptionLabels24 : TimeOptionLabels12;
            int startIndex = ClampTimeIndex(draft.StartMinutes);
            int endIndex = ClampTimeIndex(draft.EndMinutes);

            draft.StartMinutes = startIndex * TimeOptionStepMinutes;
            draft.EndMinutes = endIndex * TimeOptionStepMinutes;

            ImGui.TextUnformatted("Start");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(160f * scale);
            if (ImGui.Combo($"##{contextSuffix}PlayStart", ref startIndex, timeLabels, timeLabels.Length))
            {
                draft.StartMinutes = startIndex * TimeOptionStepMinutes;
            }

            ImGui.SameLine();
            ImGui.TextUnformatted("->");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(160f * scale);
            if (ImGui.Combo($"##{contextSuffix}PlayEnd", ref endIndex, timeLabels, timeLabels.Length))
            {
                draft.EndMinutes = endIndex * TimeOptionStepMinutes;
            }
            ImGui.SameLine();
            ImGui.TextUnformatted("End");
        }

        if (DrawCheckboxRow("Specify days", draft.DaysEnabled, out var newDaysEnabled))
        {
            draft.DaysEnabled = newDaysEnabled;
            draft.DaysMask = ProfileTimeInfo.NormalizeDaysMask(draft.DaysMask);
            if (draft.DaysEnabled && draft.DaysMask == 0)
                draft.DaysMask = ProfileTimeInfo.AllDaysMask;
        }

        if (draft.DaysEnabled)
        {
            draft.DaysMask = ProfileTimeInfo.NormalizeDaysMask(draft.DaysMask);
            ImGui.Dummy(new Vector2(0f, 2f * scale));
            DrawTimeDayAvailabilityRow($"##{contextSuffix}DayAvailability", ref draft.DaysMask, scale);
        }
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
                    UiSharedService.DrawLightlessTooltipText($"{TimeDayFullLabels[i]} \u00B7 {stateLabel}");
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

    private void EnsureWorldDefaults(ProfileWorldDraft draft)
    {
        var worldDataCenters = _uiSharedService.WorldDataCenters;
        if (draft.WorldId == 0)
        {
            var homeWorld = (ushort)_uiSharedService.WorldId;
            if (homeWorld != 0 && worldDataCenters.TryGetValue(homeWorld, out var homeDc))
            {
                draft.WorldId = homeWorld;
                draft.DataCenterId = homeDc;
                return;
            }
        }

        if (draft.DataCenterId == 0 || !_uiSharedService.DataCenterData.ContainsKey(draft.DataCenterId))
        {
            var ordered = BuildDataCenterOptions();
            if (ordered.Count > 0)
                draft.DataCenterId = ordered[0].Key;
        }

        if (draft.DataCenterId != 0)
        {
            var worlds = BuildWorldOptions(draft.DataCenterId);
            if (worlds.Count > 0)
            {
                bool worldValid = false;
                for (int i = 0; i < worlds.Count; i++)
                {
                    if (worlds[i].Key == draft.WorldId)
                    {
                        worldValid = true;
                        break;
                    }
                }

                if (draft.WorldId == 0 || !worldValid)
                    draft.WorldId = worlds[0].Key;
            }
        }
    }

    private List<KeyValuePair<uint, string>> BuildDataCenterOptions()
    {
        if (_dataCenterOptions is not null)
            return _dataCenterOptions;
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
        _dataCenterOptions = list;
        _dataCenterLabels = list.ConvertAll(entry => entry.Value).ToArray();
        return list;
    }

    private List<KeyValuePair<ushort, string>> BuildWorldOptions(uint dataCenterId)
    {
        if (_worldOptions.TryGetValue(dataCenterId, out var options))
            return options.Values;
        var worldData = _uiSharedService.WorldData;
        var worldDataCenters = _uiSharedService.WorldDataCenters;
        var list = new List<KeyValuePair<ushort, string>>();
        foreach (var kvp in worldData)
        {
            if (worldDataCenters.TryGetValue(kvp.Key, out var dcId) && dcId == dataCenterId)
                list.Add(new KeyValuePair<ushort, string>(kvp.Key, kvp.Value));
        }

        list.Sort((a, b) => string.Compare(a.Value, b.Value, StringComparison.Ordinal));
        _worldOptions[dataCenterId] = (list, list.ConvertAll(entry => entry.Value).ToArray());
        return list;
    }

    private void DrawHousingControls(ProfileHousingDraft draft, float scale)
    {
        const string contextSuffix = "profile";
        if (DrawCheckboxRow("Show house address", draft.Enabled, out var newEnabled))
        {
            draft.Enabled = newEnabled;
            if (draft.Enabled && draft.Ward <= 0)
                draft.Ward = 1;
            if (draft.Enabled && draft.Plot <= 0)
                draft.Plot = 1;
        }

        using var disabled = ImRaii.Disabled(!draft.Enabled);

        DrawHousingDistrictSelector($"##{contextSuffix}HousingDistrict", ref draft.District);

        var size = ProfileHousingAddress.GetSize(draft.District, draft.Plot);
        DrawHousingSizeIndicator(size, draft.IsLocked, scale);

        if (DrawCheckboxRow("House is locked", draft.IsLocked, out var newLocked, "Toggle the locked/unlocked house icon."))
        {
            draft.IsLocked = newLocked;
        }

        ImGui.SetNextItemWidth(120f * scale);
        if (ImGui.DragInt("Ward", ref draft.Ward, 1f, 1, 30))
        {
            draft.Ward = Math.Clamp(draft.Ward, 1, 30);
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(120f * scale);
        if (ImGui.DragInt("Plot", ref draft.Plot, 1f, 1, 60))
        {
            draft.Plot = Math.Clamp(draft.Plot, 1, 60);
        }

        if (ImGui.Button("Load your personal Estate"))
        {
            var houseId = _dalamudUtilService.GetOwnedHouse(EstateType.PersonalEstate);
            if (houseId.TerritoryTypeId != 0xFFFF
                && ProfileHousingAddress.TryGetDistrict((TerritoryTypeIdHousing)houseId.TerritoryTypeId, out draft.District))
            {
                draft.Ward = houseId.WardIndex + 1;
                draft.Plot = houseId.PlotIndex + 1;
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
                && ProfileHousingAddress.TryGetDistrict((TerritoryTypeIdHousing)houseId.TerritoryTypeId, out draft.District))
            {
                draft.Ward = houseId.WardIndex + 1;
                draft.Plot = houseId.PlotIndex + 1;
            }
            else
            {
                _notificationService.ShowErrorNotification("Estate Loading failed.", "Can't load your freecompany estate, please retry on your homeworld.");
            }
        }
    }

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

        if (ImGui.Combo($"Residential District{id}", ref currentIndex, HousingDistrictLabels, HousingDistrictLabels.Length))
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
