using Dalamud.Plugin.Services;
using LightlessSync.API.Dto.User;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.LightFinder;

public sealed class LightFinderScannerService : DisposableMediatorSubscriberBase
{
    private const long ScanIntervalMs = 500;

    private readonly ActorObjectService            _actorTracker;
    private readonly IFramework                    _framework;
    private readonly DalamudUtilService            _dalamudUtil;
    private readonly LightFinderService            _broadcastService;
    private readonly LightFinderPlateHandler       _plateHandler;
    private readonly LightFinderNativePlateHandler _nativePlateHandler;
    private readonly LightFinderDiscoveryState     _discovery;

    private LightFinderDiscoverySnapshot _published = LightFinderDiscoverySnapshot.Empty;
    private long _nextScan;
    private volatile bool _disposed;

    public IReadOnlyDictionary<string, LightFinderBroadcastEntry> BroadcastCache => _discovery.Snapshot.Entries;

    public LightFinderScannerService(ILogger<LightFinderScannerService> logger,
        IFramework framework,
        LightFinderService broadcastService,
        LightlessMediator mediator,
        LightFinderPlateHandler lightFinderPlateHandler,
        LightFinderNativePlateHandler lightFinderNativePlateHandler,
        ActorObjectService actorTracker,
        DalamudUtilService dalamudUtil) : base(logger, mediator)
    {
        _actorTracker       = actorTracker;
        _framework          = framework;
        _dalamudUtil        = dalamudUtil;
        _broadcastService   = broadcastService;
        _plateHandler       = lightFinderPlateHandler;
        _nativePlateHandler = lightFinderNativePlateHandler;
        _discovery          = new(broadcastService.AreUsersBroadcastingAsync,
            ex => logger.LogWarning(ex, "Could not update Lightfinder discovery"));

        Mediator.Subscribe<BroadcastStatusChangedMessage>(this, message =>
        {
            if (!message.Enabled)
                _discovery.Reset();
            Interlocked.Exchange(ref _nextScan, 0);
        });
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => _discovery.Suspend());
        Mediator.Subscribe<ZoneSwitchEndMessage>(this, _ =>
        {
            _discovery.Resume();
            Interlocked.Exchange(ref _nextScan, 0);
        });
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => _discovery.Reset(resume: true));
        Mediator.Subscribe<DisconnectedMessage>(this, _ => _discovery.Reset());
        _framework.Update += OnFrameworkUpdate;
    }

    private void OnFrameworkUpdate(IFramework framework) => Update();

    public void Update()
    {
        if (_disposed || !_framework.IsInFrameworkUpdateThread)
            return;

        var now = Environment.TickCount64;
        if (_broadcastService.IsBroadcasting && !_discovery.IsSuspended && now >= Volatile.Read(ref _nextScan))
        {
            Interlocked.Exchange(ref _nextScan, now + ScanIntervalMs);
            var generation = _discovery.Generation;
            string? localCid = _dalamudUtil.TryGetLocalHashedCid(out var cid) ? cid : null;
            _ = _discovery.UpdateAsync(generation, _actorTracker.VisiblePlayersByHash.Keys, localCid, _broadcastService.State.Current);
        }

        PublishChanges();
    }

    private void PublishChanges()
    {
        var snapshot = _discovery.Snapshot;
        if (ReferenceEquals(snapshot, _published))
            return;

        var cids = snapshot.Active(DateTime.UtcNow, excludeLocal: false).Select(entry => entry.Key).ToArray();
        _plateHandler.UpdateBroadcastingCids(cids);
        _nativePlateHandler.UpdateBroadcastingCids(cids);
        Mediator.Publish(new LightfinderBroadcastCacheChangedMessage());
        if (!snapshot.HasSameSyncshells(_published))
            Mediator.Publish(new SyncshellBroadcastsUpdatedMessage());
        _published = snapshot;
    }

    public List<BroadcastStatusInfoDto> GetActiveSyncshellBroadcasts(bool excludeLocal = false)
    {
        var now = DateTime.UtcNow;
        var result = new List<BroadcastStatusInfoDto>();
        foreach (var (cid, entry) in _discovery.Snapshot.Active(now, excludeLocal))
        {
            if (!string.IsNullOrEmpty(entry.GID))
                result.Add(new BroadcastStatusInfoDto
                {
                    HashedCID = cid,
                    IsBroadcasting = true,
                    TTL = entry.ExpiryTime - now,
                    GID = entry.GID,
                });
        }

        return result;
    }

    public int CountActiveSyncshellBroadcastGroups(HashSet<string> groupBuffer, bool excludeLocal = false)
        => _discovery.Snapshot.CountSyncshellGroups(groupBuffer, DateTime.UtcNow, excludeLocal);

    public bool TryGetLocalHashedCid(out string hashedCid)
    {
        hashedCid = _discovery.Snapshot.LocalCid ?? string.Empty;
        return hashedCid.Length > 0;
    }

    public List<KeyValuePair<string, LightFinderBroadcastEntry>> GetActiveBroadcasts(bool excludeLocal = false)
        => _discovery.Snapshot.Active(DateTime.UtcNow, excludeLocal).ToList();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _framework.Update -= OnFrameworkUpdate;
            _discovery.Dispose();
        }

        base.Dispose(disposing);
    }
}
