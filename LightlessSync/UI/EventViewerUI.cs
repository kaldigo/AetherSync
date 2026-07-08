using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.Services;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Optimization;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;

namespace LightlessSync.UI;

internal class EventViewerUI : WindowMediatorSubscriberBase
{
    private readonly EventAggregator _eventAggregator;
    private readonly UiSharedService _uiSharedService;
    private readonly UiDerivedListCache<EventFilterKey, Event> _filteredEvents = new();
    private List<Event> _currentEvents = new();
    private int _eventSnapshotVersion;
    private string _filterFreeText = string.Empty;
    private string _filterCharacter = string.Empty;
    private string _filterUid = string.Empty;
    private string _filterSource = string.Empty;
    private string _filterEvent = string.Empty;

    public EventViewerUI(ILogger<EventViewerUI> logger, LightlessMediator mediator,
        EventAggregator eventAggregator, UiSharedService uiSharedService, PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Event Viewer", performanceCollectorService)
    {
        _eventAggregator = eventAggregator;
        _uiSharedService = uiSharedService;
        WindowBuilder.For(this)
            .SetSizeConstraints(new Vector2(600, 500), new Vector2(1000, 2000))
            .Apply();
    }

    private void ClearFilters()
    {
        _filterFreeText = string.Empty;
        _filterCharacter = string.Empty;
        _filterUid = string.Empty;
        _filterSource = string.Empty;
        _filterEvent = string.Empty;
        _filteredEvents.Clear();
    }

    public override void OnOpen()
    {
        RefreshEvents();
        ClearFilters();
    }

    protected override void DrawInternal()
    {
        using (ImRaii.Disabled(!_eventAggregator.NewEventsAvailable))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.ArrowsToCircle, "Refresh events"))
            {
                RefreshEvents();
            }
        }

        if (_eventAggregator.NewEventsAvailable)
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            UiSharedService.ColorTextWrapped("New events are available, press refresh to update", UIColors.Get("LightlessYellow"));
        }

        var buttonSize = _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.FolderOpen, "Open EventLog Folder");
        var dist = ImGui.GetWindowContentRegionMax().X - buttonSize;
        ImGui.SameLine(dist);
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.FolderOpen, "Open EventLog folder"))
        {
            ProcessStartInfo ps = new()
            {
                FileName = _eventAggregator.EventLogFolder,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Normal
            };
            Process.Start(ps);
        }

        _uiSharedService.BigText("Last Events");
        var foldOut = ImRaii.TreeNode("Filter");
        if (foldOut)
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Ban, "Clear Filters"))
            {
                ClearFilters();
            }
            bool changedFilter = false;
            ImGui.SetNextItemWidth(200);
            changedFilter |= ImGui.InputText("Search all columns", ref _filterFreeText, 50);
            ImGui.SetNextItemWidth(200);
            changedFilter |= ImGui.InputText("Filter by Source", ref _filterSource, 50);
            ImGui.SetNextItemWidth(200);
            changedFilter |= ImGui.InputText("Filter by UID", ref _filterUid, 50);
            ImGui.SetNextItemWidth(200);
            changedFilter |= ImGui.InputText("Filter by Character", ref _filterCharacter, 50);
            ImGui.SetNextItemWidth(200);
            changedFilter |= ImGui.InputText("Filter by Event", ref _filterEvent, 50);
            if (changedFilter) _filteredEvents.Clear();
        }
        foldOut.Dispose();

        var filteredEvents = _filteredEvents.Get(CreateFilterKey(), BuildFilteredEvents);

        var cursorPos = ImGui.GetCursorPosY();
        var max = ImGui.GetWindowContentRegionMax();
        var min = ImGui.GetWindowContentRegionMin();
        var width = max.X - min.X;
        var height = max.Y - cursorPos;
        using var table = ImRaii.Table("eventTable", 6, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg,
            new Vector2(width, height));
        if (table)
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn(string.Empty, ImGuiTableColumnFlags.NoSort);
            ImGui.TableSetupColumn("Time");
            ImGui.TableSetupColumn("Source");
            ImGui.TableSetupColumn("UID");
            ImGui.TableSetupColumn("Character");
            ImGui.TableSetupColumn("Event", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();
            UiVirtualList.DrawTableRows(
                filteredEvents,
                UiVirtualListOptions.Rows(ImGui.GetFrameHeightWithSpacing()),
                DrawEventColumns);
        }
    }

    private void RefreshEvents()
    {
        _currentEvents = _eventAggregator.EventList.Value.OrderByDescending(f => f.EventTime).ToList();
        _eventSnapshotVersion++;
        _filteredEvents.Clear();
    }

    private EventFilterKey CreateFilterKey()
        => new(_eventSnapshotVersion, _filterFreeText, _filterSource, _filterUid, _filterCharacter, _filterEvent);

    private List<Event> BuildFilteredEvents()
    {
        var rows = new List<Event>(_currentEvents.Count);
        foreach (var ev in _currentEvents)
        {
            if (EventPassesFilters(ev))
            {
                rows.Add(ev);
            }
        }

        return rows;
    }

    private bool EventPassesFilters(Event ev)
        => EventMatchesAnyColumn(ev, _filterFreeText)
           && UiSearch.Matches(ev.UID, _filterUid)
           && UiSearch.Matches(ev.EventSource, _filterSource)
           && UiSearch.Matches(ev.Character, _filterCharacter)
           && UiSearch.Matches(ev.Message, _filterEvent);

    private static bool EventMatchesAnyColumn(Event ev, string filter)
        => filter.Length == 0
           || UiSearch.Matches(ev.EventSource, filter)
           || UiSearch.Matches(ev.Character, filter)
           || UiSearch.Matches(ev.UID, filter)
           || UiSearch.Matches(ev.Message, filter);

    private void DrawEventColumns(Event ev, int _)
    {
        ImGui.TableSetColumnIndex(0);
        _uiSharedService.IconText(EventIcon(ev.EventSeverity), EventIconColor(ev.EventSeverity));
        UiSharedService.AttachToolTip(ev.EventSeverity.ToString());

        ImGui.TableSetColumnIndex(1);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(ev.EventTime.ToString("G", CultureInfo.CurrentCulture));

        ImGui.TableSetColumnIndex(2);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(ev.EventSource);

        ImGui.TableSetColumnIndex(3);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(string.IsNullOrEmpty(ev.UID) ? "--" : ev.UID);

        ImGui.TableSetColumnIndex(4);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(string.IsNullOrEmpty(ev.Character) ? "--" : ev.Character);

        ImGui.TableSetColumnIndex(5);
        ImGui.AlignTextToFramePadding();
        var fullText = ev.Message ?? string.Empty;
        var text = UiText.ClipToWidth(fullText, ImGui.GetContentRegionAvail().X);
        ImGui.TextUnformatted(text);
        if (!string.Equals(text, fullText, StringComparison.Ordinal))
        {
            UiSharedService.AttachToolTip(fullText);
        }
    }

    private static FontAwesomeIcon EventIcon(EventSeverity severity)
        => severity switch
        {
            EventSeverity.Informational => FontAwesomeIcon.InfoCircle,
            EventSeverity.Warning => FontAwesomeIcon.ExclamationTriangle,
            EventSeverity.Error => FontAwesomeIcon.Cross,
            _ => FontAwesomeIcon.QuestionCircle
        };

    private static Vector4? EventIconColor(EventSeverity severity)
        => severity switch
        {
            EventSeverity.Warning => UIColors.Get("LightlessYellow"),
            EventSeverity.Error => ImGuiColors.DalamudRed,
            _ => null
        };

    private readonly record struct EventFilterKey(
        int Version,
        string FreeText,
        string Source,
        string Uid,
        string Character,
        string Event);
}
