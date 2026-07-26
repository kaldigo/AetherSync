using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.User;
using LightlessSync.WebAPI;

namespace LightlessSync.Services.TemporarySync;

/// <summary> sends temporary sync source claims and returns the authoritative pair snapshot </summary>
public interface ITemporarySyncTransport
{
    /// <summary> gets whether the Lightless API is connected </summary>
    bool IsConnected { get; }

    /// <summary> gets the temporary sync capabilities from the current connection </summary>
    TemporarySyncCapabilitiesDto Capabilities { get; }

    /// <summary> replaces the observed peers for one temporary sync source </summary>
    /// <param name="source">the source being updated</param>
    /// <param name="revision">the monotonically increasing source revision</param>
    /// <param name="observedHashedCids">the complete observed peer set</param>
    /// <param name="cancellationToken">cancels the request when the connection changes</param>
    Task<IReadOnlyList<TemporarySyncPairDto>> ReplaceClaimsAsync(
        TemporarySyncSource source,
        long revision,
        IReadOnlyList<string> observedHashedCids,
        CancellationToken cancellationToken);

    /// <summary> clears the observed peers for one temporary sync source </summary>
    /// <param name="source">the source being cleared</param>
    /// <param name="cancellationToken">cancels the request when the connection changes</param>
    Task<IReadOnlyList<TemporarySyncPairDto>> ClearClaimsAsync(
        TemporarySyncSource source,
        CancellationToken cancellationToken);
}

public sealed class TemporarySyncTransport(ApiController apiController) : ITemporarySyncTransport
{
    public bool IsConnected => apiController.IsConnected;
    public TemporarySyncCapabilitiesDto Capabilities => apiController.ServerCapabilities.TemporarySync;

    public Task<IReadOnlyList<TemporarySyncPairDto>> ReplaceClaimsAsync(
        TemporarySyncSource source,
        long revision,
        IReadOnlyList<string> observedHashedCids,
        CancellationToken cancellationToken)
        => apiController.TemporarySyncUpdateClaims(
            new TemporarySyncClaimDto(source, revision, [.. observedHashedCids]),
            cancellationToken);

    public Task<IReadOnlyList<TemporarySyncPairDto>> ClearClaimsAsync(
        TemporarySyncSource source,
        CancellationToken cancellationToken)
        => apiController.TemporarySyncClearClaims(source, cancellationToken);
}
