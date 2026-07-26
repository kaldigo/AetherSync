using Dalamud.Plugin.Services;

namespace LightlessSync.Utils;

internal enum PluginShutdownMode
{
    RestoreExternalState,
    LocalOnly,
}

internal static class PluginShutdownModeResolver
{
    public static PluginShutdownMode Resolve(IGameLifecycle gameLifecycle, IFramework framework)
        => Resolve(
            gameLifecycle.GameShuttingDownToken.IsCancellationRequested,
            gameLifecycle.DalamudUnloadingToken.IsCancellationRequested,
            framework.IsFrameworkUnloading,
            FrameworkUnloadUtility.IsGameFrameworkExiting());

    internal static PluginShutdownMode Resolve(
        bool gameShuttingDown,
        bool dalamudUnloading,
        bool frameworkUnloading,
        bool gameFrameworkExiting)
        => gameShuttingDown || dalamudUnloading || frameworkUnloading || gameFrameworkExiting
            ? PluginShutdownMode.LocalOnly
            : PluginShutdownMode.RestoreExternalState;
}
