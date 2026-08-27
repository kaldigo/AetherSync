using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.UI.Services;

public sealed class PairUiService : DisposableMediatorSubscriberBase
{
    private readonly PairManager _pairManager;
    private readonly Lock _snapshotLock = new();
    private PairCollectionView _snapshot = PairCollectionView.Empty;
    private int _snapshotVersion;
    private int _builtSnapshotVersion = -1;
    private int _pairStateVersion;

    public PairUiService(ILogger<PairUiService> logger, PairManager pairManager, LightlessMediator mediator)
        : base(logger, mediator)
    {
        _pairManager = pairManager;
        Mediator.Subscribe<RefreshUiMessage>(this, _ => InvalidateSnapshot(pairStateChanged: true));
        Mediator.Subscribe<PairDataChangedMessage>(this, _ => InvalidateSnapshot(pairStateChanged: true));
        Mediator.Subscribe<PairPerformanceMetricsChangedMessage>(this, _ => InvalidateSnapshot());
    }

    internal int PairStateVersion => Volatile.Read(ref _pairStateVersion);

    public PairCollectionView GetSnapshot()
    {
        var snapshotVersion = Volatile.Read(ref _snapshotVersion);
        if (_builtSnapshotVersion == snapshotVersion)
        {
            return _snapshot;
        }

        using var refreshProfile = LightlessProfiler.Measure(ProfileZone.PairUiSnapshotRefresh);
        lock (_snapshotLock)
        {
            snapshotVersion = Volatile.Read(ref _snapshotVersion);
            if (_builtSnapshotVersion == snapshotVersion)
            {
                return _snapshot;
            }

            using var buildProfile = LightlessProfiler.Measure(ProfileZone.PairUiSnapshotBuild);
            _snapshot = _pairManager.GetCollectionView();
            _builtSnapshotVersion = snapshotVersion;
            return _snapshot;
        }
    }

    public Pair? GetLastAddedPair()
        => _pairManager.GetLastAddedUser();

    public void ClearLastAddedPair()
        => _pairManager.ClearLastAddedUser();

    private void InvalidateSnapshot(bool pairStateChanged = false)
    {
        Interlocked.Increment(ref _snapshotVersion);
        if (pairStateChanged)
        {
            Interlocked.Increment(ref _pairStateVersion);
        }
    }
}
