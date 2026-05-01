using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using Pictomancy;

namespace LightlessSync.Services.Rendering;

public sealed class PictomancyService : IDisposable
{
    private readonly ILogger<PictomancyService> _logger;
    private readonly IFramework _framework;
    private bool _initialized;

    public PictomancyService(ILogger<PictomancyService> logger, IDalamudPluginInterface pluginInterface, IFramework framework)
    {
        _logger = logger;
        _framework = framework;

        try
        {
            PctService.Initialize(pluginInterface);
            _initialized = true;
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Pictomancy initialized");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize Pictomancy");
        }
    }

    public void Dispose()
        => FrameworkThreadUtility.RunDuringShutdown(_framework, DisposeInternal);

    private void DisposeInternal()
    {
        if (!_initialized)
            return;

        try
        {
            PctService.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to dispose Pictomancy");
        }
        finally
        {
            _initialized = false;
        }
    }
}
