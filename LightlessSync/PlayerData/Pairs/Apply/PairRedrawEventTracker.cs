using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

internal readonly record struct PairRedrawEventBaseline(nint Address, int ObjectIndex, long Sequence)
{
    public bool IsValid
        => Address != nint.Zero && ObjectIndex >= 0;
}

internal enum PairRedrawEventObservationStatus
{
    InvalidBaseline,
    ActorChanged,
    NoRecordedEvent,
    NoEventAfterBaseline,
    ExactEventAfterBaseline,
    ObjectIndexEventAfterBaseline,
}

internal readonly record struct PairRedrawEventObservation(
    PairRedrawEventObservationStatus Status,
    PairRedrawEventBaseline Baseline,
    nint CurrentAddress,
    int CurrentObjectIndex,
    long LatestSequence)
{
    public bool HasEventAfterBaseline
        => Status is PairRedrawEventObservationStatus.ExactEventAfterBaseline
            or PairRedrawEventObservationStatus.ObjectIndexEventAfterBaseline;
}

/// <summary> tracks confirmed Penumbra redraw events for pair redraw decisions </summary>
internal sealed class PairRedrawEventTracker : DisposableMediatorSubscriberBase
{
    private readonly Lock _lock = new();
    private readonly Dictionary<RedrawActorKey, long> _latestRedrawByActor = [];
    private readonly Dictionary<int, long> _latestRedrawByObjectIndex = [];
    private long _sequence;

    public PairRedrawEventTracker(ILogger<PairRedrawEventTracker> logger, LightlessMediator mediator) : base(logger, mediator)
    {
        Mediator.Subscribe<PenumbraRedrawMessage>(this, RecordRedraw);
        Mediator.Subscribe<PenumbraDisposedMessage>(this, _ => Clear());
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => Clear());
    }

    public PairRedrawEventBaseline CaptureBaseline(GameObjectHandler handler)
    {
        var address = handler.Address;
        var objectIndex = handler.ObjectIndex;
        return CaptureBaseline(address, objectIndex);
    }

    internal PairRedrawEventBaseline CaptureBaseline(nint address, int objectIndex)
    {
        if (address == nint.Zero)
        {
            return default;
        }

        var key = new RedrawActorKey(address, objectIndex);
        lock (_lock)
        {
            _latestRedrawByActor.TryGetValue(key, out var sequence);
            if (_latestRedrawByObjectIndex.TryGetValue(objectIndex, out var objectIndexSequence))
            {
                sequence = Math.Max(sequence, objectIndexSequence);
            }

            return new PairRedrawEventBaseline(address, objectIndex, sequence);
        }
    }

    public PairRedrawEventObservation ObserveRedrawAfter(PairRedrawEventBaseline baseline, GameObjectHandler handler)
    {
        var currentAddress = handler.Address;
        var currentObjectIndex = handler.ObjectIndex;
        return ObserveRedrawAfter(baseline, currentAddress, currentObjectIndex);
    }

    internal PairRedrawEventObservation ObserveRedrawAfter(
        PairRedrawEventBaseline baseline,
        nint currentAddress,
        int currentObjectIndex)
    {
        if (!baseline.IsValid)
        {
            return new PairRedrawEventObservation(
                PairRedrawEventObservationStatus.InvalidBaseline,
                baseline,
                currentAddress,
                currentObjectIndex,
                0);
        }

        if (currentAddress != baseline.Address || currentObjectIndex != baseline.ObjectIndex)
        {
            return new PairRedrawEventObservation(
                PairRedrawEventObservationStatus.ActorChanged,
                baseline,
                currentAddress,
                currentObjectIndex,
                0);
        }

        lock (_lock)
        {
            return ObserveRedrawAfterUnsafe(baseline, currentAddress, currentObjectIndex);
        }
    }

    private PairRedrawEventObservation ObserveRedrawAfterUnsafe(
        PairRedrawEventBaseline baseline,
        nint currentAddress,
        int currentObjectIndex)
    {
        var key = new RedrawActorKey(baseline.Address, baseline.ObjectIndex);
        var hasExactEvent = _latestRedrawByActor.TryGetValue(key, out var exactSequence);
        var hasIndexEvent = _latestRedrawByObjectIndex.TryGetValue(baseline.ObjectIndex, out var objectIndexSequence);
        if (!hasExactEvent && !hasIndexEvent)
        {
            return new PairRedrawEventObservation(
                PairRedrawEventObservationStatus.NoRecordedEvent,
                baseline,
                currentAddress,
                currentObjectIndex,
                0);
        }

        if (hasExactEvent && exactSequence > baseline.Sequence)
        {
            return new PairRedrawEventObservation(
                PairRedrawEventObservationStatus.ExactEventAfterBaseline,
                baseline,
                currentAddress,
                currentObjectIndex,
                exactSequence);
        }

        if (hasIndexEvent && objectIndexSequence > baseline.Sequence)
        {
            return new PairRedrawEventObservation(
                PairRedrawEventObservationStatus.ObjectIndexEventAfterBaseline,
                baseline,
                currentAddress,
                currentObjectIndex,
                objectIndexSequence);
        }

        var latestSequence = Math.Max(
            hasExactEvent ? exactSequence : 0,
            hasIndexEvent ? objectIndexSequence : 0);
        return new PairRedrawEventObservation(
            PairRedrawEventObservationStatus.NoEventAfterBaseline,
            baseline,
            currentAddress,
            currentObjectIndex,
            latestSequence);
    }

    internal void RecordRedraw(PenumbraRedrawMessage message)
    {
        var address = (nint)message.Address;
        if (address == nint.Zero || message.ObjTblIdx < 0)
        {
            return;
        }

        var key = new RedrawActorKey(address, message.ObjTblIdx);
        lock (_lock)
        {
            var sequence = ++_sequence;
            _latestRedrawByActor[key] = sequence;
            _latestRedrawByObjectIndex[message.ObjTblIdx] = sequence;
        }

        Logger.LogTrace(
            "Recorded Penumbra redraw event address={Address:X}, objectIndex={ObjectIndex}, requested={WasRequested}",
            address,
            message.ObjTblIdx,
            message.WasRequested);
    }

    private void Clear()
    {
        lock (_lock)
        {
            _latestRedrawByActor.Clear();
            _latestRedrawByObjectIndex.Clear();
            _sequence = 0;
        }
    }

    private readonly record struct RedrawActorKey(nint Address, int ObjectIndex);
}
