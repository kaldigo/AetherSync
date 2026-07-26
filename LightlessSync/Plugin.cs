using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace LightlessSync;

public sealed class Plugin : IAsyncDalamudPlugin
{
    private readonly PluginLifecycle _lifecycle;

    public Plugin(IDalamudPluginInterface pluginInterface, ICommandManager commandManager, IDataManager gameData,
        IFramework framework, IGameLifecycle gameLifecycle, IObjectTable objectTable, IClientState clientState, ICondition condition, IChatGui chatGui,
        IGameGui gameGui, IDtrBar dtrBar, IPluginLog pluginLog, ITargetManager targetManager, INotificationManager notificationManager,
        ITextureProvider textureProvider, IContextMenu contextMenu, IGameInteropProvider gameInteropProvider, IGameConfig gameConfig,
        ISigScanner sigScanner, IAddonLifecycle addonLifecycle, IPlayerState playerState)
    {
        var hostDependencies = new PluginHostDependencies(
            pluginInterface,
            commandManager,
            gameData,
            framework,
            objectTable,
            clientState,
            condition,
            chatGui,
            gameGui,
            dtrBar,
            pluginLog,
            targetManager,
            notificationManager,
            textureProvider,
            contextMenu,
            gameInteropProvider,
            gameConfig,
            sigScanner,
            addonLifecycle,
            playerState);

        _lifecycle = new PluginLifecycle(
            pluginInterface,
            framework,
            gameLifecycle,
            (traceDirectory, trackLightlessPlugin) => PluginHostFactory.Build(traceDirectory, hostDependencies, trackLightlessPlugin));
    }

    public Task LoadAsync(CancellationToken cancellationToken)
        => _lifecycle.LoadAsync(cancellationToken);

    public ValueTask DisposeAsync()
        => _lifecycle.DisposeAsync();
}
