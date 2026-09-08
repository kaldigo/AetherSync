using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging.Abstractions;
using DalamudObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;

namespace LightlessSync.Tests
{
    public sealed class PairOwnedObjectReconcileStateScenarioTests
    {
        private const ObjectKind Kind = ObjectKind.Pet;

        [Fact]
        public void Newer_same_field_value_remains_pending_when_older_success_completes()
        {
            var state = CreateState();
            state.ApplyDesiredPatch(Delta("glamour-a"));
            var older = state.Capture();

            state.ApplyDesiredPatch(Delta("glamour-b"));
            state.Complete(older, older.SelectedTypes, true);

            var pending = state.Capture();
            Assert.Equal(PairChangeType.Glamourer, pending.SelectedTypes);
            Assert.Equal("glamour-b", GetDesired(pending, PairChangeType.Glamourer));

            state.Complete(pending, pending.SelectedTypes, true);
            Assert.Equal(PairChangeType.None, state.Capture().SelectedTypes);
        }

        [Fact]
        public void Newer_updates_that_return_to_the_applied_value_can_settle_with_the_older_success()
        {
            var state = CreateState();
            state.ApplyDesiredPatch(Delta("glamour-a"));
            var applied = state.Capture();

            state.ApplyDesiredPatch(Delta("glamour-b"));
            state.ApplyDesiredPatch(Delta("glamour-a"));
            state.Complete(applied, applied.SelectedTypes, true);

            var settled = state.Capture();
            Assert.Equal(PairChangeType.None, settled.SelectedTypes);
            Assert.Equal("glamour-a", GetDesired(settled, PairChangeType.Glamourer));
            Assert.False(settled.HasWork);
        }

        [Fact]
        public void Newer_hard_redraw_remains_pending_when_only_the_older_version_completes()
        {
            var state = CreateState();
            state.RequestHardRedraw();
            var older = state.Capture();

            state.RequestHardRedraw();
            state.Complete(older, older.SelectedTypes, true);

            var pending = state.Capture();
            Assert.True(pending.HardRedrawRequested);

            state.Complete(pending, pending.SelectedTypes, true);
            Assert.False(state.Capture().HardRedrawRequested);
        }

        [Fact]
        public void Explicit_replay_requested_during_an_older_apply_remains_pending()
        {
            var state = CreateState();
            state.ApplyDesiredPatch(Delta("glamour-a"));
            var older = state.Capture();

            state.SelectKnown();
            state.Complete(older, older.SelectedTypes, true);

            var replay = state.Capture();
            Assert.Equal(PairChangeType.Glamourer, replay.SelectedTypes);
            Assert.Equal("glamour-a", GetDesired(replay, PairChangeType.Glamourer));
        }

        [Fact]
        public void Paused_baseline_invalidation_discards_owned_desired_and_stale_completion()
        {
            var state = CreateState();
            state.ApplyDesiredPatch(Delta("pre-pause"));
            var stale = state.Capture();

            state.ClearDesired();
            state.Complete(stale, stale.SelectedTypes, true);

            var invalidated = state.Capture();
            Assert.False(invalidated.HasWork);
            Assert.False(invalidated.Desired.TryGetString(PairChangeType.Glamourer, Kind, out _));

            state.ApplyDesiredPatch(Delta("pre-pause"));
            var fresh = state.Capture();
            Assert.Equal(PairChangeType.Glamourer, fresh.SelectedTypes);
            Assert.Equal("pre-pause", GetDesired(fresh, PairChangeType.Glamourer));
        }

        [Fact]
        public void Selecting_a_known_owned_field_does_not_select_unrelated_fields()
        {
            var state = CreateState();
            Assert.False(state.SelectKnown(PairChangeType.PetNames));
            state.ApplyDesiredPatch(Delta("glamour-a", "scale-a"));
            var initial = state.Capture();
            state.Complete(initial, initial.SelectedTypes, true);
            Assert.Equal(PairChangeType.None, state.Capture().SelectedTypes);

            Assert.True(state.SelectKnown(PairChangeType.CustomizePlus));

            var ready = state.Capture();
            Assert.Equal(PairChangeType.CustomizePlus, ready.SelectedTypes);
            Assert.Equal("scale-a", GetDesired(ready, PairChangeType.CustomizePlus));
            Assert.Equal("glamour-a", GetDesired(ready, PairChangeType.Glamourer));
        }

