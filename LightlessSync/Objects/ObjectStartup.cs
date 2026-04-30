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
    private ObjectEditorWindow? _objectEditorWindow;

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

        if (StartupMode != ObjectStartupMode.Runtime)
        {
            return;
        }

        _ = runtimeServices.GetRequiredService<ObjectIpcProviders>();
        Logger.LogInformation("object subsystem runtime startup initialized");
    }

    public void DisposeRuntimeScope()
    {
        if (_objectEditorWindow != null)
        {
            _windowSystem.RemoveWindow(_objectEditorWindow);
            _objectEditorWindow.Dispose();
            _objectEditorWindow = null;
        }

        _runtimeServices = null;
    }

    public void Dispose()
    {
        DisposeRuntimeScope();
        UnsubscribeAll();
    }

    private void WarmupData()
    {
        _serviceProvider.GetRequiredService<IObjectCatalogService>().EnsureWarmup();
        _serviceProvider.GetRequiredService<IObjectFurnitureStainService>().EnsureWarmup();
        Logger.LogInformation("object subsystem data warmup initialized");
    }

    private void HandleUiToggle(UiToggleMessage message)
    {
        if (message.UiType != typeof(ObjectEditorWindow) || StartupMode == ObjectStartupMode.Disabled)
        {
            return;
        }

        if (_objectEditorWindow != null)
        {
            _objectEditorWindow.Toggle();
            return;
        }

        if (_runtimeServices == null)
        {
            Logger.LogWarning("object editor requested before runtime scope was initialized");
            return;
        }

        _objectEditorWindow = _runtimeServices.GetService<ObjectEditorWindow>();
        if (_objectEditorWindow == null)
        {
            Logger.LogWarning("object editor requested but the debug object editor is not registered");
            return;
        }

        _objectEditorWindow.IsOpen = true;
        _windowSystem.AddWindow(_objectEditorWindow);
    }
}
