using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI.Components.Popup;

public class PopupHandler : WindowMediatorSubscriberBase
{
    private readonly HashSet<IPopupHandler> _handlers;
    private readonly Lock _popupStateLock = new();
    private readonly UiSharedService _uiSharedService;
    private Action? _pendingPopupOpen;
    private IPopupHandler? _currentHandler = null;
    private bool _openPopup;

    public PopupHandler(ILogger<PopupHandler> logger, LightlessMediator mediator, IEnumerable<IPopupHandler> popupHandlers,
        PerformanceCollectorService performanceCollectorService, UiSharedService uiSharedService)
        : base(logger, mediator, "LightlessPopupHandler", performanceCollectorService)
    {
        Flags = ImGuiWindowFlags.NoBringToFrontOnFocus
          | ImGuiWindowFlags.NoDecoration
          | ImGuiWindowFlags.NoInputs
          | ImGuiWindowFlags.NoSavedSettings
          | ImGuiWindowFlags.NoBackground
          | ImGuiWindowFlags.NoMove
          | ImGuiWindowFlags.NoNav
          | ImGuiWindowFlags.NoTitleBar
          | ImGuiWindowFlags.NoFocusOnAppearing;

        IsOpen = false;

        _handlers = popupHandlers.ToHashSet();

        Mediator.Subscribe<OpenBanUserPopupMessage>(this, msg => QueuePopupOpen(() =>
        {
            _currentHandler = _handlers.OfType<BanUserPopupHandler>().Single();
            ((BanUserPopupHandler)_currentHandler).Open(msg);
        }));

        Mediator.Subscribe<OpenBanGroupUserPopupMessage>(this, msg => QueuePopupOpen(() =>
        {
            _currentHandler = _handlers.OfType<BanUserPopupHandler>().Single();
            ((BanUserPopupHandler)_currentHandler).Open(msg);
        }));

        Mediator.Subscribe<OpenCensusPopupMessage>(this, _ => QueuePopupOpen(() =>
        {
            _currentHandler = _handlers.OfType<CensusPopupHandler>().Single();
        }));
        _uiSharedService = uiSharedService;
        DisableWindowSounds = true;
        DisableFadeInFadeOut = true;
    }

    protected override void DrawInternal()
    {
        ApplyPendingPopupOpen();
        if (_currentHandler == null)
        {
            ClosePopupHost();
            return;
        }

        var requestedOpen = _openPopup;
        if (_openPopup)
        {
            ImGui.OpenPopup(WindowName);
            _openPopup = false;
        }

        var viewportSize = ImGui.GetWindowViewport().Size;
        ImGui.SetNextWindowSize(_currentHandler!.PopupSize * ImGuiHelpers.GlobalScale);
        ImGui.SetNextWindowPos(viewportSize / 2, ImGuiCond.Always, new Vector2(0.5f));
        using var popup = ImRaii.Popup(WindowName, ImGuiWindowFlags.Modal);
        if (!popup)
        {
            if (!requestedOpen)
            {
                ClosePopupHost();
            }

            return;
        }

        _currentHandler.DrawContent();
        if (_currentHandler.ShowClose)
        {
            ImGui.Separator();
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Close"))
            {
                ImGui.CloseCurrentPopup();
                ClosePopupHost();
            }
        }
    }

    private void ClosePopupHost()
    {
        lock (_popupStateLock)
        {
            if (_pendingPopupOpen is not null)
            {
                IsOpen = true;
                return;
            }

            _openPopup = false;
            _currentHandler = null;
            IsOpen = false;
        }
    }

    private void QueuePopupOpen(Action open)
    {
        lock (_popupStateLock)
        {
            _pendingPopupOpen = open;
            IsOpen = true;
        }
    }

    private void ApplyPendingPopupOpen()
    {
        lock (_popupStateLock)
        {
            if (_pendingPopupOpen is not { } open)
            {
                return;
            }

            _pendingPopupOpen = null;
            open();
            _openPopup = true;
        }
    }
}