        [Fact]
        public void Successful_field_settles_while_independent_deferred_field_remains_pending()
        {
            var state = CreateState();
            state.ApplyDesiredPatch(Delta("glamour-a", "scale-a"));
            var work = state.Capture();

            state.Complete(work, PairChangeType.Glamourer, true);

            Assert.Equal(PairChangeType.CustomizePlus, state.Capture().SelectedTypes);
        }

        private static string GetDesired(PairOwnedObjectReconcileWork work, PairChangeType type)
        {
            Assert.True(work.Desired.TryGetString(type, Kind, out var value));
            return value;
        }

        [Fact]
        public async Task Observation_reopen_after_pause_cleanup_bootstraps_unchanged_owned_target()
        {
            const uint ownerEntityId = 0x12345678;
            var ownedAddress = (nint)0x5678;
            var attempts = 0;
            using var penumbraSession = new PairPenumbraSession();
            using var handler = CreateHandler(penumbraSession, (_, _) =>
            {
                attempts++;
                return Resolved(Descriptor(ownedAddress, 23, ownerEntityId));
            });
            var observable = ObservableParent(ownerEntityId);

            handler.UpdateParentState(observable);
            handler.RequestBootstrap();
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(handler.MatchesRenderedAddress(ownedAddress));

            handler.UpdateParentState(observable with { CanObserveTarget = false });
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(handler.MatchesRenderedAddress(ownedAddress));

            handler.UpdateParentState(observable);
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(2, attempts);
            Assert.True(handler.MatchesRenderedAddress(ownedAddress));
        }

        [Fact]
        public async Task Descriptor_miss_with_an_existing_binding_retries_through_the_transition_worker()
        {
            const uint ownerEntityId = 0x12345678;
            var firstAddress = (nint)0x5678;
            var replacementAddress = (nint)0x6789;
            var attempts = 0;
            using var penumbraSession = new PairPenumbraSession();
            using var handler = CreateHandler(penumbraSession, (_, _) =>
            {
                attempts++;
                var retry = attempts == 2;
                return ValueTask.FromResult((Retry: retry,
                    Descriptor: retry
                        ? (ActorObjectService.ActorDescriptor?)null
                        : new ActorObjectService.ActorDescriptor("owned target", string.Empty,
                            attempts == 1 ? firstAddress : replacementAddress, (ushort)(attempts == 1 ? 23 : 24), false,
                            false, DalamudObjectKind.BattleNpc, Kind, ownerEntityId)));
            });
            handler.UpdateParentState(ObservableParent(ownerEntityId));

            handler.RequestBootstrap();
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(handler.MatchesRenderedAddress(firstAddress));

            handler.RequestBootstrap();
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(3, attempts);
            Assert.True(handler.MatchesRenderedAddress(replacementAddress));
        }

        [Fact]
        public async Task Terminal_cleanup_retries_past_the_short_runner_window_until_the_owner_deadline()
        {
            const uint ownerEntityId = 0x12345678;
            var cleanup = new CountingCleanup(5);
            using var penumbraSession = new PairPenumbraSession();
            using var handler = CreateHandler(penumbraSession,
                (_, _) => Resolved(Descriptor((nint)0x5678, 23, ownerEntityId)), cleanup);
            handler.UpdateParentState(ObservableParent(ownerEntityId));
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            await handler.RetireAsync("terminal cleanup test", true, deadline.Token);

            Assert.Equal(5, cleanup.Attempts);
        }

