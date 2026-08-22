using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Interop.Ipc.Penumbra;
using LightlessSync.PlayerData.Integrations;
using Penumbra.Api.Enums;

namespace LightlessSync.Tests
{
    public sealed class PenumbraCleanupScenarioTests
    {
        [Fact]
        public async Task Never_assigned_collection_is_emptied_without_assignment_target_or_barrier_then_released()
        {
            var runtime = new PenumbraRuntimeHarness();
            var integration = runtime.CreateIntegration();
            using var realization = new TestTargetAuthority();
            var collection = Collection(runtime.RuntimeSession);
            var penumbra = SeedCollection(realization, runtime, collection);
            var targetExecutions = 0;
            var barrierCalls = 0;
            var context = new PairCleanupContext(Guid.NewGuid(), "never-assigned Penumbra collection cleanup",
                PairCleanupMode.RevertAndReleaseStructuralSources, null, TestTargetEffectAdmission.For(realization,
                    executeCleanup: (_, _, _) =>
                    {
                        targetExecutions++;
                        return ValueTask.FromResult(true);
                    }, redrawBarrier: (_, _) =>
                    {
                        barrierCalls++;
                        return ValueTask.FromResult(PairCleanupStepResult.Completed());
                    }), scope: PairCleanupScope.Handler, effectReceipts: TestTargetEffectAdmission.Effects(realization),
                penumbraSession: penumbra);
            var runner = new PairIntegrationCleanupRunner(integration, []);
            var run = runner.CreateRun(context);

            var report = await runner.RunAsync(run);

            Assert.False(report.RequiresRetry);
            Assert.Equal(0, runtime.CreateCalls);
            Assert.Equal(0, targetExecutions);
            Assert.Equal(0, barrierCalls);
            var clear = Assert.Single(runtime.Reconciliations);
            Assert.Equal(collection.CollectionId, clear.State.CollectionId);
            Assert.Equal(0, clear.State.ObjectIndex);
            Assert.False(clear.State.AssignCollection);
            Assert.True(clear.State.UpdateState);
            Assert.Empty(clear.State.ModPaths);
            Assert.Empty(clear.State.ManipulationData);
            Assert.Equal(1, runtime.FrameworkDispatchCalls);
            Assert.Equal([collection.CollectionId], runtime.ReleasedCollections);
            Assert.Equal([collection.CollectionId], runtime.UnregisteredCollections);
            Assert.False(runtime.JanitorOwns(collection.CollectionId));
            Assert.Null(penumbra.Current);
        }

