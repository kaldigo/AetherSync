using LightlessSync.LightlessConfiguration;

namespace LightlessSync.Services;

public readonly record struct OptimizationQueueThresholds(
    int TextureQueueWorkerCount,
    int ModelQueueWorkerCount,
    int TextureDownscaleConcurrency,
    int TextureCompressionConcurrency,
    int ModelDecimationConcurrency)
{
    public static OptimizationQueueThresholds Defaults { get; } = new(
        TextureQueueWorkerCount: 3,
        ModelQueueWorkerCount: 2,
        TextureDownscaleConcurrency: 4,
        TextureCompressionConcurrency: 2,
        ModelDecimationConcurrency: 2);

    public OptimizationQueueThresholds Sanitize()
        => new(
            TextureQueueWorkerCount: Math.Max(1, TextureQueueWorkerCount),
            ModelQueueWorkerCount: Math.Max(1, ModelQueueWorkerCount),
            TextureDownscaleConcurrency: Math.Max(1, TextureDownscaleConcurrency),
            TextureCompressionConcurrency: Math.Max(1, TextureCompressionConcurrency),
            ModelDecimationConcurrency: Math.Max(1, ModelDecimationConcurrency));
}

public sealed class OptimizationQueueThresholdService : IDisposable
{
    private readonly PlayerPerformanceConfigService _performanceConfigService;
    private readonly Lock _stateLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private OptimizationQueueThresholds _thresholds;

    public event Action<OptimizationQueueThresholds>? ThresholdsChanged;

    public OptimizationQueueThresholdService(PlayerPerformanceConfigService performanceConfigService)
    {
        _performanceConfigService = performanceConfigService;
        _thresholds = ReadCurrentThresholds();
        _performanceConfigService.ConfigSave += HandleConfigSave;
        _ = Task.Run(WatchThresholdChangesAsync, _disposeCts.Token);
    }

    public OptimizationQueueThresholds Current
    {
        get
        {
            RefreshThresholds(notify: false);
            lock (_stateLock)
            {
                return _thresholds;
            }
        }
    }

    public void Dispose()
    {
        _performanceConfigService.ConfigSave -= HandleConfigSave;
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }

    private void HandleConfigSave(object? sender, EventArgs args)
        => RefreshThresholds(notify: true);

    private async Task WatchThresholdChangesAsync()
    {
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _disposeCts.Token).ConfigureAwait(false);
                RefreshThresholds(notify: true);
            }
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
        {
        }
    }

    private void RefreshThresholds(bool notify)
    {
        var nextThresholds = ReadCurrentThresholds();
        Action<OptimizationQueueThresholds>? handlers = null;

        lock (_stateLock)
        {
            if (nextThresholds.Equals(_thresholds))
            {
                return;
            }

            _thresholds = nextThresholds;
            if (notify)
            {
                handlers = ThresholdsChanged;
            }
        }

        handlers?.Invoke(nextThresholds);
    }

    private OptimizationQueueThresholds ReadCurrentThresholds()
    {
        var config = _performanceConfigService.Current;
        return new OptimizationQueueThresholds(
            TextureQueueWorkerCount: config.TextureQueueWorkerCount,
            ModelQueueWorkerCount: config.ModelQueueWorkerCount,
            TextureDownscaleConcurrency: config.TextureDownscaleConcurrency,
            TextureCompressionConcurrency: config.TextureCompressionConcurrency,
            ModelDecimationConcurrency: config.ModelDecimationConcurrency).Sanitize();
    }
}