        [Fact]
        public async Task Terminal_cleanup_stops_when_the_owner_cancels_between_retries()
        {
            const uint ownerEntityId = 0x12345678;
            using var cancellation = new CancellationTokenSource();
            var cleanup = new CountingCleanup(int.MaxValue, attempt =>
            {
                if (attempt == 3)
                {
                    cancellation.Cancel();
                }
            });
            using var penumbraSession = new PairPenumbraSession();
            using var handler = CreateHandler(penumbraSession,
                (_, _) => Resolved(Descriptor((nint)0x5678, 23, ownerEntityId)), cleanup);
            handler.UpdateParentState(ObservableParent(ownerEntityId));
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                handler.RetireAsync("terminal cleanup cancellation test", true, cancellation.Token));

            Assert.Equal(3, cleanup.Attempts);
        }

        [Fact]
        public async Task Same_tuple_with_a_new_tracker_lifetime_retires_and_rebinds_the_owned_target()
        {
            const uint ownerEntityId = 0x12345678;
            var firstLifetime = new ActorLifetimeHandle();
            var secondLifetime = new ActorLifetimeHandle();
            var cleanup = new CountingCleanup(1);
            var attempts = 0;
            using var penumbraSession = new PairPenumbraSession();
            using var handler = CreateHandler(penumbraSession,
                (_, _) => Resolved(Descriptor((nint)0x5678, 23, ownerEntityId,
                    attempts++ == 0 ? firstLifetime : secondLifetime)), cleanup);
            handler.UpdateParentState(ObservableParent(ownerEntityId));
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(handler.MatchesRenderedAddress((nint)0x5678));

            handler.RequestBootstrap();
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(2, attempts);
            Assert.Equal(1, cleanup.Attempts);
            Assert.True(handler.MatchesRenderedAddress((nint)0x5678));
        }

        [Fact]
        public async Task Owner_identity_enrichment_for_the_same_tracker_lifetime_does_not_replace_the_binding()
        {
            const uint ownerEntityId = 0x12345678;
            var lifetime = new ActorLifetimeHandle();
            var cleanup = new CountingCleanup(1);
            using var penumbraSession = new PairPenumbraSession();
            using var handler = CreateHandler(penumbraSession,
                (_, _) => Resolved(Descriptor((nint)0x5678, 23, ownerEntityId, lifetime)), cleanup);
            handler.UpdateParentState(ObservableParent(ownerEntityId));
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

            handler.HandleSlotChanged(new OwnedObjectSlotChangedMessage(Kind, (nint)0x5678, (nint)0x5678, 23, 23,
                ownerEntityId, ownerEntityId, null, "pair-under-test", lifetime, lifetime));
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(0, cleanup.Attempts);
            Assert.True(handler.MatchesRenderedAddress((nint)0x5678));
        }

        [Fact]
        public void Actor_lifetime_is_stable_for_metadata_refresh_and_changes_for_native_replacement()
        {
            var observed = new ActorObjectService.ActorDescriptor("first name", "first hash", (nint)0x5678, 23, false, false,
                DalamudObjectKind.BattleNpc, Kind, 0x12345678, GameObjectId: 100);
            var first = ActorObjectService.AssignLifetime(null, observed, false);
            var enriched = ActorObjectService.AssignLifetime(first,
                observed with { Name = "better name", HashedContentId = "better hash", Lifetime = null }, false);
            var replaced = ActorObjectService.AssignLifetime(
                first, observed with { GameObjectId = 101, Lifetime = null }, false);
            var reinitialized = ActorObjectService.AssignLifetime(first, observed with { Lifetime = null }, true);
            var minion = ActorObjectService.AssignLifetime(null,
                observed with
                {
                    OwnedKind = ObjectKind.MinionOrMount,
                    MinionOrMountIdentity =
                    new ActorObjectService.MinionOrMountIdentity(DalamudObjectKind.Companion, 200),
                    Lifetime = null
                }, false);
            var changedMinion = ActorObjectService.AssignLifetime(minion,
                minion with
                {
                    MinionOrMountIdentity =
                    new ActorObjectService.MinionOrMountIdentity(DalamudObjectKind.Companion, 201),
                    Lifetime = null
                }, false);

            Assert.Same(first.Lifetime, enriched.Lifetime);
            Assert.NotSame(first.Lifetime, replaced.Lifetime);
            Assert.NotSame(first.Lifetime, reinitialized.Lifetime);
            Assert.NotSame(minion.Lifetime, changedMinion.Lifetime);
        }

