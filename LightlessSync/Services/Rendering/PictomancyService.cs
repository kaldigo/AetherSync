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
    private PctContext? _context;

    public PictomancyService(ILogger<PictomancyService> logger, IDalamudPluginInterface pluginInterface, IFramework framework)
    {
        _logger = logger;
        _framework = framework;

        try
        {
            _context = PctService.Initialize(pluginInterface, new PctOptions
            {
                EnableKtkOutput = false,
                EnableVfxRenderer = false,
            });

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

    public bool IsAvailable => _context != null;

    private void DisposeInternal()
    {
        var context = _context;
        if (context == null)
            return;

        _context = null;
        try
        {
            context.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to dispose Pictomancy");
        }
    }
}
