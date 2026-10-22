using Dalamud.Plugin.Services;

namespace LightlessSync.Utils;

internal static class FrameworkThreadUtility
{
    public static T Run<T>(IFramework framework, Func<T> func)
    {
        FrameworkUnloadUtility.ThrowIfGameFrameworkExiting();
        if (framework.IsInFrameworkUpdateThread)
            return func();

        return framework.RunOnFrameworkThread(() =>
        {
            EnsureFrameworkThread(framework);
            FrameworkUnloadUtility.ThrowIfGameFrameworkExiting();
            return func();
        }).GetAwaiter().GetResult();
    }

    public static void Run(IFramework framework, Action action)
    {
        if (!TryRun(framework, action))
            throw new InvalidOperationException("cannot run native framework work outside the active framework thread");
    }

    public static async Task RunAsync(IFramework framework, Action action, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FrameworkUnloadUtility.ThrowIfGameFrameworkExiting();
        if (framework.IsInFrameworkUpdateThread)
        {
            action();
            return;
        }

        await framework.RunOnTick(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureFrameworkThread(framework);
            FrameworkUnloadUtility.ThrowIfGameFrameworkExiting();
            action();
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public static async Task<T> RunAsync<T>(IFramework framework, Func<T> func, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FrameworkUnloadUtility.ThrowIfGameFrameworkExiting();
        if (framework.IsInFrameworkUpdateThread)
        {
            return func();
        }

        return await framework.RunOnTick(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureFrameworkThread(framework);
            FrameworkUnloadUtility.ThrowIfGameFrameworkExiting();
            return func();
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public static bool TryRun(IFramework framework, Action action)
        => TryRunAsync(framework, action).GetAwaiter().GetResult();

    public static Task<bool> TryRunAsync(IFramework framework, Action action)
    {
        if (FrameworkUnloadUtility.IsGameFrameworkExiting())
        {
            return Task.FromResult(false);
        }

        if (framework.IsInFrameworkUpdateThread)
        {
            action();
            return Task.FromResult(true);
        }

        return framework.RunOnFrameworkThread(() =>
        {
            if (!framework.IsInFrameworkUpdateThread || FrameworkUnloadUtility.IsGameFrameworkExiting())
                return false;

            action();
            return true;
        });
    }

    private static void EnsureFrameworkThread(IFramework framework)
    {
        if (!framework.IsInFrameworkUpdateThread)
            throw new InvalidOperationException("cannot run framework work outside the active framework thread");
    }

    public static Task RunDuringShutdownAsync(IFramework framework, Action action)
    {
        if (framework.IsInFrameworkUpdateThread || FrameworkUnloadUtility.IsGameFrameworkExiting())
        {
            action();
            return Task.CompletedTask;
        }

        return framework.RunOnFrameworkThread(action);
    }

    public static void RunDuringShutdown(IFramework framework, Action action)
        => RunDuringShutdownAsync(framework, action).GetAwaiter().GetResult();
}
