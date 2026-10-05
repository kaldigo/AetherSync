using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services.Diagnostics;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class DownloadDecodeLimiter : IDisposable
{
    private readonly LightlessConfigService _configService;
    private readonly AdjustableConcurrencyLimiter _limiter;
    private readonly AdjustableConcurrencyLimiter _contexts;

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
        _contexts = new AdjustableConcurrencyLimiter(
            logger,
            "DownloadDecodeContexts",
            GetContextLimit(),
            TransferConcurrencyLimits.MaxParallelDownloads + TransferConcurrencyLimits.MaxDownloadDecompressionConcurrency);
        _configService.ConfigSave += HandleConfigSave;
    }

    public int CurrentLimit => _limiter.CurrentLimit;

    internal ConcurrencyLimiterSnapshot GetSnapshot() => _limiter.GetSnapshot();
    internal ConcurrencyLimiterSnapshot GetContextSnapshot() => _contexts.GetSnapshot();

    public void ResetMetrics()
    {
        _limiter.ResetMetrics();
        _contexts.ResetMetrics();
    }

    internal ValueTask<IAsyncDisposable> AcquireContextAsync(CancellationToken token)
        => _contexts.AcquireAsync(token);

    public ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken token)
        => OperationTimingProfile.Current is { } profile
            ? AcquireProfiledAsync(token, profile)
            : _limiter.AcquireAsync(token);

    private async ValueTask<IAsyncDisposable> AcquireProfiledAsync(CancellationToken token, OperationTimingProfile profile)
    {
        var waitStarted = OperationTimingProfile.GetTimestamp();
        IAsyncDisposable lease = await _limiter.AcquireAsync(token).ConfigureAwait(false);
        profile.RecordElapsed("download.decode_limiter_wait", waitStarted);
        return lease;
    }

    public void Dispose()
    {
        _configService.ConfigSave -= HandleConfigSave;
        _limiter.Dispose();
        _contexts.Dispose();
    }

    private int GetConfiguredLimit()
        => TransferConcurrencyLimits.ClampDownloadDecompressionConcurrency(
            _configService.Current.DownloadDecompressionConcurrency);

    private void HandleConfigSave(object? sender, EventArgs e)
    {
        _limiter.UpdateLimit(GetConfiguredLimit());
        _contexts.UpdateLimit(GetContextLimit());
    }

    private int GetContextLimit()
        => TransferConcurrencyLimits.ClampParallelDownloads(_configService.Current.ParallelDownloads) + GetConfiguredLimit();
}
