using System.Collections.Concurrent;
using Dalamud.Plugin;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Penumbra.Api.IpcSubscribers;

// i'm so sorry otter, i feel bad for doing this but it's the only solution i got currently.

namespace LightlessSync.Interop.Ipc.Penumbra;

internal sealed class PenumbraRuntimeMonitor : IHostedService, IDisposable
{
    private sealed record ConfigurationState(string? ExportRoot, bool UseFilesystemFallback)
    {
        public static ConfigurationState Empty { get; } = new(null, false);
    }

    private const string ConfigurationFileName = "Penumbra.json";
    private const int ConfigurationReadAttempts = 5;

    private static readonly TimeSpan CandidatePollInterval = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan CandidateTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ConfigurationRefreshDelay = TimeSpan.FromMilliseconds(100);

    private readonly ILogger<PenumbraRuntimeMonitor>    _logger;
    private readonly IDalamudPluginInterface            _pluginInterface;
    private readonly PenumbraRuntimePolicy              _policy;
    private readonly PenumbraRuntimeFiles               _files;
    private readonly ConcurrentDictionary<string, byte> _activeCandidates = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource            _shutdown = new();
    private readonly Lock                               _watcherLock = new();
    private readonly string                             _configurationPath;

    private ConfigurationState _configuration = ConfigurationState.Empty;
    private FileSystemWatcher? _configurationWatcher;
    private FileSystemWatcher? _exportWatcher;
    private IDisposable? _creatingPcp;
    private long _configurationRefreshVersion;
    private int _started;

    internal PenumbraRuntimeMonitor(
        ILogger<PenumbraRuntimeMonitor> logger,
        IDalamudPluginInterface pluginInterface,
        PenumbraRuntimePolicy policy,
        PenumbraRuntimeFiles files)
    {
        _logger             = logger;
        _pluginInterface    = pluginInterface;
        _policy             = policy;
        _files              = files;
        _configurationPath  = Path.Combine(
            pluginInterface.ConfigDirectory.Parent?.FullName ?? pluginInterface.ConfigDirectory.FullName,
            ConfigurationFileName);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return Task.CompletedTask;
        }

