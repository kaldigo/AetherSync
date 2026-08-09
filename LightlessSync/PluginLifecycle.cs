using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using OtterTex;
using System.Runtime.ExceptionServices;

namespace LightlessSync;

internal sealed class PluginLifecycle(
    IDalamudPluginInterface pluginInterface,
    IFramework framework,
    IGameLifecycle gameLifecycle,
    Func<string, Action<LightlessPlugin>, IHost> hostFactory) : IAsyncDisposable
{
    private const int TraceFileRetentionCount = 9;
    private const int TraceFileDeleteRetryCount = 5;
    private static readonly TimeSpan TraceFileDeleteRetryDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ExternalCleanupTimeout = TimeSpan.FromSeconds(30);

    private IHost? _host;
    private LightlessPlugin? _lightlessPlugin;
    private readonly CancellationTokenSource _traceCleanupCancellation = new();
    private Task? _traceCleanupTask;
    private int _disposeStarted;
    private bool _hostStartRequested;
    private bool _nativeModulesInitialized;

    private void TrackLightlessPlugin(LightlessPlugin plugin)
        => _lightlessPlugin = plugin;

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            InitializeNativeModules();
            var traceDirectory = EnsureTraceDirectory();
            _host = hostFactory(traceDirectory, TrackLightlessPlugin);

            _hostStartRequested = true;
            await _host.StartAsync(cancellationToken).ConfigureAwait(false);
            _traceCleanupTask = Task.Run(
                () => RunTraceCleanupAsync(traceDirectory, _traceCleanupCancellation.Token),
                CancellationToken.None);
        }
        catch
        {
            try
            {
                await DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // keep the original load failure
            }

            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        Exception? failure = null;
        await StopTraceCleanupAsync().ConfigureAwait(false);

        if (_hostStartRequested && _host is not null)
        {
            if (_lightlessPlugin is not null)
            {
                var shutdownMode = PluginShutdownModeResolver.Resolve(gameLifecycle, framework);
                if (shutdownMode == PluginShutdownMode.RestoreExternalState)
                {
                    using var cleanupCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                        gameLifecycle.GameShuttingDownToken,
                        gameLifecycle.DalamudUnloadingToken);
                    cleanupCancellation.CancelAfter(ExternalCleanupTimeout);
                    failure = await CaptureFailureAsync(
                        failure,
                        () => _lightlessPlugin.PrepareForPluginUnloadAsync(shutdownMode, cleanupCancellation.Token)).ConfigureAwait(false);
                }
                else
                {
                    failure = await CaptureFailureAsync(
                        failure,
                        () => _lightlessPlugin.PrepareForPluginUnloadAsync(shutdownMode, CancellationToken.None)).ConfigureAwait(false);
                }
            }

            failure = await CaptureFailureAsync(failure, () => _host.StopAsync()).ConfigureAwait(false);
        }

        failure = await DisposeFrameworkBoundServicesAsync(failure).ConfigureAwait(false);
        failure = CaptureFailure(failure, () => PairAnimationPolicy.CleanupAllPapRebuildTempFiles(null));
        failure = CaptureFailure(failure, UnloadNativeModules);
        _traceCleanupCancellation.Dispose();

        ThrowIfFailed(failure);
    }

    private void InitializeNativeModules()
    {
        if (_nativeModulesInitialized)
        {
            return;
        }

        var pluginDirectory = pluginInterface.AssemblyLocation.DirectoryName
            ?? throw new InvalidOperationException("plugin assembly directory is unavailable");
        _nativeModulesInitialized = true;
        NativeDll.Initialize(pluginDirectory);
        Bc7FNativeModule.Initialize(pluginDirectory);
        Xubc7NativeModule.Initialize(pluginDirectory);
#if LIGHTLESS_TRACY
        TracyNative.Initialize(pluginDirectory);
#endif
    }

    private void UnloadNativeModules()
    {
        if (!_nativeModulesInitialized)
        {
            return;
        }

        _nativeModulesInitialized = false;
        Exception? failure = null;
#if LIGHTLESS_TRACY
        failure = CaptureFailure(failure, TracyNative.Unload);
#endif
        failure = CaptureFailure(failure, Xubc7NativeModule.Unload);
        failure = CaptureFailure(failure, Bc7FNativeModule.Unload);
        ThrowIfFailed(failure);
    }

    private async Task<Exception?> DisposeFrameworkBoundServicesAsync(Exception? failure)
    {
        try
        {
            await FrameworkThreadUtility.RunDuringShutdownAsync(framework, () =>
            {
                failure = CaptureFailure(failure, () => _host?.Dispose());
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }

        return failure;
    }

    private string EnsureTraceDirectory()
    {
        Directory.CreateDirectory(pluginInterface.ConfigDirectory.FullName);

        var traceDirectory = Path.Join(pluginInterface.ConfigDirectory.FullName, "tracelog");
        Directory.CreateDirectory(traceDirectory);
        return traceDirectory;
    }

    private static async Task CleanupOldTraceFilesAsync(string traceDirectory, CancellationToken cancellationToken)
    {
        foreach (var file in Directory.EnumerateFiles(traceDirectory)
                     .Select(static filePath => new FileInfo(filePath))
                     .OrderByDescending(static file => file.LastWriteTimeUtc)
                     .Skip(TraceFileRetentionCount))
        {
            await DeleteTraceFileWithRetryAsync(file, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task RunTraceCleanupAsync(string traceDirectory, CancellationToken cancellationToken)
    {
        try
        {
            await CleanupOldTraceFilesAsync(traceDirectory, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // shutting down
        }
        catch
        {
            // trace retention is best effort
        }
    }

    private async Task StopTraceCleanupAsync()
    {
        _traceCleanupCancellation.Cancel();
        if (_traceCleanupTask is not null)
        {
            await _traceCleanupTask.ConfigureAwait(false);
        }
    }

    private static async Task DeleteTraceFileWithRetryAsync(FileInfo file, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < TraceFileDeleteRetryCount; ++attempt)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                file.Delete();
                return;
            }
            catch when (attempt < TraceFileDeleteRetryCount - 1)
            {
                await Task.Delay(TraceFileDeleteRetryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                return;
            }
        }
    }

    private static Exception? CaptureFailure(Exception? failure, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }

        return failure;
    }

    private static async ValueTask<Exception?> CaptureFailureAsync(Exception? failure, Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }

        return failure;
    }

    private static void ThrowIfFailed(Exception? failure)
    {
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
