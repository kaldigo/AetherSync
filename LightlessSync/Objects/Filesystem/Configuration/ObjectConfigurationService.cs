using System.Text.Json;
using Microsoft.Extensions.Logging;
using LightlessSync.Objects.Filesystem.Storage;

namespace LightlessSync.Objects.Filesystem.Configuration;

internal sealed class ObjectConfiguration
{
    public int Version { get; set; } = 1;
    public ObjectAssetCaptureConfiguration AssetCapture { get; set; } = new();
}

internal sealed class ObjectAssetCaptureConfiguration
{
    public bool EnableRuntimeCapture { get; set; }
}

/// <summary> loads and saves config </summary>
internal interface IObjectConfigurationService
{
    /// <summary> gets the current config </summary>
    ObjectConfiguration Current { get; }

    /// <summary> saves the current config </summary>
    void Save();
}

internal sealed class ObjectConfigurationService : IObjectConfigurationService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly ILogger<ObjectConfigurationService> _logger;
    private readonly IObjectStoragePathService _pathService;
    private readonly IObjectFileSystem _fileSystem;
    private readonly Lock _lock = new();

    private ObjectConfiguration _current;

    public ObjectConfigurationService(
        ILogger<ObjectConfigurationService> logger,
        IObjectStoragePathService pathService,
        IObjectFileSystem fileSystem)
    {
        _logger = logger;
        _pathService = pathService;
        _fileSystem = fileSystem;
        _current = LoadOrCreate();
    }

    public ObjectConfiguration Current
    {
        get
        {
            lock (_lock)
            {
                return _current;
            }
        }
    }

    public void Save()
    {
        lock (_lock)
        {
            TryWriteConfiguration(_current);
        }
    }

    private ObjectConfiguration LoadOrCreate()
    {
        if (!_fileSystem.FileExists(_pathService.ObjectConfigurationPath))
        {
            ObjectConfiguration configuration = new();
            TryWriteConfiguration(configuration);
            return configuration;
        }

        try
        {
            ObjectConfiguration? configuration = JsonSerializer.Deserialize<ObjectConfiguration>(
                _fileSystem.ReadAllText(_pathService.ObjectConfigurationPath),
                JsonOptions);
            if (configuration is not null)
            {
                configuration.AssetCapture ??= new ObjectAssetCaptureConfiguration();
                return configuration;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "failed to load object config");
        }

        ObjectConfiguration fallbackConfiguration = new();
        TryWriteConfiguration(fallbackConfiguration);
        return fallbackConfiguration;
    }

    private void TryWriteConfiguration(ObjectConfiguration configuration)
    {
        try
        {
            string json = JsonSerializer.Serialize(configuration, JsonOptions);
            _fileSystem.WriteAllTextAtomic(_pathService.ObjectConfigurationPath, json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "failed to save object config");
        }
    }
}
