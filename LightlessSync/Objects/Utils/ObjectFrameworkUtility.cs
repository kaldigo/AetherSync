using Dalamud.Plugin.Services;
using LightlessSync.Utils;

namespace LightlessSync.Objects.Utils;

internal static class ObjectFrameworkUtility
{
    public static T RunOnFrameworkThread<T>(IFramework framework, Func<T> func)
    {
        if (FrameworkUnloadUtility.IsGameFrameworkDestroying())
        {
            throw new InvalidOperationException("cannot run framework work while the game framework is destroying");
        }

        if (framework.IsInFrameworkUpdateThread)
        {
            return func();
        }

        return framework.RunOnFrameworkThread(func).GetAwaiter().GetResult();
    }

    public static void RunOnFrameworkThread(IFramework framework, Action action)
    {
        if (FrameworkUnloadUtility.IsGameFrameworkDestroying())
        {
            throw new InvalidOperationException("cannot run framework work while the game framework is destroying");
        }

        if (framework.IsInFrameworkUpdateThread)
        {
            action();
            return;
        }

        framework.RunOnFrameworkThread(action).GetAwaiter().GetResult();
    }

    public static bool TryRunOnFrameworkThread(IFramework framework, Action action)
    {
        if (FrameworkUnloadUtility.IsGameFrameworkDestroying())
        {
            return false;
        }

        if (framework.IsInFrameworkUpdateThread)
        {
            action();
            return true;
        }

        framework.RunOnFrameworkThread(action).GetAwaiter().GetResult();
        return true;
    }

    public static bool IsGameFrameworkDestroying()
        => FrameworkUnloadUtility.IsGameFrameworkDestroying();
}
