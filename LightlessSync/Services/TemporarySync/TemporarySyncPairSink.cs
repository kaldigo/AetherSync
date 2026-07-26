using LightlessSync.API.Dto.User;
using LightlessSync.WebAPI;

namespace LightlessSync.Services.TemporarySync;

/// <summary> queues temporary pair snapshots on the normal inbound pair dispatcher </summary>
public interface ITemporarySyncPairSink
{
    /// <summary> queues a snapshot while its originating connection is still current </summary>
    /// <param name="pairs">the authoritative temporary pair snapshot</param>
    /// <param name="isCurrent">checks the originating connection before queued work is applied</param>
    void Apply(IReadOnlyList<TemporarySyncPairDto> pairs, Func<bool> isCurrent);
}

public sealed class TemporarySyncPairSink(ApiController apiController) : ITemporarySyncPairSink
{
    public void Apply(IReadOnlyList<TemporarySyncPairDto> pairs, Func<bool> isCurrent)
    {
        foreach (TemporarySyncPairDto pair in pairs)
        {
            _ = apiController.Client_TemporarySyncPairChanged(pair, isCurrent);
        }
    }
}
