using Dalamud.Interface.Windowing;
using LightlessSync.Interop.Ipc;
using LightlessSync.Objects.Catalog;
using LightlessSync.Objects.UI;
using LightlessSync.Objects.UI.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Objects;

internal enum ObjectStartupMode
{
    Disabled,
    OnDemand,
    Runtime,
}

internal sealed class ObjectStartup : MediatorSubscriberBase, IDisposable
{
    public static readonly ObjectStartupMode StartupMode = ObjectStartupMode.OnDemand;

    private readonly IServiceProvider _serviceProvider;
    private readonly WindowSystem _windowSystem;

    private IServiceProvider? _runtimeServices;
    private EditorWindow? _editorWindow;
    private bool _runtimeServicesCreated;

    public ObjectStartup(
        ILogger<ObjectStartup> logger,
        IServiceProvider serviceProvider,
        WindowSystem windowSystem,
        LightlessMediator mediator)
        : base(logger, mediator)
    {
        _serviceProvider = serviceProvider;
        _windowSystem = windowSystem;

        Mediator.Subscribe<UiToggleMessage>(this, HandleUiToggle);
    }

    public void InitializePluginStartup()
    {
        switch (StartupMode)
        {
            case ObjectStartupMode.Disabled:
                Logger.LogInformation("object subsystem startup is disabled");
                return;
            case ObjectStartupMode.OnDemand:
                Logger.LogInformation("object subsystem startup is on demand");
                return;
            case ObjectStartupMode.Runtime:
                WarmupData();
                return;
            default:
                Logger.LogWarning("unknown object subsystem startup mode {StartupMode}", StartupMode);
                return;
        }
    }

    public void InitializeRuntimeScope(IServiceProvider runtimeServices)
    {
        _runtimeServices = runtimeServices;
        _runtimeServicesCreated = false;

        if (StartupMode != ObjectStartupMode.Runtime)
        {
            return;
        }

        _ = runtimeServices.GetRequiredService<ObjectIpcProviders>();
        _runtimeServicesCreated = true;
        Logger.LogInformation("object subsystem runtime startup initialized");
    }

    public bool HasCreatedRuntimeServices
        => _runtimeServicesCreated;

    public void DisposeRuntimeScope()
    {
        if (_editorWindow != null)
        {
            _windowSystem.RemoveWindow(_editorWindow);
            _editorWindow.Dispose();
            _editorWindow = null;
        }

        _runtimeServices = null;
        _runtimeServicesCreated = false;
    }

    public void Dispose()
    {
        DisposeRuntimeScope();
        UnsubscribeAll();
    }

    private void WarmupData()
    {
        _serviceProvider.GetRequiredService<IObjectCatalogService>().EnsureWarmup();
        _serviceProvider.GetRequiredService<IFurnitureStainService>().EnsureWarmup();
        Logger.LogInformation("object subsystem data warmup initialized");
    }

    private void HandleUiToggle(UiToggleMessage message)
    {
        if (message.UiType != typeof(EditorWindow) || StartupMode == ObjectStartupMode.Disabled)
        {
            return;
        }

        if (_editorWindow != null)
        {
            _editorWindow.Toggle();
            return;
        }

        if (_runtimeServices == null)
        {
            Logger.LogWarning("object editor requested before runtime scope was initialized");
            return;
        }

        _editorWindow = _runtimeServices.GetService<EditorWindow>();
        if (_editorWindow == null)
        {
            Logger.LogWarning("object editor requested but the debug object editor is not registered");
            return;
        }

        _runtimeServicesCreated = true;
        _editorWindow.IsOpen = true;
        _windowSystem.AddWindow(_editorWindow);
    }
}
