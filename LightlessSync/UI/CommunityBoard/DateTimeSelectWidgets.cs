using Dalamud.Bindings.ImGui;
using System.Globalization;
using System.Numerics;

namespace LightlessSync.UI.CommunityBoard;

public static class DateTimeSelectionWidgets
{
    private static readonly Dictionary<uint, DateTimeOffset> _calendarStates = new();

    private static bool DatePicker(string id, ref DateTimeOffset selectedDate)
    {
        uint widgetId = ImGui.GetID(id);
        
        if (!_calendarStates.TryGetValue(widgetId, out var calendarState))
        {
            calendarState = selectedDate;
        }

        bool valueChanged = false;

        ImGui.PushID(id);
        ImGui.BeginGroup();

        if (ImGui.ArrowButton("###left", ImGuiDir.Left))
        {
            calendarState = calendarState.AddMonths(-1);
        }
        ImGui.SameLine();

        ImGui.PushItemWidth(90);
        int year = calendarState.Year;
        string[] monthNames = CultureInfo.CurrentCulture.DateTimeFormat.MonthNames;
        int month = calendarState.Month - 1;

        if (ImGui.InputInt("###year", ref year, 0))
        {
            year = Math.Clamp(year, 1, 9999);
            calendarState = new DateTimeOffset(year, calendarState.Month, 1, 0, 0, 0, calendarState.Offset);
        }
        ImGui.SameLine();
        if (ImGui.Combo("###month", ref month, monthNames, monthNames.Length))
        {
            calendarState = new DateTimeOffset(calendarState.Year, month + 1, 1, 0, 0, 0, calendarState.Offset);
        }
        ImGui.PopItemWidth();

        ImGui.SameLine();
        if (ImGui.ArrowButton("###right", ImGuiDir.Right))
        {
            calendarState = calendarState.AddMonths(1);
        }

        ImGui.Separator();

        if (ImGui.BeginTable("DatePickerGrid", 7))
        {
            string[] dayNames = CultureInfo.CurrentCulture.DateTimeFormat.AbbreviatedDayNames;
            int firstDayOfWeek = (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
            for (int i = 0; i < 7; i++)
            {
                ImGui.TableSetupColumn(dayNames[(i + firstDayOfWeek) % 7], ImGuiTableColumnFlags.WidthStretch);
            }
            ImGui.TableHeadersRow();

            int daysInMonth = DateTime.DaysInMonth(calendarState.Year, calendarState.Month);
            var firstDayOfMonth = new DateTimeOffset(calendarState.Year, calendarState.Month, 1, 0, 0, 0, calendarState.Offset);
            int startOffset = ((int)firstDayOfMonth.DayOfWeek - firstDayOfWeek + 7) % 7;

            for (int i = 0; i < startOffset; i++) ImGui.TableNextColumn();

            for (int day = 1; day <= daysInMonth; day++)
            {
                ImGui.TableNextColumn();
                bool isSelected = selectedDate.Year == calendarState.Year &&
                                  selectedDate.Month == calendarState.Month &&
                                  selectedDate.Day == day;

                if (isSelected) ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetStyle().Colors[(int)ImGuiCol.ButtonActive]);

                ImGui.PushID(day);
                if (ImGui.Button($"{day}", new Vector2(-1, 0)))
                {
                    selectedDate = new DateTimeOffset(calendarState.Year, calendarState.Month, day,
                        selectedDate.Hour, selectedDate.Minute, selectedDate.Second,
                        selectedDate.Offset);
                    valueChanged = true;
                }
                ImGui.PopID();

                if (isSelected) ImGui.PopStyleColor();
            }
            ImGui.EndTable();
        }

        ImGui.EndGroup();
        ImGui.PopID();
        
        _calendarStates[widgetId] = calendarState;

        return valueChanged;
    }
    
    public static bool DateTimePicker(string id, ref DateTimeOffset dt)
    {
        string popupId = id + "_popup";
        string datePickerId = id + "_date";
        string displayText = dt.ToString("yyyy-MM-dd HH:mm");

        if (ImGui.Button(displayText + "###" + id))
        {
            ImGui.OpenPopup(popupId);
            _calendarStates[ImGui.GetID(datePickerId)] = dt;
        }

        bool valueChanged = false;
        if (ImGui.BeginPopup(popupId))
        {
            if (DatePicker(datePickerId, ref dt))
            {
                valueChanged = true;
            }
            ImGui.Separator();

            int hour = dt.Hour;
            int minute = dt.Minute;
            int second = dt.Second;
            bool timeUpdated = false;

            ImGui.PushItemWidth(120);
            if (ImGui.DragInt("###hour", ref hour, 1f, 0, 23, "%02d")) timeUpdated = true;
            ImGui.SameLine();
            ImGui.TextUnformatted(":");
            ImGui.SameLine();
            if (ImGui.DragInt("###minute", ref minute, 1f, 0, 59, "%02d")) timeUpdated = true;
            ImGui.PopItemWidth();

            if (timeUpdated)
            {
                dt = new DateTimeOffset(dt.Year, dt.Month, dt.Day,
                    Math.Clamp(hour, 0, 23), Math.Clamp(minute, 0, 59), 0,
                    dt.Offset);
                valueChanged = true;
            }

            ImGui.EndPopup();
        }

        return valueChanged;
    }
    
    public static bool DateTimePickerInLocalZone(string id, ref DateTimeOffset dt)
    {
        var localTime = dt.ToLocalTime();
        bool valueChanged = DateTimePicker(id, ref localTime);
        if (valueChanged)
        {
            dt = localTime.ToUniversalTime();
        }
        return valueChanged;
    }
    
    public static bool DateTimePickerInLocalZone(string id, ref DateTime dt)
    {
        DateTimeOffset dto = (dt.Kind == DateTimeKind.Utc) 
            ? new DateTimeOffset(dt) 
            : new DateTimeOffset(dt, TimeSpan.Zero); 

        bool valueChanged = DateTimePickerInLocalZone(id, ref dto);
    
        if (valueChanged)
        {
            dt = dto.UtcDateTime; 
        }
        return valueChanged;
    }
}