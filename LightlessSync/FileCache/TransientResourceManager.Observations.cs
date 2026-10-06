using LightlessSync.API.Data.Enum;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;

namespace LightlessSync.FileCache;

public sealed partial class TransientResourceManager
{
    internal sealed class ResourceObservationSource(ObjectKind objectKind, ActorObjectService.ActorDescriptor actor)
    {
        private readonly record struct PendingResourceObservation(
            long Ticket, long Sequence, string FilePath, bool IsTransientManaged);

        private readonly Lock _observationLock = new();
        private Dictionary<string, PendingResourceObservation>? _pendingObservations;
        private long _captureSequence;
        private int _isCurrent = 1;

        public ObjectKind ObjectKind { get; } = objectKind;
        public ActorObjectService.ActorDescriptor Actor { get; } = actor;
        public bool IsCurrent => Volatile.Read(ref _isCurrent) != 0;
        public long CaptureSequence => Volatile.Read(ref _captureSequence);

        public ResourceObservationStamp BeginCapture()
        {
            lock (_observationLock)
            {
                if (!IsCurrent)
                {
                    throw new InvalidOperationException("The resource owner changed before capture began");
                }

                _pendingObservations?.Clear();
                var sequence = ResourceObservationStamp.AdvanceSequence();
                Volatile.Write(ref _captureSequence, sequence);
                return new ResourceObservationStamp(this, sequence);
            }
        }

        public bool Matches(ObjectKind kind, ActorObjectService.ActorDescriptor descriptor)
            => IsCurrent && ObjectKind == kind && ReferenceEquals(Actor.Lifetime, descriptor.Lifetime)
             && Actor.Address == descriptor.Address && Actor.MinionOrMountIdentity == descriptor.MinionOrMountIdentity;

        public void Retire()
        {
            lock (_observationLock)
            {
                Volatile.Write(ref _isCurrent, 0);
                _pendingObservations = null;
            }
        }

        public void PublishObservation(LightlessMediator mediator, in TrackedModResourceObservation observation)
        {
            lock (_observationLock)
            {
                if (!IsCurrent)
                {
                    return;
                }

                var observations = _pendingObservations ??= new(StringComparer.OrdinalIgnoreCase);
                if (observations.TryGetValue(observation.GamePath, out var pending))
                {
                    if (observation.Stamp.Sequence > pending.Sequence)
                    {
                        observations[observation.GamePath] = new PendingResourceObservation(pending.Ticket,
                            observation.Stamp.Sequence, observation.FilePath, observation.IsTransientManaged);
                    }
                    return;
                }

                var ticket = observation.Stamp.Sequence;
                observations.Add(observation.GamePath,
                    new PendingResourceObservation(ticket, ticket, observation.FilePath, observation.IsTransientManaged));

                mediator.Queue(new TrackedModResourceObservedMessage(this, observation.GamePath, ticket), executionGuard: null);
            }
        }

        public bool TryTakeObservation(TrackedModResourceObservedMessage message, out TrackedModResourceObservation observation)
        {
            lock (_observationLock)
            {
                if (_pendingObservations is { } observations && observations.TryGetValue(message.GamePath, out var pending)
                    && pending.Ticket == message.Ticket)
                {
                    observations.Remove(message.GamePath);
                    observation = new TrackedModResourceObservation(new ResourceObservationStamp(this, pending.Sequence),
                        message.GamePath, pending.FilePath, pending.IsTransientManaged);
                    return true;
                }

                observation = default;
                return false;
            }
        }
    }

    internal readonly record struct ResourceObservationStamp(ResourceObservationSource Source, long Sequence)
    {
        private static long _sequence;

        public static long AdvanceSequence() => Interlocked.Increment(ref _sequence);
        public static ResourceObservationStamp Observe(ResourceObservationSource source)
            => new(source, AdvanceSequence());
        public static ResourceObservationStamp Capture(ResourceObservationSource source)
            => source.BeginCapture();
    }
}