        _creatingPcp = CreatingPcp.Subscriber(_pluginInterface, HandleCreatingPcp);
        StartConfigurationWatcher();
        if (TryReadConfiguration(out var configuration))
        {
            ApplyConfiguration(configuration);
        }
        else
        {
            QueueConfigurationRefresh();
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _started, 0) == 0)
        {
            return;
        }

        _shutdown.Cancel();
        _creatingPcp?.Dispose();
        _creatingPcp = null;

        lock (_watcherLock)
        {
            _configurationWatcher?.Dispose();
            _exportWatcher?.Dispose();
            _configurationWatcher = null;
            _exportWatcher = null;
        }
    }

    private void StartConfigurationWatcher()
    {
        var directory = Path.GetDirectoryName(_configurationPath);
        if (directory is null || !Directory.Exists(directory))
        {
            _logger.LogWarning("Could not monitor Penumbra PCP settings because its configuration directory is unavailable");
            return;
        }

        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(directory, ConfigurationFileName)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.CreationTime | NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            watcher.Changed += HandleConfigurationChanged;
            watcher.Created += HandleConfigurationChanged;
            watcher.Deleted += HandleConfigurationChanged;
            watcher.Renamed += HandleConfigurationRenamed;
            watcher.EnableRaisingEvents = true;
            _configurationWatcher = watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            watcher?.Dispose();
            _logger.LogWarning(ex, "Could not monitor Penumbra's PCP settings");
        }
    }

    private void HandleConfigurationChanged(object sender, FileSystemEventArgs args)
        => QueueConfigurationRefresh();

    private void HandleConfigurationRenamed(object sender, RenamedEventArgs args)
        => QueueConfigurationRefresh();

    private void QueueConfigurationRefresh()
    {
        var version = Interlocked.Increment(ref _configurationRefreshVersion);
        _ = RefreshConfigurationAsync(version);
    }

    private async Task RefreshConfigurationAsync(long version)
    {
        try
        {
            await Task.Delay(ConfigurationRefreshDelay, _shutdown.Token).ConfigureAwait(false);
            for (var attempt = 0;
                 attempt < ConfigurationReadAttempts
                 && version == Volatile.Read(ref _configurationRefreshVersion)
                 && !_shutdown.IsCancellationRequested;
                 ++attempt)
            {
                if (TryReadConfiguration(out var configuration))
                {
                    ApplyConfiguration(configuration);
                    return;
                }

                await Task.Delay(ConfigurationRefreshDelay, _shutdown.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
    }

    private bool TryReadConfiguration(out ConfigurationState configuration)
    {
        configuration = ConfigurationState.Empty;
        try
        {
            using var stream = new FileStream(
                _configurationPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            using var jsonReader = new JsonTextReader(reader);
            var data = JObject.Load(jsonReader);

            var exportRoot = data.Value<string>("ExportDirectory");
            if (string.IsNullOrWhiteSpace(exportRoot))
            {
                exportRoot = data.Value<string>("ModDirectory");
            }

            exportRoot = string.IsNullOrWhiteSpace(exportRoot)
                ? null
                : NormalizePath(exportRoot);
            var allowIpc = data["PcpSettings"]?.Value<bool?>("AllowIpc");
            configuration = new ConfigurationState(exportRoot, allowIpc != true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private void ApplyConfiguration(ConfigurationState configuration)
    {
        Volatile.Write(ref _configuration, configuration);

        lock (_watcherLock)
        {
            if (Volatile.Read(ref _started) == 0)
            {
                return;
            }

            if (!configuration.UseFilesystemFallback
                || configuration.ExportRoot is null
                || !Directory.Exists(configuration.ExportRoot))
            {
                _exportWatcher?.Dispose();
                _exportWatcher = null;
                return;
            }

            if (_exportWatcher is not null
                && string.Equals(_exportWatcher.Path, configuration.ExportRoot, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _exportWatcher?.Dispose();
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(configuration.ExportRoot)
                {
                    Filter = "*",
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.DirectoryName,
                };
                watcher.Created += HandleExportDirectoryCreated;
                watcher.Error += HandleExportWatcherError;
                watcher.EnableRaisingEvents = true;
                _exportWatcher = watcher;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                watcher?.Dispose();
                _exportWatcher = null;
                _logger.LogWarning(ex, "Could not monitor Penumbra's PCP export directory {directory}", configuration.ExportRoot);
            }
        }
    }

    private void HandleExportDirectoryCreated(object sender, FileSystemEventArgs args)
    {
        var configuration = Volatile.Read(ref _configuration);
        if (!configuration.UseFilesystemFallback
            || configuration.ExportRoot is null
            || !_activeCandidates.TryAdd(args.FullPath, 0))
        {
            return;
        }

        _ = InspectCandidateAsync(args.FullPath, configuration.ExportRoot);
    }

    private void HandleExportWatcherError(object sender, ErrorEventArgs args)
    {
        lock (_watcherLock)
        {
            if (_exportWatcher is not { } watcher || !ReferenceEquals(watcher, sender))
            {
                return;
            }

            watcher.Dispose();
            _exportWatcher = null;
        }

        _logger.LogWarning(args.GetException(), "Penumbra PCP export monitoring stopped unexpectedly and will be restarted");
        QueueConfigurationRefresh();
    }

    private async Task InspectCandidateAsync(string stagingDirectory, string exportRoot)
    {
        try
        {
            var expiresAt = DateTime.UtcNow + CandidateTimeout;
            while (DateTime.UtcNow < expiresAt && IsCurrentFallback(exportRoot))
            {
                switch (_files.Probe(stagingDirectory, exportRoot))
                {
                    case PenumbraRuntimeFileState.Invalid:
                        return;
                    case PenumbraRuntimeFileState.Valid:
                        if (await _policy.TryHandleFilesystemAsync(stagingDirectory, exportRoot).ConfigureAwait(false))
                        {
                            return;
                        }

                        break;
                }

                await Task.Delay(CandidatePollInterval, _shutdown.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not inspect Penumbra PCP staging directory {directory}", stagingDirectory);
        }
        finally
        {
            _activeCandidates.TryRemove(stagingDirectory, out _);
        }
    }

    private bool IsCurrentFallback(string exportRoot)
    {
        var configuration = Volatile.Read(ref _configuration);
        return !_shutdown.IsCancellationRequested
            && configuration.UseFilesystemFallback
            && string.Equals(configuration.ExportRoot, exportRoot, StringComparison.OrdinalIgnoreCase);
    }

    private void HandleCreatingPcp(JObject data, ushort objectIndex, string directory)
    {
        var exportRoot = Volatile.Read(ref _configuration).ExportRoot;
        if (exportRoot is null)
        {
            _logger.LogWarning("Could not verify PCP export for object index {objectIndex} because Penumbra's export directory is unavailable", objectIndex);
            return;
        }

        _policy.Handle(data, objectIndex, directory, exportRoot);
    }

    private static string NormalizePath(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
