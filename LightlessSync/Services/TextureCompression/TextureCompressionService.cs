using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.Platform;
using Microsoft.Extensions.Logging;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService : IDisposable
{
    private const int MaxTexMipLevels = 13;

    private readonly ILogger<TextureCompressionService> _logger;
    private readonly IpcManager _ipcManager;
    private readonly FileCacheManager _fileCacheManager;
    private readonly Bc7FEncoder _bc7fEncoder;

    private readonly bool _isWine;

    public IReadOnlyList<TextureCompressionTarget> SelectableTargets => TextureCompressionCapabilities.SelectableTargets;
    public TextureCompressionTarget DefaultTarget => TextureCompressionCapabilities.DefaultTarget;

    public TextureCompressionService(
        ILogger<TextureCompressionService> logger,
        IpcManager ipcManager,
        FileCacheManager fileCacheManager,
        IPlatformPaths platformPaths)
    {
        _logger = logger;
        _ipcManager = ipcManager;
        _fileCacheManager = fileCacheManager;
        _bc7fEncoder = new Bc7FEncoder(_logger);
        _isWine = platformPaths.IsWine;
    }

    public bool IsTargetSelectable(TextureCompressionTarget target)
        => TextureCompressionCapabilities.IsSelectable(target);

    public TextureCompressionTarget NormalizeTarget(TextureCompressionTarget? desired)
        => TextureCompressionCapabilities.Normalize(desired);

    public void Dispose()
    { }
}
