namespace LightlessSync.LightlessConfiguration.Configurations;

public static class TransferConcurrencyLimits
{
    public const int MinParallelDownloads = 1;
    public const int MaxParallelDownloads = 64;
    private const int MaxRecommendedParallelDownloads = 32;

    public const int MinDownloadDecompressionConcurrency = 1;
    public const int MaxDownloadDecompressionConcurrency = 32;
    private const int MinRecommendedDownloadDecompressionConcurrency = 2;
    private const int MaxRecommendedDownloadDecompressionConcurrency = 16;

    public const int MinConcurrentPairApplications = 1;
    public const int MaxConcurrentPairApplications = 6;
    private const int MinRecommendedConcurrentPairApplications = 3;

    public static readonly TransferConcurrencyRecommendation LegacyDefaults = new(10, 1, 3);

    public static TransferConcurrencyRecommendation Recommended
        => GetRecommendation(Environment.ProcessorCount);

    public static int DefaultParallelDownloads => Recommended.ParallelDownloads;
    public static int DefaultDownloadDecompressionConcurrency => Recommended.ProcessingWorkers;
    public static int DefaultConcurrentPairApplications => Recommended.ConcurrentPairs;

    public static int ClampParallelDownloads(int value)
        => Math.Clamp(value, MinParallelDownloads, MaxParallelDownloads);

    public static int ClampDownloadDecompressionConcurrency(int value)
        => Math.Clamp(value, MinDownloadDecompressionConcurrency, MaxDownloadDecompressionConcurrency);

    public static int ClampConcurrentPairApplications(int value)
        => Math.Clamp(value, MinConcurrentPairApplications, MaxConcurrentPairApplications);

    private static TransferConcurrencyRecommendation GetRecommendation(int logicalProcessorCount)
    {
        var logicalProcessors = Math.Max(1, logicalProcessorCount);

        var estimatedPhysicalCores = Math.Max(1, (logicalProcessors + 1) / 2); // assume hyperthreading
        var processingWorkers = Math.Clamp(
            estimatedPhysicalCores - 2, // leave 2 for the game and other stuff
            MinRecommendedDownloadDecompressionConcurrency,
            MaxRecommendedDownloadDecompressionConcurrency);
        var parallelDownloads = Math.Min(
            processingWorkers * 2,
            MaxRecommendedParallelDownloads);
        var concurrentPairs = Math.Clamp(
            (processingWorkers + 1) / 2,
            MinRecommendedConcurrentPairApplications,
            MaxConcurrentPairApplications);

        return new TransferConcurrencyRecommendation(
            parallelDownloads,
            processingWorkers,
            concurrentPairs);
    }
}

public readonly record struct TransferConcurrencyRecommendation(
    int ParallelDownloads,
    int ProcessingWorkers,
    int ConcurrentPairs);
