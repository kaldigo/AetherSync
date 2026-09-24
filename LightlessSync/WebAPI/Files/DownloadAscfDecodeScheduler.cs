using ASCF;
using LightlessSync.Services;

namespace LightlessSync.WebAPI.Files;

/// <summary> maps payload relative readiness to the published spool and shared processing capacity </summary>
internal sealed class DownloadAscfDecodeScheduler(
    ProgressiveFileReadStream source,
    long payloadStart,
    DownloadDecodeLimiter limiter) : IAscfStreamDecodeScheduler
{
    public ValueTask WaitForBytesAsync(long encodedLength, CancellationToken token)
        => source.WaitForAvailableLengthAsync(checked(payloadStart + encodedLength), token);

    public ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken token)
        => limiter.AcquireAsync(token);
}
