using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.Dto.Intoner.Snapshot;
using LightlessSync.UI.Components;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using System.Runtime.CompilerServices;

namespace LightlessSync.Services.Intoner
{
    public sealed record IntonerLayoutUiState(
        IntonerLayoutSummaryDto? Summary,
        bool ReceiveIntent,
        bool IsDegraded,
        bool IsIntonerAvailable,
        bool? AffectsCurrentLocation,
        string LocationStatus,
        string StatusMessage,
        string? ServerUnavailableReason,
        string TerritorySummary = "")
    {
        internal IReadOnlyList<IntonerLocationView> Locations { get; init; } = [];
    }

    public sealed class IntonerLayoutUiService
    {
        private readonly ILogger<IntonerLayoutUiService> _logger;
        private readonly IntonerLayoutCoordinator _coordinator;
        private readonly IntonerLayoutSnapshotClient _snapshotClient;
        private readonly ApiController _apiController;
        private readonly DalamudUtilService _dalamudUtil;
        private readonly ConditionalWeakTable<IReadOnlyList<IntonerLayoutLocationDto>, IntonerLocationView[]> _locations = new();

        internal IntonerLayoutUiService(ILogger<IntonerLayoutUiService> logger, IntonerLayoutCoordinator coordinator,
            IntonerLayoutSnapshotClient snapshotClient, ApiController apiController, DalamudUtilService dalamudUtil)
        {
            _logger = logger;
            _coordinator = coordinator;
            _snapshotClient = snapshotClient;
            _apiController = apiController;
            _dalamudUtil = dalamudUtil;
        }

        internal IntonerLayoutUiState? GetPair(string uid)
        {
            return Get(new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Pair, uid));
        }

        internal IReadOnlyList<IntonerLocationView> GetLocations(IReadOnlyList<IntonerLayoutLocationDto>? locations)
        {
            if (locations is null)
                return [];
            return _locations.GetOrAdd(locations, static (source, data) => IntonerLayoutLocations.Format(source, data), _dalamudUtil);
        }

        internal string GetTerritorySummary(IntonerLayoutSummaryDto? summary)
            => IntonerLayoutUiText.FormatTerritories(summary, _dalamudUtil.TerritoryData.Value);

        internal IntonerLayoutUiState? GetSyncshell(string gid)
        {
            return Get(new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Syncshell, gid));
        }

        internal async Task<bool> SetReceiveIntentAsync(IntonerLayoutActivationKeyDto key, bool enabled)
        {
            try
            {
                var result = key.Kind switch
                {
                    IntonerLayoutActivationKind.Pair => await _apiController
                        .IntonerLayoutSetPairOptIn(new IntonerLayoutPairOptInDto(key.Id, enabled))
                        .ConfigureAwait(false),
                    IntonerLayoutActivationKind.Syncshell => await _apiController
                        .IntonerLayoutSetSyncshellSubscription(new IntonerLayoutSyncshellSubscriptionDto(key.Id, enabled))
                        .ConfigureAwait(false),
                    _ => throw new ArgumentOutOfRangeException(nameof(key)),
                };
                return result.Status == IntonerLayoutIntentMutationStatus.Success;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to set shared Intoner layout intent for {Kind} {Id}", key.Kind, key.Id);
                return false;
            }
        }

        private IntonerLayoutUiState? Get(IntonerLayoutActivationKeyDto key)
        {
            var snapshot = _coordinator.Current;
            if (!snapshot.Activations.TryGetValue(key, out var activation))
            {
                return null;
            }

            var availability = snapshot.Availability;
            return new IntonerLayoutUiState(activation.Summary, activation.ReceiveIntent,
                activation.Phase is IntonerLayoutActivationPhase.Degraded or IntonerLayoutActivationPhase.Error,
                availability.IsAvailable, activation.AffectsCurrentLocation,
                IntonerLayoutUiText.FormatLocationStatus(activation.Runtime, activation.AffectsCurrentLocation),
                activation.Message, _snapshotClient.UnavailableReason,
                GetTerritorySummary(activation.Summary))
            {
                Locations = GetLocations(activation.Summary?.PreviewLocations),
            };
        }
    }
}