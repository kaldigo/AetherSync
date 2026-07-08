namespace LightlessSync.LightlessConfiguration.Configurations;

public static class TransferConcurrencyLimits
{
    public const int MinDownloadDecompressionConcurrency = 1;
    public const int DefaultDownloadDecompressionConcurrency = 1;
    public const int MaxDownloadDecompressionConcurrency = 8;

    public static int ClampDownloadDecompressionConcurrency(int value)
        => Math.Clamp(value, MinDownloadDecompressionConcurrency, MaxDownloadDecompressionConcurrency);
}