        [Fact]
        public async Task Forced_desired_publication_resolves_an_owned_binding_even_when_the_patch_is_unchanged()
        {
            const uint ownerEntityId = 0x12345678;
            var attempts = 0;
            using var penumbraSession = new PairPenumbraSession();
            using var handler = CreateHandler(penumbraSession, (_, _) =>
            {
                attempts++;
                return Resolved(Descriptor((nint)0x5678, 23, ownerEntityId));
            });
            handler.UpdateParentState(ObservableParent(ownerEntityId));
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, attempts);

            handler.ApplyDesiredPatch(CharacterSyncPatch.Empty);
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, attempts);

            handler.ApplyDesiredPatch(CharacterSyncPatch.Empty, true);
            await handler.WhenTransitionsIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(2, attempts);
        }

        private static PairOwnedObjectHandler CreateHandler(PairPenumbraSession penumbraSession,
            Func<nint, CancellationToken, ValueTask<(bool Retry, ActorObjectService.ActorDescriptor? Descriptor)>>
                resolveBinding, params IPluginStateCleanup[] cleanup)
        {
            return new PairOwnedObjectHandler(NullLogger<PairOwnedObjectHandler>.Instance,
                new LightlessMediator(NullLogger<LightlessMediator>.Instance, null!, null!), Kind,
                new CharacterSyncAlgebra([]), "pair-under-test", null!, null!, null!, new PairCleanupQuiescenceGate(),
                new PairHandlerRealizationLease(Guid.NewGuid()), penumbraSession, null!,
                new PairIntegrationCleanupRunner(null, cleanup), CancellationToken.None, resolveBinding);
        }

        private static ActorObjectService.ActorDescriptor Descriptor(nint address, ushort objectIndex, uint ownerEntityId,
            ActorLifetimeHandle? lifetime = null)
        {
            return new ActorObjectService.ActorDescriptor("owned target", string.Empty, address, objectIndex, false, false,
                DalamudObjectKind.BattleNpc, Kind, ownerEntityId, Lifetime: lifetime);
        }

        private static PairOwnedObjectParentState ObservableParent(uint ownerEntityId)
        {
            return new PairOwnedObjectParentState(true, (nint)0x1234, ownerEntityId, false);
        }

        private static ValueTask<(bool Retry, ActorObjectService.ActorDescriptor? Descriptor)> Resolved(
            ActorObjectService.ActorDescriptor descriptor)
        {
            return ValueTask.FromResult((Retry: false, Descriptor: (ActorObjectService.ActorDescriptor?)descriptor));
        }

        private static CharacterSyncPatch Delta(string glamourer, string? customize = null)
        {
            var fields = new List<KeyValuePair<CharacterFieldKey, CharacterFieldValue>>
            {
                new(new CharacterFieldKey(PairChangeType.Glamourer, Kind), CharacterFieldValue.From(glamourer))
            };
            if (customize is not null)
            {
                fields.Add(new KeyValuePair<CharacterFieldKey, CharacterFieldValue>(
                    new CharacterFieldKey(PairChangeType.CustomizePlus, Kind), CharacterFieldValue.From(customize)));
            }

            return new CharacterSyncPatch(fields);
        }

        private static PairOwnedObjectReconcileState CreateState()
        {
            return new PairOwnedObjectReconcileState(Kind, OwnedObjectScenarioFields.Bindings,
                OwnedObjectScenarioFields.TypeMask);
        }

        private sealed class CountingCleanup(int completeOnAttempt, Action<int>? onAttempt = null) : IPluginStateCleanup
        {
            public string DisplayName => "counting cleanup";

            public int Attempts { get; private set; }

            public ValueTask<PairCleanupStepResult> RestoreAsync(PairCleanupContext context,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Attempts++;
                onAttempt?.Invoke(Attempts);
                return ValueTask.FromResult(Attempts >= completeOnAttempt
                    ? PairCleanupStepResult.Completed()
                    : PairCleanupStepResult.Retry("controlled retry"));
            }
        }
    }
}