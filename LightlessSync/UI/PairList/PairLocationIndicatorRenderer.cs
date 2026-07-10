using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.Interop.Ipc;
using LightlessSync.Services;
using LightlessSync.UI.Optimization.Rows;

namespace LightlessSync.UI.PairList;

public sealed class PairLocationIndicatorRenderer
{
    private const string PopupId = "pair_location";
    private const string TooltipId = "pair_location_tooltip";
    private const ImGuiHoveredFlags InputHoverFlags =
        ImGuiHoveredFlags.AllowWhenBlockedByActiveItem | ImGuiHoveredFlags.AllowWhenDisabled;

    private readonly IpcManager           _ipcManager;
    private readonly LocationShareService _locationShareService;
    private readonly UiSharedService      _uiSharedService;

    public PairLocationIndicatorRenderer(
        IpcManager ipcManager,
        LocationShareService locationShareService,
        UiSharedService uiSharedService)
    {
        _ipcManager           = ipcManager;
        _locationShareService = locationShareService;
        _uiSharedService      = uiSharedService;
    }

    public float Draw(PairUiEntry entry, float currentRightSide, DateTimeOffset now, out bool ownsInput)
    {
        ownsInput = false;
        if (entry.Location is not { } location)
        {
            return currentRightSide;
        }

        var receivesLocation = location.IsReceivedAt(now);
        var sharesLocation = location.IsSharedAt(now);
        if (!receivesLocation && !sharesLocation)
        {
            return currentRightSide;
        }

        var iconColor = receivesLocation
            ? UIColors.Get(sharesLocation ? "LightlessGreen" : "LightlessPurple")
            : UIColors.Get("LightlessYellow");
        var spacing = ImGui.GetStyle().ItemSpacing.X;

        currentRightSide -= _uiSharedService.GetIconSize(FontAwesomeIcon.Globe).X;
        ImGui.SameLine(currentRightSide);
        _uiSharedService.IconText(FontAwesomeIcon.Globe, iconColor);
        ownsInput = UiFlatRow.LastItemUsesInput(InputHoverFlags);

        if (ImGui.IsItemClicked(ImGuiMouseButton.Left) && receivesLocation && _ipcManager.Lifestream.APIAvailable)
        {
            ImGui.OpenPopup(PopupId);
        }

        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        if (_uiSharedService.LightlessTooltipReady(TooltipId, hovered, 0.08f))
        {
            UiSharedService.DrawLightlessTooltip(() => DrawTooltip(entry, location, receivesLocation, sharesLocation));
        }

        if (receivesLocation)
        {
            DrawPopup(location);
        }

        return currentRightSide - spacing;
    }

    private void DrawTooltip(PairUiEntry entry, PairUiLocation location, bool receivesLocation, bool sharesLocation)
    {
        if (!entry.DisplayEntry.Pair.IsOnline)
        {
            ImGui.TextUnformatted("User not online. (´･ω･`)?");
        }
        else if (receivesLocation)
        {
            _uiSharedService.IconText(FontAwesomeIcon.LocationArrow);
            ImGui.SameLine();
            ImGui.TextUnformatted(location.ReceivedLocationText);
            if (_ipcManager.Lifestream.APIAvailable)
            {
                UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
                ImGui.TextUnformatted("Click to teleport to this location");
            }
        }
        else
        {
            ImGui.TextUnformatted("NOT Sharing location with you. o(TヘTo)");
        }

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        if (sharesLocation)
        {
            ImGui.TextUnformatted("Sharing your location. ヾ(•ω•`)o");
            if (location.SharedUntil != DateTimeOffset.MaxValue)
            {
                ImGui.TextUnformatted("Expires at " + location.SharedUntil.ToLocalTime().ToString("g"));
            }
        }
        else
        {
            ImGui.TextUnformatted("NOT sharing your location. ￣へ￣");
        }
    }

    private void DrawPopup(PairUiLocation location)
    {
        using var popup = ImRaii.Popup(PopupId);
        if (!popup || location.ReceivedLocation is not { } locationInfo)
        {
            return;
        }

        var housingAddress = _locationShareService.GetAddressBookEntryByLocation(locationInfo);
        var mapAddress = _locationShareService.GetMapAddressByLocation(locationInfo);
        var lifestreamAvailable = _ipcManager.Lifestream.APIAvailable;
        var canNavigate = housingAddress is not null || mapAddress is not null;

        ImGui.TextUnformatted("Teleport to user?");
        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        if (!lifestreamAvailable)
        {
            ImGui.TextUnformatted("Lifestream IPC is not available. Please ensure Lifestream is enabled");
        }
        else if (canNavigate)
        {
            ImGui.TextUnformatted($"Go to {location.ReceivedLocationText}?");
            ImGui.TextUnformatted("NOTE: Teleporting to maps with multiple aetherytes or instances may not be accurate currently. (ie. Thavnair, Yanxia)");
        }
        else
        {
            ImGui.TextUnformatted("Lifestream cannot teleport here. If you are in a residential area, please make sure you're inside a plot.");
        }

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        if (lifestreamAvailable && canNavigate && DrawNavigateButton(locationInfo, housingAddress, mapAddress))
        {
            ImGui.CloseCurrentPopup();
        }

        if (lifestreamAvailable && canNavigate)
        {
            ImGui.SameLine();
        }

        if (ImGui.Button("Close"))
        {
            ImGui.CloseCurrentPopup();
        }
    }

    private bool DrawNavigateButton(
        LocationInfo location,
        AddressBookEntryTuple? housingAddress,
        string? mapAddress)
    {
        if (location.HouseId is not 0 && housingAddress is not null && ImGui.Button("Navigate"))
        {
            _ipcManager.Lifestream.GoToHousingAddress(housingAddress.Value);
            return true;
        }

        if (location.HouseId is 0 && mapAddress is not null && ImGui.Button("Navigate"))
        {
            _ipcManager.Lifestream.ExecuteLifestreamCommand(mapAddress);
            return true;
        }

        return false;
    }
}
