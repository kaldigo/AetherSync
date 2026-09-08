using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Immutable;
using System.Reflection;

namespace LightlessSync.Tests
{
    public sealed class PairOwnedObjectHandlerScenarioTests
    {
        private const ObjectKind Kind = ObjectKind.MinionOrMount;
        private const uint OwnerEntityId = 0x12345678;

        [Fact]
        public async Task Desired_data_after_an_empty_slot_lookup_requests_another_lookup()
        {
            var attempts = 0;
            using var penumbraSession = new PairPenumbraSession();
            using var handler = CreateHandler(penumbraSession, (_, _) =>
            {
                attempts++;
                return TerminalMiss();
            }, OwnedObjectScenarioFields.Bindings, OwnedObjectScenarioFields.TypeMask);
            handler.UpdateParentState(ObservableParent());

            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, attempts);

            handler.ApplyDesiredPatch(DesiredGlamourer("latest-minion-state"));
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(2, attempts);
            var pending = CapturePendingWork(handler);
            Assert.Equal(PairChangeType.Glamourer, pending.SelectedTypes);
            Assert.True(pending.Desired.TryGetString(PairChangeType.Glamourer, Kind, out var desired));
            Assert.Equal("latest-minion-state", desired);
        }

        [Fact]
        public async Task Redraw_while_the_slot_is_empty_checks_once_and_does_not_redraw_a_later_summon()
        {
            var attempts = 0;
            using var penumbraSession = new PairPenumbraSession();
            using var handler = CreateHandler(penumbraSession, (_, _) =>
            {
                attempts++;
                return TerminalMiss();
            }, [], PairChangeType.None);
            handler.UpdateParentState(ObservableParent());
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, attempts);

            await handler.RedrawIfRenderedAsync(Guid.NewGuid(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(2, attempts);
            Assert.False(CapturePendingWork(handler).HardRedrawRequested);

            handler.UpdateParentState(ObservableParent() with { CanApplyNow = false });
            handler.HandleSlotChanged(new OwnedObjectSlotChangedMessage(Kind, nint.Zero, (nint)0x5678, 0, 23, 0,
                OwnerEntityId, null, "owned-object-under-test", null, new ActorLifetimeHandle()));
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(handler.MatchesRenderedAddress((nint)0x5678));
            Assert.False(CapturePendingWork(handler).HardRedrawRequested);
        }

        [Fact]
        public async Task Empty_slot_lookup_without_pending_work_does_not_retry()
        {
            var attempts = 0;
            using var penumbraSession = new PairPenumbraSession();
            using var handler = CreateHandler(penumbraSession, (_, _) =>
            {
                attempts++;
                return TerminalMiss();
            }, [], PairChangeType.None);
            handler.UpdateParentState(ObservableParent());

            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, attempts);
            Assert.False(CapturePendingWork(handler).HasWork);
        }

        [Fact]
        public async Task Blacklisted_pair_data_is_not_published_to_the_owned_object_handler()
        {
            var attempts = 0;
            using var penumbraSession = new PairPenumbraSession();
            var handler = CreateHandler(penumbraSession, (_, _) =>
            {
                attempts++;
                return TerminalMiss();
            }, OwnedObjectScenarioFields.Bindings, OwnedObjectScenarioFields.TypeMask);
            using var coordinator = new PairOwnedObjectSyncCoordinator(
                new Dictionary<ObjectKind, PairOwnedObjectHandler> { [Kind] = handler }, static () => true);
            coordinator.UpdateParentState(ObservableParent());
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var attemptsBeforeDesired = attempts;

            var patch = DesiredGlamourer("must-not-be-published");
            var desired = new PairEffectiveDesiredState(
                new CharacterSyncAlgebra(OwnedObjectScenarioFields.Bindings).ApplyPatch(CharacterSyncAlgebra.Empty, patch)
                    .Snapshot, patch, PairChangeType.None);
            coordinator.ApplyDesired(desired);
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(attemptsBeforeDesired, attempts);
            Assert.False(CapturePendingWork(handler).HasWork);
        }

        private static PairOwnedObjectHandler CreateHandler(PairPenumbraSession penumbraSession,
            Func<nint, CancellationToken, ValueTask<(bool Retry, ActorObjectService.ActorDescriptor? Descriptor)>>
                resolveBinding, ImmutableArray<CharacterFieldDefinition> bindings, PairChangeType typeMask)
        {
            var engine = new CharacterSyncAlgebra(bindings);
            Assert.Equal(typeMask, engine.OwnedObjectTypeMask);
            return new PairOwnedObjectHandler(NullLogger<PairOwnedObjectHandler>.Instance,
                new LightlessMediator(NullLogger<LightlessMediator>.Instance, null!, null!), Kind, engine,
                "owned-object-under-test", null!, null!, null!, new PairCleanupQuiescenceGate(),
                new PairHandlerRealizationLease(Guid.NewGuid()), penumbraSession, null!,
                new PairIntegrationCleanupRunner(null, []), CancellationToken.None, resolveBinding);
        }

        private static PairOwnedObjectParentState ObservableParent()
        {
            // No object is ever found, so these tests can enable apply without
            // reaching game or plugin IPC.
            return new PairOwnedObjectParentState(true, (nint)0x1234, OwnerEntityId, true);
        }

        private static CharacterSyncPatch DesiredGlamourer(string value)
        {
            return new CharacterSyncPatch([
                new KeyValuePair<CharacterFieldKey, CharacterFieldValue>(
                    new CharacterFieldKey(PairChangeType.Glamourer, Kind), CharacterFieldValue.From(value))
            ]);
        }

        private static ValueTask<(bool Retry, ActorObjectService.ActorDescriptor? Descriptor)> TerminalMiss()
        {
            return ValueTask.FromResult((Retry: false, Descriptor: (ActorObjectService.ActorDescriptor?)null));
        }

        private static PairOwnedObjectReconcileWork CapturePendingWork(PairOwnedObjectHandler handler)
        {
            var field = typeof(PairOwnedObjectHandler).GetField("_reconcileState",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            return Assert.IsType<PairOwnedObjectReconcileState>(field.GetValue(handler)).Capture();
        }
    }
}