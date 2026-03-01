namespace LightlessSync.Services;

public readonly record struct OptimizationQueueThresholds(
    int TextureQueueWorkerCount,
    int ModelQueueWorkerCount,
    int TextureDownscaleConcurrency,
    int TextureCompressionConcurrency,
    int ModelDecimationConcurrency)
{
    public static OptimizationQueueThresholds Defaults { get; } = new(
        TextureQueueWorkerCount: 2,
        ModelQueueWorkerCount: 2,
        TextureDownscaleConcurrency: 4,
        TextureCompressionConcurrency: 1,
        ModelDecimationConcurrency: 2);

    public OptimizationQueueThresholds Sanitize()
        => new(
            TextureQueueWorkerCount: Math.Max(1, TextureQueueWorkerCount),
            ModelQueueWorkerCount: Math.Max(1, ModelQueueWorkerCount),
            TextureDownscaleConcurrency: Math.Max(1, TextureDownscaleConcurrency),
            TextureCompressionConcurrency: Math.Max(1, TextureCompressionConcurrency),
            ModelDecimationConcurrency: Math.Max(1, ModelDecimationConcurrency));
}

public sealed class OptimizationQueueThresholdService
{
    private readonly OptimizationQueueThresholds _thresholds;

    public OptimizationQueueThresholdService()
    {
        _thresholds = OptimizationQueueThresholds.Defaults.Sanitize();
    }

    public OptimizationQueueThresholds Current
        => _thresholds;
}
