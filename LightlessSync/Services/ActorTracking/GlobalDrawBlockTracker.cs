namespace LightlessSync.Services.ActorTracking;

internal sealed class GlobalDrawBlockTracker(int defaultScanIntervalMs)
{
    private readonly Lock _waitLock = new();
    private readonly SortedDictionary<int, int> _scanIntervals = new();
    private bool _active;
    private long _nextScanTick;
    private int _waitCount;

    public bool IsActive
        => Volatile.Read(ref _active);

    public IDisposable BeginWait(int pollIntervalMs)
    {
        var scanIntervalMs = Math.Max(1, pollIntervalMs);
        lock (_waitLock)
        {
            _waitCount++;
            _scanIntervals.TryGetValue(scanIntervalMs, out var count);
            _scanIntervals[scanIntervalMs] = count + 1;
            _nextScanTick = 0;
        }

        return new WaitScope(this, scanIntervalMs);
    }

    public bool TryConsumeScan(out bool hasWaiters)
    {
        var now = Environment.TickCount64;
        lock (_waitLock)
        {
            hasWaiters = _waitCount > 0;
            if (!hasWaiters)
                return false;

            if (_nextScanTick > now)
                return false;

            var scanIntervalMs = _scanIntervals.Count > 0
                ? _scanIntervals.First().Key
                : defaultScanIntervalMs;
            _nextScanTick = now + scanIntervalMs;
            return true;
        }
    }

    public void SetActive(bool active)
        => Volatile.Write(ref _active, active);

    public void ClearActiveState()
        => SetActive(false);

    public void Clear()
    {
        ClearActiveState();
        lock (_waitLock)
        {
            _waitCount = 0;
            _scanIntervals.Clear();
            _nextScanTick = 0;
        }
    }

    private void EndWait(int pollIntervalMs)
    {
        lock (_waitLock)
        {
            if (_waitCount > 0)
                _waitCount--;

            if (_scanIntervals.TryGetValue(pollIntervalMs, out var count))
            {
                if (count <= 1)
                    _scanIntervals.Remove(pollIntervalMs);
                else
                    _scanIntervals[pollIntervalMs] = count - 1;
            }

            if (_waitCount != 0)
                return;

            _scanIntervals.Clear();
            _nextScanTick = 0;
        }
    }

    private readonly struct WaitScope(GlobalDrawBlockTracker owner, int pollIntervalMs) : IDisposable
    {
        public void Dispose()
            => owner.EndWait(pollIntervalMs);
    }
}
