using LightlessSync.API.Data;
using LightlessSync.API.Dto.User;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
namespace LightlessSync.PlayerData.Pairs;

/// <summary> distributes outbound updates to visible users and handles full resend requests </summary>
internal sealed class VisibleUserDataDistributor : DisposableMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly ActorObjectService _actorObjectService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly PairManager _pairManager;
    private readonly PairOutboundUpdateService _pushPump;
    private readonly Lock _visibleUsersLock = new();
    private readonly HashSet<string> _previouslyVisibleUids = new(StringComparer.Ordinal);
    private List<UserData> _visibleUsers = [];
    private int _visibleUsersGeneration = -1;
    private bool _visibleUsersDirty = true;

    public VisibleUserDataDistributor(
        ILogger<VisibleUserDataDistributor> logger,
        ApiController apiController,
        ActorObjectService actorObjectService,
        DalamudUtilService dalamudUtil,
        PairManager pairManager,
        PairOutboundUpdateService pushPump,
        LightlessMediator mediator) : base(logger, mediator)
    {
        _apiController = apiController;
        _actorObjectService = actorObjectService;
        _dalamudUtil = dalamudUtil;
        _pairManager = pairManager;
        _pushPump = pushPump;

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => HandleDelayedFrameworkUpdate());
        Mediator.Subscribe<PairOutboundLiveStateDeltaMessage>(this, _pushPump.HandlePairOutboundLiveStateDelta);
        Mediator.Subscribe<PairOutboundLiveStateReseedMessage>(this, _pushPump.HandlePairOutboundLiveStateReseed);
        Mediator.Subscribe<PairOutboundRetryRequestedMessage>(this, message => _pushPump.ScheduleQueuedRecipientRetry(message.Delay));
        Mediator.Subscribe<PairOutboundStateSeedRequestedMessage>(
            this,
            message => _pushPump.RequestOutboundStateSeedForQueuedRecipients(message.Delay, message.Reason, message.ForceRefresh));

        Mediator.Subscribe<ConnectedMessage>(this, _ => HandleConnected());
        Mediator.Subscribe<DisconnectedMessage>(this, _ => HandleDisconnected());
        Mediator.Subscribe<PairDataChangedMessage>(this, _ => InvalidateVisibleUsersSnapshot());
        Mediator.Subscribe<VisibilityChange>(this, _ => InvalidateVisibleUsersSnapshot());
        Mediator.Subscribe<PairOnlineMessage>(this, HandlePairOnline);
        Mediator.Subscribe<PairOutboundFullResendRequestedMessage>(this, HandlePairOutboundFullResendRequested);
    }

    private void HandleConnected()
    {
        ResetVisibleUsersSnapshot();
        _pushPump.HandleConnected(CaptureVisibleUsersSnapshot());
    }

    private void HandleDelayedFrameworkUpdate()
    {
        var playerPresent = _dalamudUtil.GetIsPlayerPresent();
        var (visibleUsers, newVisibleUsers) = CaptureVisibleUsers(commitSnapshot: playerPresent);
        _pushPump.HandleFrameworkUpdate(visibleUsers, newVisibleUsers, playerPresent);
    }

    private void HandleDisconnected()
    {
        ResetVisibleUsersSnapshot();
        _pushPump.HandleDisconnected();
    }

    private void HandlePairOnline(PairOnlineMessage message)
    {
        InvalidateVisibleUsersSnapshot();
        RequestFullResendForPair(message.PairIdent, $"visible online pair {message.PairIdent.UserId}");
    }

    private void HandlePairOutboundFullResendRequested(PairOutboundFullResendRequestedMessage message)
        => RequestFullResendForPair(message.PairIdent, message.Reason);

    private void RequestFullResendForPair(PairUniqueIdentifier pairIdent, string reason)
    {
        if (!_apiController.IsConnected)
        {
            return;
        }

        var pair = _pairManager.GetPairByUID(pairIdent.UserId);
        if (pair is null || !_pairManager.IsVisibleOutboundSyncTarget(pair))
        {
            return;
        }

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug("Requesting full outbound resend to visible pair {uid} after {reason}", pairIdent.UserId, reason);
        }

        _pushPump.RequestFullResend([pair.UserData], reason);
    }

    private (List<UserData> VisibleUsers, List<UserData> NewVisibleUsers) CaptureVisibleUsers(bool commitSnapshot)
    {
        var visibleUsers = CaptureVisibleUsersSnapshot();
        lock (_visibleUsersLock)
        {
            var newVisibleUsers = new List<UserData>(visibleUsers.Count);
            foreach (var user in visibleUsers)
            {
                if (_previouslyVisibleUids.Contains(user.UID))
                {
                    continue;
                }

                newVisibleUsers.Add(user);
            }

            if (commitSnapshot)
            {
                _previouslyVisibleUids.Clear();
                foreach (var user in visibleUsers)
                {
                    _previouslyVisibleUids.Add(user.UID);
                }
            }

            return (visibleUsers, newVisibleUsers);
        }
    }

    private List<UserData> CaptureVisibleUsersSnapshot()
    {
        var visibilityGeneration = _actorObjectService.VisibilityGeneration;
        lock (_visibleUsersLock)
        {
            if (!_visibleUsersDirty && _visibleUsersGeneration == visibilityGeneration)
            {
                return _visibleUsers;
            }
        }

        var (visibleUsers, stableGeneration) = ReadStableVisibleUsersSnapshot();
        lock (_visibleUsersLock)
        {
            if (!_visibleUsersDirty && _visibleUsersGeneration == stableGeneration)
            {
                return _visibleUsers;
            }

            _visibleUsers = visibleUsers;
            _visibleUsersGeneration = stableGeneration;
            _visibleUsersDirty = false;
            return _visibleUsers;
        }
    }

    private (List<UserData> VisibleUsers, int VisibilityGeneration) ReadStableVisibleUsersSnapshot()
    {
        var visibleUsers = new List<UserData>();
        var generationAfter = _actorObjectService.VisibilityGeneration;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var generationBefore = _actorObjectService.VisibilityGeneration;
            visibleUsers = _pairManager.GetVisibleUsers();
            generationAfter = _actorObjectService.VisibilityGeneration;
            if (generationBefore == generationAfter)
            {
                return (visibleUsers, generationAfter);
            }
        }

        return (visibleUsers, generationAfter);
    }

    private void ResetVisibleUsersSnapshot()
    {
        lock (_visibleUsersLock)
        {
            _previouslyVisibleUids.Clear();
            _visibleUsers = [];
            _visibleUsersGeneration = -1;
            _visibleUsersDirty = true;
        }
    }

    private void InvalidateVisibleUsersSnapshot()
    {
        lock (_visibleUsersLock)
        {
            _visibleUsersDirty = true;
        }
    }
}
