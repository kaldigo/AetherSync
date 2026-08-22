using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OtterTex;
using System.Runtime.ExceptionServices;

namespace LightlessSync;

internal sealed class PluginLifecycle(
    IDalamudPluginInterface pluginInterface,
    IFramework framework,
    IGameLifecycle gameLifecycle,
    Func<string, ShutdownParticipants, IHost> hostFactory) : IAsyncDisposable
{
    private const int TraceFileRetentionCount = 9;
    private const int TraceFileDeleteRetryCount = 5;
    private static readonly TimeSpan TraceFileDeleteRetryDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ExternalCleanupTimeout = TimeSpan.FromSeconds(30);

    private readonly ShutdownParticipants _terminalShutdown = new();
    private IHost? _host;
    private int _disposeStarted;
    private bool _hostStartRequested;
    private bool _hostStarted;
    private bool _nativeModulesInitialized;

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            InitializeNativeModules();
            var traceDirectory = EnsureTraceDirectory();
            await CleanupOldTraceFilesAsync(traceDirectory, cancellationToken).ConfigureAwait(false);

            _host = hostFactory(traceDirectory, _terminalShutdown);

            // Construct CharacterSyncAlgebra now to validate field registration.
            // Its constructor does not initialize plugins or file transfers.
            _ = _host.Services.GetRequiredService<CharacterSyncAlgebra>();

            _hostStartRequested = true;
            await _host.StartAsync(cancellationToken).ConfigureAwait(false);
            _hostStarted = true;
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

        await ShutdownSequence.RunAsync(_hostStarted && _host is not null ? (Func<Task>)PreparePluginForUnloadAsync : null,
                () => _hostStartRequested && _host is not null ? _host.StopAsync() : Task.CompletedTask,
                _terminalShutdown.ShutdownAsync,
                () => FrameworkThreadUtility.RunDuringShutdownAsync(framework, () => _host?.Dispose()), () =>
                {
                    UnloadNativeModules();
                    return Task.CompletedTask;
                })
            .ConfigureAwait(false);
    }

    private void InitializeNativeModules()
    {
        if (_nativeModulesInitialized)
        {
            return;
        }

        var pluginDirectory = pluginInterface.AssemblyLocation.DirectoryName ??
                              throw new InvalidOperationException("plugin assembly directory is unavailable");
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

    private async Task PreparePluginForUnloadAsync()
    {
        var plugin = _host!.Services.GetRequiredService<LightlessPlugin>();
        var shutdownMode = PluginShutdownModeResolver.Resolve(gameLifecycle, framework);
        if (shutdownMode == PluginShutdownMode.LocalOnly)
        {
            await plugin.PrepareForPluginUnloadAsync(shutdownMode, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        using var cleanupCancellation = CancellationTokenSource.CreateLinkedTokenSource(gameLifecycle.GameShuttingDownToken,
            gameLifecycle.DalamudUnloadingToken);
        cleanupCancellation.CancelAfter(ExternalCleanupTimeout);
        await plugin.PrepareForPluginUnloadAsync(shutdownMode, cleanupCancellation.Token).ConfigureAwait(false);
    }

    private string EnsureTraceDirectory()
    {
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
            for (var attempt = 1; attempt <= TraceFileDeleteRetryCount; ++attempt)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    file.Delete();
                    break;
                }
                catch when (attempt < TraceFileDeleteRetryCount)
                {
                    await Task.Delay(TraceFileDeleteRetryDelay, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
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

    private static void ThrowIfFailed(Exception? failure)
    {
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
