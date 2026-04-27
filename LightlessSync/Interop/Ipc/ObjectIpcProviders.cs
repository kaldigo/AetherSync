using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LightlessSync.Objects.Api;
using LightlessSync.Objects.Runtime;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Helpers;

namespace LightlessSync.Interop.Ipc;

internal sealed class ObjectIpcProviders : IDisposable
{
    private readonly ILogger<ObjectIpcProviders> _logger;
    private readonly IFramework                  _framework;
    private readonly EventProvider               _disposedProvider;
    private readonly EventProvider               _initializedProvider;
    private readonly EventProvider               _persistentSceneChangedProvider;
    private readonly IObjectManager              _objectManager;
    private readonly List<IDisposable>           _providers;
    private readonly Lock                        _pendingPersistentSceneChangedLock = new();

    private bool _pendingPersistentSceneChanged;

    public ObjectIpcProviders(
        ILogger<ObjectIpcProviders> logger,
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        IObjectManager objectManager,
        ObjectApi api)
    {
        _logger                         = logger;
        _framework                      = framework;
        _objectManager                  = objectManager;
        _disposedProvider               = ObjectIpcSubscribers.Disposed.Provider(pluginInterface);
        _initializedProvider            = ObjectIpcSubscribers.Initialized.Provider(pluginInterface);
        _persistentSceneChangedProvider = ObjectIpcSubscribers.PersistentSceneChanged.Provider(pluginInterface);
        _providers =
        [
            ObjectIpcSubscribers.ApiVersion.Provider(pluginInterface, api.PluginState),
            ObjectIpcSubscribers.ApiBreakingVersion.Provider(pluginInterface, api.PluginState),

            ObjectIpcSubscribers.GetLayouts.Provider(pluginInterface, api.Layout),
            ObjectIpcSubscribers.GetLoadedLayouts.Provider(pluginInterface, api.Layout),
            ObjectIpcSubscribers.GetDefaultLayout.Provider(pluginInterface, api.Layout),
            ObjectIpcSubscribers.CreateLayout.Provider(pluginInterface, api.Layout),
            ObjectIpcSubscribers.SaveCurrentLayout.Provider(pluginInterface, api.Layout),
            ObjectIpcSubscribers.SetDefaultLayout.Provider(pluginInterface, api.Layout),
            ObjectIpcSubscribers.ClearDefaultLayout.Provider(pluginInterface, api.Layout),
            ObjectIpcSubscribers.DeleteLayout.Provider(pluginInterface, api.Layout),

            ObjectIpcSubscribers.GetTemporaryLayouts.Provider(pluginInterface, api.TemporaryLayouts),
            ObjectIpcSubscribers.ApplyTemporaryLayout.Provider(pluginInterface, api.TemporaryLayouts),
            ObjectIpcSubscribers.ApplyTemporaryObjectChanges.Provider(pluginInterface, api.TemporaryObjects),
            ObjectIpcSubscribers.UpsertTemporaryObject.Provider(pluginInterface, api.TemporaryObjects),
            ObjectIpcSubscribers.PatchTemporaryObject.Provider(pluginInterface, api.TemporaryObjects),
            ObjectIpcSubscribers.RemoveTemporaryObject.Provider(pluginInterface, api.TemporaryObjects),
            ObjectIpcSubscribers.RemoveTemporaryLayout.Provider(pluginInterface, api.TemporaryLayouts),
            ObjectIpcSubscribers.ApplyTemporaryCollections.Provider(pluginInterface, api.TemporaryCollections),
            ObjectIpcSubscribers.UpsertTemporaryCollection.Provider(pluginInterface, api.TemporaryCollections),
            ObjectIpcSubscribers.RemoveTemporaryCollections.Provider(pluginInterface, api.TemporaryCollections),
            ObjectIpcSubscribers.BuildTemporarySource.Provider(pluginInterface, api.TemporarySourceBuild),

            ObjectIpcSubscribers.GetSceneSnapshot.Provider(pluginInterface, api.Query),
            ObjectIpcSubscribers.GetObject.Provider(pluginInterface, api.Query),

            ObjectIpcSubscribers.CreateObject.Provider(pluginInterface, api.Mutation),
            ObjectIpcSubscribers.ImportObject.Provider(pluginInterface, api.Mutation),
            ObjectIpcSubscribers.UpdateObject.Provider(pluginInterface, api.Mutation),
            ObjectIpcSubscribers.PatchObject.Provider(pluginInterface, api.Mutation),
            ObjectIpcSubscribers.RemoveObject.Provider(pluginInterface, api.Mutation),
            ObjectIpcSubscribers.DuplicateObject.Provider(pluginInterface, api.Mutation),

            ObjectIpcSubscribers.GetRuntimeStates.Provider(pluginInterface, api.Runtime),
            ObjectIpcSubscribers.GetRuntimeState.Provider(pluginInterface, api.Runtime),
        ];

        _framework.Update += HandleFrameworkUpdate;
        _objectManager.PersistentSceneChanged += HandlePersistentSceneChanged;
        _logger.LogInformation("Registered object IPC providers");
        _initializedProvider.Invoke();
    }

    public void Dispose()
    {
        _framework.Update -= HandleFrameworkUpdate;
        _objectManager.PersistentSceneChanged -= HandlePersistentSceneChanged;
        for (var i = _providers.Count - 1; i >= 0; --i)
        {
            _providers[i].Dispose();
        }

        _providers.Clear();
        _persistentSceneChangedProvider.Dispose();
        _initializedProvider.Dispose();
        _disposedProvider.Invoke();
        _disposedProvider.Dispose();
        _logger.LogInformation("Unregistered object IPC providers");
    }

    private void HandlePersistentSceneChanged()
    {
        lock (_pendingPersistentSceneChangedLock)
        {
            _pendingPersistentSceneChanged = true;
        }
    }

    private void HandleFrameworkUpdate(IFramework framework)
    {
        _ = framework;

        var shouldPublish = false;
        lock (_pendingPersistentSceneChangedLock)
        {
            if (_pendingPersistentSceneChanged)
            {
                _pendingPersistentSceneChanged = false;
                shouldPublish = true;
            }
        }

        if (shouldPublish)
        {
            _persistentSceneChangedProvider.Invoke();
        }
    }
}
