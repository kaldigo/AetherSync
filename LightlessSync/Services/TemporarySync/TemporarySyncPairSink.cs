using LightlessSync.API.Dto.User;
using LightlessSync.WebAPI;

namespace LightlessSync.Services.TemporarySync;

/// <summary> reconciles temporary pair snapshots on the normal inbound dispatcher </summary>
public interface ITemporarySyncPairSink
{
    /// <summary> replaces the locally known temporary pair set while its originating connection is still current </summary>
    /// <param name="pairs">the authoritative temporary pair snapshot</param>
    /// <param name="isCurrent">checks the originating connection before queued work is applied</param>
    void Reconcile(IReadOnlyList<TemporarySyncPairDto> pairs, Func<bool> isCurrent);
}

public sealed class TemporarySyncPairSink(ApiController apiController) : ITemporarySyncPairSink
{
    public void Reconcile(IReadOnlyList<TemporarySyncPairDto> pairs, Func<bool> isCurrent)
        => apiController.ReconcileTemporarySyncPairs(pairs, isCurrent);
}
