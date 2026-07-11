using LightlessSync.PlayerData.Pairs;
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

    public PairUiService(ILogger<PairUiService> logger, PairManager pairManager, LightlessMediator mediator)
        : base(logger, mediator)
    {
        _pairManager = pairManager;
        Mediator.Subscribe<RefreshUiMessage>(this, _ => InvalidateSnapshot());
        Mediator.Subscribe<PairDataChangedMessage>(this, _ => InvalidateSnapshot());
        Mediator.Subscribe<PairPerformanceMetricsChangedMessage>(this, _ => InvalidateSnapshot());
    }

    public PairCollectionView GetSnapshot()
    {
        var snapshotVersion = Volatile.Read(ref _snapshotVersion);
        if (_builtSnapshotVersion == snapshotVersion)
        {
            return _snapshot;
        }

        lock (_snapshotLock)
        {
            snapshotVersion = Volatile.Read(ref _snapshotVersion);
            if (_builtSnapshotVersion == snapshotVersion)
            {
                return _snapshot;
            }

            _snapshot = BuildSnapshot();
            _builtSnapshotVersion = snapshotVersion;
            return _snapshot;
        }
    }

    public Pair? GetLastAddedPair()
        => _pairManager.GetLastAddedUser();

    public void ClearLastAddedPair()
        => _pairManager.ClearLastAddedUser();

    private void InvalidateSnapshot()
        => Interlocked.Increment(ref _snapshotVersion);

    private PairCollectionView BuildSnapshot()
        => _pairManager.GetCollectionView();
}
