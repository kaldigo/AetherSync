using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services.Diagnostics;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class DownloadDecodeLimiter : IDisposable
{
    private readonly LightlessConfigService _configService;
    private readonly AdjustableConcurrencyLimiter _limiter;

    public DownloadDecodeLimiter(
        ILogger<DownloadDecodeLimiter> logger,
        LightlessConfigService configService)
    {
        _configService = configService;
        _limiter = new AdjustableConcurrencyLimiter(
            logger,
            "DownloadDecompression",
            GetConfiguredLimit(),
            TransferConcurrencyLimits.MaxDownloadDecompressionConcurrency);
        _configService.ConfigSave += HandleConfigSave;
    }

    public int CurrentLimit => _limiter.CurrentLimit;

    internal ConcurrencyLimiterSnapshot GetSnapshot() => _limiter.GetSnapshot();

    public void ResetMetrics() => _limiter.ResetMetrics();

    public async ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken token)
    {
        var waitStarted = OperationTimingProfile.GetTimestamp();
        IAsyncDisposable lease = await _limiter.AcquireAsync(token).ConfigureAwait(false);
        OperationTimingProfile.Current?.RecordElapsed("download.decode_limiter_wait", waitStarted);
        return lease;
    }

    public void Dispose()
    {
        _configService.ConfigSave -= HandleConfigSave;
        _limiter.Dispose();
    }

    private int GetConfiguredLimit()
        => TransferConcurrencyLimits.ClampDownloadDecompressionConcurrency(
            _configService.Current.DownloadDecompressionConcurrency);

    private void HandleConfigSave(object? sender, EventArgs e)
        => _limiter.UpdateLimit(GetConfiguredLimit());
}