        [Fact]
        public async Task
            Assigned_current_collection_clears_then_restores_plugins_redraws_current_player_and_owned_objects_then_releases()
        {
            var events = new List<string>();
            var runtime = new PenumbraRuntimeHarness
            {
                OnReconcile = (_, state) =>
                {
                    events.Add($"clear collection {state.CollectionId}");
                    return Acknowledged;
                },
                OnRelease = (collectionId, _) =>
                {
                    events.Add($"release collection {collectionId}");
                    return PenumbraApiEc.Success;
                },
                OnUnregister = collectionId => events.Add($"unregister collection {collectionId}")
            };
            var integration = runtime.CreateIntegration();
            using var realization = new TestTargetAuthority();
            var player = BindTarget(realization, ObjectKind.Player, (nint)0x1000, 10, "pair identity");
            var collection = Collection(runtime.RuntimeSession);
            var penumbra = SeedCollection(realization, runtime, collection, player);

            var minion = BindTarget(realization, ObjectKind.MinionOrMount, (nint)0x2000, 20, "pair minion");
            var replacedPet = BindTarget(realization, ObjectKind.Pet, (nint)0x3000, 30, "old pair pet");
            var currentPet = BindTarget(realization, ObjectKind.Pet, (nint)0x3100, 31, "current pair pet");
            var companion = BindTarget(realization, ObjectKind.Companion, (nint)0x4000, 40, "pair companion");
            var disappearedAccessory = BindTarget(
                realization, ObjectKind.FashionAccessory, (nint)0x5000, 50, "pair accessory");
            Assert.True(TestTargetEffectAdmission.Retire(realization, disappearedAccessory.Lease));
            var ownedCandidates = new[] { minion, replacedPet, currentPet, companion, disappearedAccessory };
            var ownedOutcomes = new List<(ObjectKind Kind, int Index, bool Redrawn)>();
            Func<PairTarget, Action<PairTarget>, CancellationToken, ValueTask<bool>> executeOwnedTarget =
                (candidate, action, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (!IsCurrent(realization, candidate))
                    {
                        return ValueTask.FromResult(false);
                    }

                    action(candidate);
                    return ValueTask.FromResult(true);
                };

            var plugin = new CleanupIntegration<PluginRestoreMarker>((_, token) =>
            {
                token.ThrowIfCancellationRequested();
                events.Add("restore plugin state");
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            var context = new PairCleanupContext(Guid.NewGuid(), "assigned Penumbra collection cleanup",
                PairCleanupMode.RevertAndReleaseStructuralSources, player, TestTargetEffectAdmission.For(realization,
                    isCleanupCurrent: (candidate, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        return ValueTask.FromResult(IsCurrent(realization, candidate));
                    }, executeCleanup: (candidate, action, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (!IsCurrent(realization, candidate))
                        {
                            return ValueTask.FromResult(false);
                        }

                        action(candidate);
                        return ValueTask.FromResult(true);
                    }, redrawBarrier: async (_, token) =>
                    {
                        foreach (var candidate in ownedCandidates)
                        {
                            var redrawn = await executeOwnedTarget(candidate,
                                validated => events.Add($"redraw {candidate.ObjectKind} {validated.ObjectIndex}"), token);
                            ownedOutcomes.Add((candidate.ObjectKind, candidate.ObjectIndex, redrawn));
                        }

                        events.Add($"redraw player {player.ObjectIndex}");
                        events.Add("player redraw stable");
                        return PairCleanupStepResult.Completed();
                    }), scope: PairCleanupScope.Handler, effectReceipts: TestTargetEffectAdmission.Effects(realization),
                penumbraSession: penumbra);
            var runner = new PairIntegrationCleanupRunner(integration, [plugin]);
            var run = runner.CreateRun(context);

            var report = await runner.RunAsync(run);

            Assert.False(report.RequiresRetry);
            Assert.Equal([
                $"clear collection {collection.CollectionId}",
                "restore plugin state",
                "redraw MinionOrMount 20",
                "redraw Pet 31",
                "redraw Companion 40",
                "redraw player 10",
                "player redraw stable",
                $"release collection {collection.CollectionId}",
                $"unregister collection {collection.CollectionId}"
            ], events);
            Assert.Equal([
                (ObjectKind.MinionOrMount, 20, true),
                (ObjectKind.Pet, 30, false),
                (ObjectKind.Pet, 31, true),
                (ObjectKind.Companion, 40, true),
                (ObjectKind.FashionAccessory, 50, false)
            ], ownedOutcomes);
            var clear = Assert.Single(runtime.Reconciliations);
            Assert.False(clear.State.AssignCollection);
            Assert.Equal(player.ObjectIndex, clear.State.ObjectIndex);
            Assert.Equal(0, runtime.FrameworkDispatchCalls);
            Assert.Equal(0, runtime.CreateCalls);
            Assert.Null(penumbra.Current);
        }

        [Fact]
        public async Task Stale_assignment_clears_and_releases_without_touching_the_replacement_target_or_running_a_barrier()
        {
            var events = new List<string>();
            var runtime = new PenumbraRuntimeHarness
            {
                OnReconcile = (_, _) =>
                {
                    events.Add("clear stale assignment");
                    return Acknowledged;
                },
                OnRelease = (_, _) =>
                {
                    events.Add("release stale collection");
                    return PenumbraApiEc.Success;
                },
                OnUnregister = _ => events.Add("unregister stale collection")
            };
            var integration = runtime.CreateIntegration();
            using var realization = new TestTargetAuthority();
            var oldTarget = BindTarget(realization, ObjectKind.Player, (nint)0x1000, 10, "old pair incarnation");
            var collection = Collection(runtime.RuntimeSession);
            var penumbra = SeedCollection(realization, runtime, collection, oldTarget);
            var replacement = BindTarget(realization, ObjectKind.Player, (nint)0x2000, 11, "replacement pair incarnation");
            var targetExecutions = 0;
            var barrierCalls = 0;
            var context = new PairCleanupContext(Guid.NewGuid(), "stale Penumbra assignment cleanup",
                PairCleanupMode.RevertAndReleaseStructuralSources, replacement, TestTargetEffectAdmission.For(realization,
                    isCleanupCurrent: (candidate, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        return ValueTask.FromResult(IsCurrent(realization, candidate));
                    }, executeCleanup: (_, _, _) =>
                    {
                        targetExecutions++;
                        return ValueTask.FromResult(true);
                    }, redrawBarrier: (_, _) =>
                    {
                        barrierCalls++;
                        return ValueTask.FromResult(PairCleanupStepResult.Completed());
                    }), scope: PairCleanupScope.Handler, effectReceipts: TestTargetEffectAdmission.Effects(realization),
                penumbraSession: penumbra);
            var runner = new PairIntegrationCleanupRunner(integration, []);
            var run = runner.CreateRun(context);

            var report = await runner.RunAsync(run);

            Assert.False(report.RequiresRetry);
            Assert.Equal(["clear stale assignment", "release stale collection", "unregister stale collection"], events);
            Assert.Equal(0, targetExecutions);
            Assert.Equal(0, barrierCalls);
            var clear = Assert.Single(runtime.Reconciliations);
            Assert.Equal(1, runtime.FrameworkDispatchCalls);
            Assert.Equal(oldTarget.ObjectIndex, clear.State.ObjectIndex);
            Assert.False(clear.State.AssignCollection);
            Assert.Equal(0, runtime.CreateCalls);
            Assert.Null(penumbra.Current);
        }

        [Fact]
        public async Task
            Target_replaced_at_the_validated_clear_boundary_retains_the_active_collection_without_mutating_either_actor()
        {
            var runtime = new PenumbraRuntimeHarness();
            var integration = runtime.CreateIntegration();
            using var realization = new TestTargetAuthority();
            var player = BindTarget(realization, ObjectKind.Player, (nint)0x1000, 10, "pair incarnation");
            var collection = Collection(runtime.RuntimeSession);
            var penumbra = SeedCollection(realization, runtime, collection, player);
            var targetExecutions = 0;
            var barrierCalls = 0;
            var context = new PairCleanupContext(Guid.NewGuid(), "target replacement at Penumbra clear boundary",
                PairCleanupMode.RevertAndReleaseStructuralSources, player, TestTargetEffectAdmission.For(realization,
                    isCleanupCurrent: static (_, _) => ValueTask.FromResult(true), executeCleanup: (_, _, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        targetExecutions++;
                        return ValueTask.FromResult(false);
                    }, redrawBarrier: (_, _) =>
                    {
                        barrierCalls++;
                        return ValueTask.FromResult(PairCleanupStepResult.Completed());
                    }), scope: PairCleanupScope.Handler, effectReceipts: TestTargetEffectAdmission.Effects(realization),
                penumbraSession: penumbra);
            var runner = new PairIntegrationCleanupRunner(integration, []);
            var run = runner.CreateRun(context);

            var report = await runner.RunAsync(run);

            Assert.True(report.RequiresRetry);
            Assert.Equal(1, targetExecutions);
            Assert.Equal(0, barrierCalls);
            Assert.Empty(runtime.Reconciliations);
            Assert.Equal(0, runtime.FrameworkDispatchCalls);
            Assert.Empty(runtime.ReleasedCollections);
            AssertOwnedActive(penumbra, runtime, collection);
            Assert.Equal(0, runtime.CreateCalls);
        }

        [Fact]
        public async Task Target_disappearing_after_quiesce_does_not_block_collection_release()
        {
            var runtime = new PenumbraRuntimeHarness();
            var integration = runtime.CreateIntegration();
            using var realization = new TestTargetAuthority();
            var target = BindTarget(realization, ObjectKind.Player, (nint)0x1000, 10, "departing pair incarnation");
            runtime.OnReconcile = (_, _) =>
            {
                Assert.True(TestTargetEffectAdmission.Retire(realization, target.Lease));
                return Acknowledged;
            };
            var collection = Collection(runtime.RuntimeSession);
            var penumbra = SeedCollection(realization, runtime, collection, target);
            var barrierCalls = 0;
            var context = new PairCleanupContext(Guid.NewGuid(), "target disappeared after Penumbra quiesce",
                PairCleanupMode.RevertAndReleaseStructuralSources, target, TestTargetEffectAdmission.For(realization,
                    redrawBarrier: (_, _) =>
                    {
                        barrierCalls++;
                        return ValueTask.FromResult(PairCleanupStepResult.Completed());
                    }), scope: PairCleanupScope.Handler, effectReceipts: TestTargetEffectAdmission.Effects(realization),
                penumbraSession: penumbra);
            var runner = new PairIntegrationCleanupRunner(integration, []);

            var report = await runner.RunAsync(runner.CreateRun(context));

            Assert.False(report.RequiresRetry);
            Assert.Equal(0, barrierCalls);
            Assert.Equal([collection.CollectionId], runtime.ReleasedCollections);
            Assert.Equal([collection.CollectionId], runtime.UnregisteredCollections);
            Assert.Null(penumbra.Current);
        }

        [Fact]
        public async Task Unavailable_and_rejected_clear_retain_the_exact_receipt_until_a_retry_is_acknowledged()
        {
            var runtime = new PenumbraRuntimeHarness { ConnectionState = IpcConnectionState.NotReady };
            var integration = runtime.CreateIntegration();
            using var realization = new TestTargetAuthority();
            var collection = Collection(runtime.RuntimeSession);
            var penumbra = SeedCollection(realization, runtime, collection);
            var context = ContextWithoutTarget(realization, PairCleanupMode.RevertAndRetainStructuralSources,
                "retry Penumbra clear");

            var unavailable = await integration.QuiesceAsync(context, CancellationToken.None);

            Assert.False(unavailable.Step.IsSuccessful);
            Assert.Empty(runtime.Reconciliations);
            AssertOwnedActive(penumbra, runtime, collection);

            runtime.ConnectionState = IpcConnectionState.Available;
            runtime.OnReconcile = (_, _) => new PenumbraTemporaryCollectionApplyResult(false, false);
            var rejected = await integration.QuiesceAsync(context, CancellationToken.None);

            Assert.False(rejected.Step.IsSuccessful);
            Assert.Single(runtime.Reconciliations);
            AssertOwnedActive(penumbra, runtime, collection);

            runtime.OnReconcile = (_, _) => Acknowledged;
            var acknowledged = await integration.QuiesceAsync(context, CancellationToken.None);

            Assert.True(acknowledged.Step.IsSuccessful);
            Assert.Equal(2, runtime.Reconciliations.Count);
            var current = Assert.IsType<PairPenumbraSessionSnapshot>(penumbra.Current);
            Assert.Same(collection, current.Handle);
            Assert.True(current.IsQuiesced);
            Assert.True(runtime.JanitorOwns(collection.CollectionId));
            Assert.Empty(runtime.ReleasedCollections);
            Assert.Empty(runtime.UnregisteredCollections);
            Assert.Equal(0, runtime.CreateCalls);
        }

        [Fact]
        public async Task Unavailable_and_rejected_release_retain_the_quiesced_receipt_until_missing_is_confirmed()
        {
            var runtime = new PenumbraRuntimeHarness();
            var integration = runtime.CreateIntegration();
            using var realization = new TestTargetAuthority();
            var collection = Collection(runtime.RuntimeSession);
            var penumbra = SeedCollection(realization, runtime, collection);
            var context = ContextWithoutTarget(realization, PairCleanupMode.RevertAndReleaseStructuralSources,
                "retry Penumbra release");
            var quiesced = await integration.QuiesceAsync(context, CancellationToken.None);
            Assert.True(quiesced.Step.IsSuccessful);

            runtime.ConnectionState = IpcConnectionState.NotReady;
            var unavailable = await integration.FinalizeReleaseAsync(context, CancellationToken.None);

            Assert.False(unavailable.IsSuccessful);
            Assert.Empty(runtime.ReleasedCollections);
            AssertOwnedQuiesced(penumbra, runtime, collection);

            runtime.ConnectionState = IpcConnectionState.Available;
            runtime.OnRelease = (_, _) => PenumbraApiEc.AssignmentDeletionFailed;
            var rejected = await integration.FinalizeReleaseAsync(context, CancellationToken.None);

            Assert.False(rejected.IsSuccessful);
            Assert.Equal([collection.CollectionId], runtime.ReleasedCollections);
            AssertOwnedQuiesced(penumbra, runtime, collection);

            runtime.OnRelease = (_, _) => PenumbraApiEc.CollectionMissing;
            var missing = await integration.FinalizeReleaseAsync(context, CancellationToken.None);

            Assert.True(missing.IsSuccessful);
            Assert.Equal([collection.CollectionId, collection.CollectionId], runtime.ReleasedCollections);
            Assert.Equal([collection.CollectionId], runtime.UnregisteredCollections);
            Assert.False(runtime.JanitorOwns(collection.CollectionId));
            Assert.Null(penumbra.Current);
            Assert.Equal(0, runtime.CreateCalls);
        }

        [Fact]
        public async Task Pause_quiesces_and_redraws_an_assigned_collection_but_retains_its_handle_for_replay()
        {
            var events = new List<string>();
            var runtime = new PenumbraRuntimeHarness
            {
                OnReconcile = (_, _) =>
                {
                    events.Add("clear collection");
                    return Acknowledged;
                },
                OnRelease = (_, _) =>
                {
                    events.Add("unexpected release");
                    return PenumbraApiEc.Success;
                }
            };
            var integration = runtime.CreateIntegration();
            using var realization = new TestTargetAuthority();
            var player = BindTarget(realization, ObjectKind.Player, (nint)0x1000, 10, "visible pair");
            var collection = Collection(runtime.RuntimeSession);
            var penumbra = SeedCollection(realization, runtime, collection, player);
            var context = new PairCleanupContext(Guid.NewGuid(), "pause assigned Penumbra collection",
                PairCleanupMode.RevertAndRetainStructuralSources, player, TestTargetEffectAdmission.For(realization,
                    isCleanupCurrent: (candidate, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        return ValueTask.FromResult(IsCurrent(realization, candidate));
                    }, executeCleanup: (candidate, action, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (!IsCurrent(realization, candidate))
                        {
                            return ValueTask.FromResult(false);
                        }

                        action(candidate);
                        return ValueTask.FromResult(true);
                    }, redrawBarrier: (_, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        events.Add("redraw barrier");
                        return ValueTask.FromResult(PairCleanupStepResult.Completed());
                    }), scope: PairCleanupScope.Handler, effectReceipts: TestTargetEffectAdmission.Effects(realization),
                penumbraSession: penumbra);
            var runner = new PairIntegrationCleanupRunner(integration, []);
            var run = runner.CreateRun(context);

            var first = await runner.RunAsync(run);
            var duplicate = await runner.RunAsync(run);

            Assert.False(first.RequiresRetry);
            Assert.False(duplicate.RequiresRetry);
            Assert.Equal(["clear collection", "redraw barrier"], events);
            Assert.Empty(runtime.ReleasedCollections);
            Assert.Empty(runtime.UnregisteredCollections);
            Assert.True(runtime.JanitorOwns(collection.CollectionId));
            var retained = Assert.IsType<PairPenumbraSessionSnapshot>(penumbra.Current);
            Assert.Same(collection, retained.Handle);
            Assert.NotNull(retained.Assignment);
            Assert.True(retained.IsQuiesced);
            Assert.Equal(0, runtime.CreateCalls);
        }

        [Fact]
        public async Task Stale_cleanup_cannot_release_a_quiesced_replacement_collection()
        {
            var runtime = new PenumbraRuntimeHarness();
            var integration = runtime.CreateIntegration();
            using var realization = new TestTargetAuthority();
            var originalSession = runtime.RuntimeSession;
            var original = Collection(originalSession);
            var penumbra = SeedCollection(realization, runtime, original);
            var replacementSession = new PenumbraRuntimeSession();
            var replacement = Collection(replacementSession);
            var replacementInstalled = false;
            var replacementCleanupOwner = Guid.NewGuid();
            var replaceDuringCleanup = new CleanupIntegration<ReplacementMarker>((cleanupContext, token) =>
            {
                token.ThrowIfCancellationRequested();
                Assert.NotEqual(cleanupContext.ApplicationId, replacementCleanupOwner);
                runtime.ReplaceRuntimeSession(replacementSession);
                Assert.True(integration.InvalidateRuntimeSession(TestTargetEffectAdmission.Penumbra(realization),
                    originalSession));
                Assert.Same(penumbra, SeedCollection(realization, runtime, replacement));
                var replacementCleanup = Assert.IsType<PairPenumbraSessionSnapshot>(penumbra.Current);
                var replacementQuiesced = Assert.IsType<PairPenumbraSessionSnapshot>(
                    penumbra.CommitQuiesced(replacementCleanup, replacementCleanupOwner));
                Assert.Equal(replacementCleanupOwner, replacementQuiesced.CleanupId);
                replacementInstalled = true;
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            var context = ContextWithoutTarget(realization, PairCleanupMode.RevertAndReleaseStructuralSources,
                "stale cleanup must not release replacement");
            var runner = new PairIntegrationCleanupRunner(integration, [replaceDuringCleanup]);
            var run = runner.CreateRun(context);

            await runner.RunAsync(run);

            Assert.True(replacementInstalled);
            Assert.DoesNotContain(replacement.CollectionId, runtime.ReleasedCollections);
            Assert.True(runtime.JanitorOwns(replacement.CollectionId));
            var current = Assert.IsType<PairPenumbraSessionSnapshot>(penumbra.Current);
            Assert.Same(replacement, current.Handle);
            Assert.True(current.IsQuiesced);
            Assert.Equal(0, runtime.CreateCalls);
        }

        [Fact]
        public void Terminal_session_close_relinquishes_an_unreleased_collection_to_janitor_cleanup()
        {
            var runtime = new PenumbraRuntimeHarness();
            var integration = runtime.CreateIntegration();
            using var realization = new TestTargetAuthority();
            var collection = Collection(runtime.RuntimeSession);
            var penumbra = SeedCollection(realization, runtime, collection);

            Assert.Equal(collection.CollectionId, integration.CloseSessionAndRelinquishCollection(penumbra));

            Assert.Null(penumbra.Current);
            Assert.False(runtime.JanitorOwns(collection.CollectionId));
            Assert.Equal([collection.CollectionId], runtime.RelinquishedCollections);
            Assert.Null(integration.CloseSessionAndRelinquishCollection(penumbra));
            Assert.False(penumbra.TryAdoptJanitorOwnedCollection(Collection(runtime.RuntimeSession)));
        }

        private static readonly PenumbraTemporaryCollectionApplyResult Acknowledged = new(true, true);

        private static PenumbraTemporaryCollectionHandle Collection(PenumbraRuntimeSession runtimeSession)
        {
            return new PenumbraTemporaryCollectionHandle(Guid.NewGuid(), runtimeSession);
        }

        private static PairPenumbraSession SeedCollection(TestTargetAuthority realization, PenumbraRuntimeHarness runtime,
            PenumbraTemporaryCollectionHandle collection, PairTarget? assignedTarget = null)
        {
            runtime.TrackExistingCollection(collection.CollectionId);
            var penumbra = TestTargetEffectAdmission.Penumbra(realization);
            Assert.True(penumbra.TryAdoptJanitorOwnedCollection(collection));
            var state = Assert.IsType<PairPenumbraSessionSnapshot>(penumbra.Current);
            Assert.True(penumbra.TryAcknowledgeState(state,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["chara/human/body.mdl"] = "/managed/body.mdl" },
                "acknowledged manipulation", 4096));
            if (assignedTarget is { } target)
            {
                Assert.True(penumbra.TryConfirmAssignment(state, target));
            }

            return penumbra;
        }

        private static PairCleanupContext ContextWithoutTarget(TestTargetAuthority realization, PairCleanupMode mode,
            string reason)
        {
            return new PairCleanupContext(Guid.NewGuid(), reason, mode, null, TestTargetEffectAdmission.For(realization),
                scope: PairCleanupScope.Handler, effectReceipts: TestTargetEffectAdmission.Effects(realization),
                penumbraSession: TestTargetEffectAdmission.Penumbra(realization));
        }

        private static PairTarget BindTarget(TestTargetAuthority session, ObjectKind objectKind, nint address,
            int objectIndex, string identity)
        {
            return new PairTarget(objectKind, address, objectIndex, identity,
                TestTargetEffectAdmission.BeginTarget(session, objectKind));
        }

        private static bool IsCurrent(TestTargetAuthority session, PairTarget target)
        {
            return TestTargetEffectAdmission.IsCurrent(session, target.Lease);
        }

        private static void AssertOwnedActive(PairPenumbraSession penumbra, PenumbraRuntimeHarness runtime,
            PenumbraTemporaryCollectionHandle expected)
        {
            var current = Assert.IsType<PairPenumbraSessionSnapshot>(penumbra.Current);
            Assert.Same(expected, current.Handle);
            Assert.False(current.IsQuiesced);
            Assert.True(runtime.JanitorOwns(expected.CollectionId));
            Assert.Empty(runtime.UnregisteredCollections);
        }

        private static void AssertOwnedQuiesced(PairPenumbraSession penumbra, PenumbraRuntimeHarness runtime,
            PenumbraTemporaryCollectionHandle expected)
        {
            var current = Assert.IsType<PairPenumbraSessionSnapshot>(penumbra.Current);
            Assert.Same(expected, current.Handle);
            Assert.True(current.IsQuiesced);
            Assert.True(runtime.JanitorOwns(expected.CollectionId));
            Assert.Empty(runtime.UnregisteredCollections);
        }

        private sealed class CleanupIntegration<TMarker>(
            Func<PairCleanupContext, CancellationToken, ValueTask<PairCleanupStepResult>> restore) : IPluginStateCleanup
        {
            public string DisplayName => typeof(TMarker).Name;

            public int Order => 100;

            public ValueTask<PairCleanupStepResult> RestoreAsync(PairCleanupContext context,
                CancellationToken cancellationToken)
            {
                return restore(context, cancellationToken);
            }
        }

        private sealed class PluginRestoreMarker;

        private sealed class ReplacementMarker;

        private sealed class PenumbraRuntimeHarness : IPenumbraRealization
        {
            private readonly HashSet<Guid> _janitorCollections = [];

            public IpcConnectionState ConnectionState { get; set; } = IpcConnectionState.Available;

            public PenumbraRuntimeSession RuntimeSession { get; private set; } = new();

            public int CreateCalls { get; private set; }

            public int FrameworkDispatchCalls { get; private set; }

            public List<(Guid ApplicationId, PenumbraTemporaryCollectionState State)> Reconciliations { get; } = [];

            public List<Guid> ReleasedCollections { get; } = [];

            public List<Guid> UnregisteredCollections { get; } = [];

            public List<Guid> RelinquishedCollections { get; } = [];

            public Func<Guid, PenumbraTemporaryCollectionState, PenumbraTemporaryCollectionApplyResult>? OnReconcile
            {
                get;
                set;
            }

            public Func<Guid, Guid, PenumbraApiEc?>? OnRelease { get; set; }

            public Action<Guid>? OnUnregister { get; init; }

            public PenumbraIntegration CreateIntegration()
            {
                return new PenumbraIntegration(new TestPenumbraCapture(), this);
            }

            public bool IsCollectionCurrent(PenumbraTemporaryCollectionHandle handle)
            {
                return handle.BelongsTo(RuntimeSession) && RuntimeSession.IsActive;
            }

            public Task<PenumbraRuntimeResult<PenumbraTemporaryCollectionHandle>> CreateTemporaryCollectionAsync(
                string collectionName)
            {
                CreateCalls++;
                return Task.FromResult(ConnectionState == IpcConnectionState.Available
                    ? PenumbraRuntimeResult<PenumbraTemporaryCollectionHandle>.Success(
                        new PenumbraTemporaryCollectionHandle(Guid.NewGuid(), RuntimeSession))
                    : PenumbraRuntimeResult<PenumbraTemporaryCollectionHandle>.Unavailable());
            }

            public Task RunFrameworkTransactionAsync(Action action)
            {
                FrameworkDispatchCalls++;
                action();
                return Task.CompletedTask;
            }

            public PenumbraRuntimeResult<PenumbraTemporaryCollectionApplyResult> ReconcileOnFrameworkThread(
                PenumbraTemporaryCollectionHandle handle, Guid applicationId, PenumbraTemporaryCollectionState state)
            {
                Assert.Equal(handle.CollectionId, state.CollectionId);
                if (!IsCollectionCurrent(handle))
                {
                    return PenumbraRuntimeResult<PenumbraTemporaryCollectionApplyResult>.SessionEnded();
                }

                if (ConnectionState != IpcConnectionState.Available)
                {
                    return PenumbraRuntimeResult<PenumbraTemporaryCollectionApplyResult>.Unavailable();
                }

                Reconciliations.Add((applicationId, state));
                return PenumbraRuntimeResult<PenumbraTemporaryCollectionApplyResult>.Success(
                    OnReconcile?.Invoke(applicationId, state) ?? Acknowledged);
            }

            public Task<PenumbraRuntimeResult<PenumbraApiEc?>> ReleaseAsync(PenumbraTemporaryCollectionHandle handle,
                Guid applicationId)
            {
                if (!IsCollectionCurrent(handle))
                {
                    return Task.FromResult(PenumbraRuntimeResult<PenumbraApiEc?>.SessionEnded());
                }

                if (ConnectionState != IpcConnectionState.Available)
                {
                    return Task.FromResult(PenumbraRuntimeResult<PenumbraApiEc?>.Unavailable());
                }

                ReleasedCollections.Add(handle.CollectionId);
                return Task.FromResult(PenumbraRuntimeResult<PenumbraApiEc?>.Success(
                    OnRelease?.Invoke(handle.CollectionId, applicationId) ?? PenumbraApiEc.Success));
            }

            public void ReplaceRuntimeSession(PenumbraRuntimeSession replacement)
            {
                RuntimeSession.Invalidate();
                RuntimeSession = replacement;
            }

            public void RegisterJanitor(Guid collectionId)
            {
                _janitorCollections.Add(collectionId);
            }

            public void UnregisterJanitor(Guid collectionId)
            {
                _janitorCollections.Remove(collectionId);
                UnregisteredCollections.Add(collectionId);
                OnUnregister?.Invoke(collectionId);
            }

            public void RelinquishJanitor(Guid collectionId)
            {
                Assert.True(_janitorCollections.Remove(collectionId));
                RelinquishedCollections.Add(collectionId);
            }

            public void TrackExistingCollection(Guid collectionId)
            {
                Assert.True(_janitorCollections.Add(collectionId));
            }

            public bool JanitorOwns(Guid collectionId)
            {
                return _janitorCollections.Contains(collectionId);
            }
        }
    }
}