using System.Diagnostics;

namespace LightlessSync.Services.Diagnostics;

internal readonly record struct ConcurrencyLimiterSnapshot(
    DateTime MetricsSinceUtc,
    int Limit,
    int Active,
    int Waiting,
    int PeakActive,
    int PeakWaiting,
    long AcquisitionCount,
    long ContendedAcquisitionCount,
    double TotalWaitMs,
    double MaxWaitMs);

internal sealed class ConcurrencyMetrics
{
    private int _active;
    private int _waiting;
    private int _peakActive;
    private int _peakWaiting;
    private long _acquisitions;
    private long _contendedAcquisitions;
    private long _totalWaitTicks;
    private long _maxWaitTicks;
    private long _sinceUtcTicks = DateTime.UtcNow.Ticks;

    public void EnterQueue()
    {
        Interlocked.Increment(ref _contendedAcquisitions);
        SetMax(ref _peakWaiting, Interlocked.Increment(ref _waiting));
    }

    public void LeaveQueue() => Interlocked.Decrement(ref _waiting);

    public void Acquired(long waitStarted)
    {
        var waitTicks = Stopwatch.GetTimestamp() - waitStarted;
        Interlocked.Increment(ref _acquisitions);
        Interlocked.Add(ref _totalWaitTicks, waitTicks);
        SetMax(ref _maxWaitTicks, waitTicks);
        SetMax(ref _peakActive, Interlocked.Increment(ref _active));
    }

    public void Released() => Interlocked.Decrement(ref _active);

    public ConcurrencyLimiterSnapshot Snapshot(int limit)
        => new(
            new DateTime(Interlocked.Read(ref _sinceUtcTicks), DateTimeKind.Utc),
            limit,
            Volatile.Read(ref _active),
            Volatile.Read(ref _waiting),
            Volatile.Read(ref _peakActive),
            Volatile.Read(ref _peakWaiting),
            Interlocked.Read(ref _acquisitions),
            Interlocked.Read(ref _contendedAcquisitions),
            ToMilliseconds(Interlocked.Read(ref _totalWaitTicks)),
            ToMilliseconds(Interlocked.Read(ref _maxWaitTicks)));

    public void Reset()
    {
        Interlocked.Exchange(ref _acquisitions, 0);
        Interlocked.Exchange(ref _contendedAcquisitions, 0);
        Interlocked.Exchange(ref _totalWaitTicks, 0);
        Interlocked.Exchange(ref _maxWaitTicks, 0);
        Interlocked.Exchange(ref _peakActive, Math.Max(0, Volatile.Read(ref _active)));
        Interlocked.Exchange(ref _peakWaiting, Math.Max(0, Volatile.Read(ref _waiting)));
        Interlocked.Exchange(ref _sinceUtcTicks, DateTime.UtcNow.Ticks);
    }

    private static void SetMax(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var previous = Interlocked.CompareExchange(ref target, value, current);
            if (previous == current)
                return;
            current = previous;
        }
    }

    private static void SetMax(ref long target, long value)
    {
        var current = Interlocked.Read(ref target);
        while (value > current)
        {
            var previous = Interlocked.CompareExchange(ref target, value, current);
            if (previous == current)
                return;
            current = previous;
        }
    }

    private static double ToMilliseconds(long ticks)
        => ticks * 1000.0 / Stopwatch.Frequency;
}
