using LightlessSync.LightlessConfiguration.Configurations;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace LightlessSync.LightlessConfiguration;

public class ConfigurationSaveService : IHostedService
{
    private static readonly JsonSerializerOptions CompactJsonOptions = new();
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    private readonly HashSet<IConfigService<ILightlessConfiguration>> _configsToSave = [];
    private readonly ILogger<ConfigurationSaveService> _logger;
    private readonly Lock _configSaveLock = new();
    private readonly CancellationTokenSource _saveCts = new();
    private Task? _saveTask;
    public const string BackupFolder = "config_backup";

    internal static string GetBackupSearchPattern(string configurationName)
        => Path.GetFileNameWithoutExtension(configurationName) + ".*" + Path.GetExtension(configurationName);

    public ConfigurationSaveService(ILogger<ConfigurationSaveService> logger, IEnumerable<IConfigService<ILightlessConfiguration>> configs)
    {
        foreach (var config in configs)
        {
            config.ConfigSave += OnConfigurationSave;
        }
        _logger = logger;
    }

    private void OnConfigurationSave(object? sender, EventArgs e)
    {
        if (sender is not IConfigService<ILightlessConfiguration> config)
        {
            return;
        }

        QueueSave(config);
    }

    private void QueueSave(IConfigService<ILightlessConfiguration> config)
    {
        lock (_configSaveLock)
        {
            _configsToSave.Add(config);
        }
    }

    private async Task RunSaveLoopAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                try
                {
                    await SaveConfigs().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error during SaveConfigs");
                }

                await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task SaveConfigs()
    {
        List<IConfigService<ILightlessConfiguration>> configList;
        lock (_configSaveLock)
        {
            if (_configsToSave.Count == 0) return;
            configList = _configsToSave.ToList();
            _configsToSave.Clear();
        }

        foreach (var config in configList)
        {
            if (!await SaveConfig(config).ConfigureAwait(false))
            {
                QueueSave(config);
            }
        }
    }

    private async Task<bool> SaveConfig(IConfigService<ILightlessConfiguration> config)
    {
        _logger.LogTrace("Saving {configName}", config.ConfigurationName);
        var isTempCollections = string.Equals(config.ConfigurationName, TempCollectionConfigService.ConfigName, StringComparison.OrdinalIgnoreCase);

        if (!isTempCollections && File.Exists(config.ConfigurationPath))
        {
            try
            {
                var configDir = Path.GetDirectoryName(config.ConfigurationPath)
                    ?? throw new InvalidOperationException($"Configuration path has no directory: {config.ConfigurationPath}");
                var configBackupFolder = Path.Join(configDir, BackupFolder);
                if (!Directory.Exists(configBackupFolder))
                    Directory.CreateDirectory(configBackupFolder);

                var configName = Path.GetFileNameWithoutExtension(config.ConfigurationName);
                var configExtension = Path.GetExtension(config.ConfigurationName);
                var backupPath = Path.Combine(configBackupFolder, $"{configName}.{DateTime.Now:yyyyMMddHHmmss}{configExtension}");
                _logger.LogTrace("Backing up current config to {backupPath}", backupPath);
                File.Copy(config.ConfigurationPath, backupPath, overwrite: true);
                File.SetLastWriteTimeUtc(backupPath, DateTime.UtcNow);

                var existingConfigs = new DirectoryInfo(configBackupFolder).EnumerateFiles(GetBackupSearchPattern(config.ConfigurationName))
                    .OrderByDescending(c => c.LastWriteTime).ToList();
                foreach (var oldBackup in existingConfigs.Skip(10))
                {
                    oldBackup.Delete();
                }
            }
            catch (Exception ex)
            {
                // ignore if file cannot be backed up
                _logger.LogWarning(ex, "Could not create backup for {config}", config.ConfigurationPath);
            }
        }

        var temp = config.ConfigurationPath + ".tmp";
        try
        {
            var current = config.Current;
            await using (var stream = new FileStream(
                             temp,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await JsonSerializer.SerializeAsync(
                        stream,
                        current,
                        current.GetType(),
                        isTempCollections ? CompactJsonOptions : IndentedJsonOptions)
                    .ConfigureAwait(false);
            }

            File.Move(temp, config.ConfigurationPath, true);
            config.UpdateLastWriteTime();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during config save of {config}", config.ConfigurationName);
            return false;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _saveTask = Task.Run(() => RunSaveLoopAsync(_saveCts.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _saveCts.CancelAsync().ConfigureAwait(false);

        if (_saveTask is not null)
        {
            await _saveTask.ConfigureAwait(false);
        }

        await Task.Run(SaveConfigs).ConfigureAwait(false);
        _saveCts.Dispose();
    }
}
