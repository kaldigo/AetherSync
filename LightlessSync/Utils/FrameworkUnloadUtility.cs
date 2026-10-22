using Dalamud.Plugin.Services;
using ClientFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace LightlessSync.Utils;

internal static class FrameworkUnloadUtility
{
    public static bool IsPluginUnloadActive(IFramework framework)
        => framework.IsFrameworkUnloading;

    public static unsafe bool IsGameFrameworkExiting()
    {
        var framework = ClientFramework.Instance();
        return framework != null && (framework->IsExiting || framework->IsDestroying || framework->IsFreed);
    }

    public static bool IsUnloadActive(IFramework framework)
        => IsPluginUnloadActive(framework) || IsGameFrameworkExiting();

    public static void ThrowIfGameFrameworkExiting()
    {
        if (IsGameFrameworkExiting())
            throw new InvalidOperationException("cannot run framework work while the game framework is exiting");
    }
}
