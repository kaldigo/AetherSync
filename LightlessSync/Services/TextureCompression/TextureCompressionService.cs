using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.GpuProcessing;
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
    private readonly PlayerPerformanceConfigService _performanceConfigService;
    private readonly GpuProcessingService _gpuProcessingService;
    private readonly IBc7CpuEncoderBackend[] _bc7CpuEncoderBackends;

    public IReadOnlyList<TextureCompressionTarget> SelectableTargets => TextureCompressionCapabilities.SelectableTargets;
    public TextureCompressionTarget DefaultTarget => TextureCompressionCapabilities.DefaultTarget;

    public TextureCompressionService(
        ILogger<TextureCompressionService> logger,
        IpcManager ipcManager,
        FileCacheManager fileCacheManager,
        PlayerPerformanceConfigService performanceConfigService,
        GpuProcessingService gpuProcessingService)
    {
        _logger = logger;
        _ipcManager = ipcManager;
        _fileCacheManager = fileCacheManager;
        _performanceConfigService = performanceConfigService;
        _gpuProcessingService = gpuProcessingService;
        _bc7CpuEncoderBackends = CreateBc7CpuEncoderBackends();
    }

    public bool IsTargetSelectable(TextureCompressionTarget target)
        => TextureCompressionCapabilities.IsSelectable(target);

    public TextureCompressionTarget NormalizeTarget(TextureCompressionTarget? desired)
        => TextureCompressionCapabilities.Normalize(desired);

    public void Dispose()
    { }
}
