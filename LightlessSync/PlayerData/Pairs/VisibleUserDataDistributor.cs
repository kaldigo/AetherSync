using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

public sealed class VisibleUserDataDistributor : DisposableMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly IPairOutboundUpdateIngestor _outboundUpdateIngestor;
    private readonly IPairOutboundDistributionCoordinator _outboundDistributionCoordinator;

    internal VisibleUserDataDistributor(
        ILogger<VisibleUserDataDistributor> logger,
        ApiController apiController,
        DalamudUtilService dalamudUtil,
        IPairOutboundUpdateIngestor outboundUpdateIngestor,
        IPairOutboundDistributionCoordinator outboundDistributionCoordinator,
        LightlessMediator mediator) : base(logger, mediator)
    {
        _apiController = apiController;
        _dalamudUtil = dalamudUtil;
        _outboundUpdateIngestor = outboundUpdateIngestor;
        _outboundDistributionCoordinator = outboundDistributionCoordinator;

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => FrameworkOnUpdate());
        Mediator.Subscribe<CharacterDataCreatedMessage>(this, message =>
        {
            var newData = message.CharacterData;
            if (_outboundUpdateIngestor.TryUpdateCreatedCharacterData(newData))
            {
                Logger.LogTrace("Storing new data hash {hash}", newData.DataHash.Value);
                PushToAllVisibleUsers(forced: true);
            }
            else
            {
                Logger.LogTrace("Data hash {hash} equal to stored data", newData.DataHash.Value);
            }
        });

        Mediator.Subscribe<ConnectedMessage>(this, _ => PushToAllVisibleUsers());
        Mediator.Subscribe<DisconnectedMessage>(this, _ =>
        {
            _outboundUpdateIngestor.ResetVisibilitySnapshot();
            _outboundDistributionCoordinator.ClearPendingUsers();
        });
    }

    private void PushToAllVisibleUsers(bool forced = false)
    {
        if (!_apiController.IsConnected)
        {
            return;
        }

        _outboundDistributionCoordinator.QueueUsers(_outboundUpdateIngestor.CaptureAllVisibleUsers());

        if (_outboundDistributionCoordinator.PendingUserCount > 0)
        {
            Logger.LogDebug("Pushing data {hash} for {count} visible players",
                _outboundUpdateIngestor.LastCreatedData?.DataHash.Value ?? "UNKNOWN",
                _outboundDistributionCoordinator.PendingUserCount);
            _outboundDistributionCoordinator.PushCharacterData(forced);
        }
    }

    private void FrameworkOnUpdate()
    {
        if (!_dalamudUtil.GetIsPlayerPresent() || !_apiController.IsConnected)
        {
            return;
        }

        var newVisibleUsers = _outboundUpdateIngestor.CaptureNewVisibleUsers();
        if (newVisibleUsers.Count == 0)
        {
            return;
        }

        Logger.LogDebug("Scheduling character data push of {data} to {users}",
            _outboundUpdateIngestor.LastCreatedData?.DataHash.Value ?? string.Empty,
            string.Join(", ", newVisibleUsers.Select(k => k.AliasOrUID)));

        _outboundDistributionCoordinator.QueueUsers(newVisibleUsers);
        _outboundDistributionCoordinator.PushCharacterData();
    }
}
