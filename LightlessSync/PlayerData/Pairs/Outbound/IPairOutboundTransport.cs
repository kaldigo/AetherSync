using LightlessSync.API.Data;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.SignalR;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>
/// Prepares file-backed fields and sends updates for
/// <see cref="PairOutboundDistributionCoordinator"/>. The coordinator selects
/// recipients, orders sends, and retries failures. Send methods return false
/// when there are no recipients or the server does not support that method.
/// </summary>
internal interface IPairOutboundTransport
{
    ValueTask<PulsarPreparationResult> PreparePulsarAsync(ApiConnectionSession session, PulsarData? data,
        IReadOnlyList<UserData> recipients, CancellationToken cancellationToken);

    Task<PairModDeltaDto> PrepareModsAsync(ApiConnectionSession session, PairModDeltaDto data, List<UserData> recipients,
        CancellationToken cancellationToken);

    Task<bool> SendFullAsync(ApiConnectionSession session, CharacterData data, List<UserData> recipients,
        CancellationToken cancellationToken);

    Task<bool> SendVisualBatchAsync(ApiConnectionSession session, PairOutboundDto<PairVisualDeltaDto> payload,
        CancellationToken cancellationToken);

    Task<bool> SendModsAsync(ApiConnectionSession session, UserModDataMessageDto payload,
        CancellationToken cancellationToken);
}

/// <summary>Uploads pair files and sends pair updates through <see cref="ApiController"/>.</summary>
internal sealed class PairOutboundTransport(
    ApiController apiController,
    FileUploadManager fileUploadManager,
    PulsarIntegration pulsar) : IPairOutboundTransport
{
    public ValueTask<PulsarPreparationResult> PreparePulsarAsync(ApiConnectionSession session, PulsarData? data,
        IReadOnlyList<UserData> recipients, CancellationToken cancellationToken)
    {
        session.Lifetime.ThrowIfCancellationRequested();
        return pulsar.PrepareOutboundAsync(data, recipients, cancellationToken);
    }

    public async Task<PairModDeltaDto> PrepareModsAsync(ApiConnectionSession session, PairModDeltaDto data,
        List<UserData> recipients, CancellationToken cancellationToken)
    {
        session.Lifetime.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();
        var prepared = await fileUploadManager.UploadModFiles(data, recipients, cancellationToken).ConfigureAwait(false);
        session.Lifetime.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();
        return prepared;
    }

    public Task<bool> SendFullAsync(ApiConnectionSession session, CharacterData data, List<UserData> recipients,
        CancellationToken cancellationToken)
    {
        return apiController.TryPushSelectedCharacterData(session, data, recipients, cancellationToken);
    }

    public Task<bool> SendVisualBatchAsync(ApiConnectionSession session, PairOutboundDto<PairVisualDeltaDto> payload,
        CancellationToken cancellationToken)
    {
        return apiController.TryPushSelectedVisualBatch(session, payload, cancellationToken);
    }

    public Task<bool> SendModsAsync(ApiConnectionSession session, UserModDataMessageDto payload,
        CancellationToken cancellationToken)
    {
        return apiController.TryPushSelectedMods(session, payload, cancellationToken);
    }
}
