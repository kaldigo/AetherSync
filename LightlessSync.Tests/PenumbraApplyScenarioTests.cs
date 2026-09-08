using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Interop.Ipc.Penumbra;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Animation;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging.Abstractions;
using Penumbra.Api.Enums;

namespace LightlessSync.Tests
{
    public sealed class PenumbraApplyScenarioTests
    {
        private const string Identity = "penumbra apply scenario";
        private const string CollectionName = "scenario pair";
        private static readonly nint Address = (nint)0x7100;

        [Fact]
        public async Task Resolved_material_stays_pinned_through_preparation_publication_and_manipulation_updates()
        {
            var hash = new string('A', 64);
            var runtime = new PenumbraRuntimeHarness();
            var integration = runtime.CreateIntegration();
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, 71);
            var desired = SnapshotWithFiles(hash);
            using (var preparation = await integration.AcquireModFileLeaseAsync(desired, CancellationToken.None))
            {
                var material = new PairAssetResolutionWorkItem(1, ObjectKind.Player, "chara/body.mtrl", hash,
                    string.Empty, PairAssetResolutionStatus.Pending);
                var resolution = new PairAssetResolutionSession(Guid.NewGuid(), [material], new HashSet<string>(),
                    new HashSet<string>());
                resolution.SetWorkItemState(material, PairAssetResolutionStatus.Resolved, $"cache/{hash}.mtrl");

                // Zura's interleaving: a material is accepted, then eviction runs while other files download.
                using var sweep = runtime.CacheLeases.BeginEvictionBatch();
                Assert.False(sweep.TryReserve(hash));
                Assert.False(material.NeedsResolution);
                var result = await ApplyMods(integration,
                    CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths),
                    resolution.CreateResolvedModdedPathSnapshot(), desired);
                Assert.Equal(IntegrationApplyDisposition.Applied, result.Disposition);
            }

            Assert.Null(runtime.CacheLeases.TryBeginEviction(hash));
            var manipulation = Snapshot("changed manipulation");
            await integration.ApplyManipulationAsync(
                CreateApplyContext(session, target, manipulation, PairChangeType.Manipulation), CollectionName);
            Assert.Null(runtime.CacheLeases.TryBeginEviction(hash));

            await ApplyMods(integration, CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths),
                ModPaths(), desired);
            using var eviction = runtime.CacheLeases.TryBeginEviction(hash);
            Assert.NotNull(eviction);
        }

        [Fact]
        public async Task Eviction_already_in_progress_finishes_before_preparation_can_resolve_the_material()
        {
            var hash = new string('A', 64);
            var runtime = new PenumbraRuntimeHarness();
            var integration = runtime.CreateIntegration();
            var path = Path.GetTempFileName();
            try
            {
                using var eviction = runtime.CacheLeases.TryBeginEviction(hash);
                Assert.NotNull(eviction);
                var preparation = integration.AcquireModFileLeaseAsync(SnapshotWithFiles(hash), CancellationToken.None);
                Assert.False(preparation.IsCompleted);

                File.Delete(path);
                eviction.Dispose();
                using var lease = await preparation.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(File.Exists(path)); // The first lookup sees missing and can download again.
                Assert.Null(runtime.CacheLeases.TryBeginEviction(hash));
            }
            finally
            {
                File.Delete(path);
            }
            Assert.Empty(runtime.CacheLeases.GetLeasedHashesSnapshot());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Collection_lease_tracks_accepted_state_even_when_assignment_fails(bool stateAccepted)
        {
            var previousHash = new string('A', 64);
            var nextHash = new string('B', 64);
            var runtime = new PenumbraRuntimeHarness();
            var integration = runtime.CreateIntegration();
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, 71);
            var desired = Snapshot();
            await ApplyMods(integration, CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths),
                CachedMaterial(previousHash), desired);

            target = BeginTarget(session, 72);
            runtime.EnqueueReconcileResult(new PenumbraTemporaryCollectionApplyResult(stateAccepted, false));
            var result = await ApplyMods(integration,
                CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths), CachedMaterial(nextHash), desired);

            Assert.True(result.RequiresRetry);
            Assert.Equal([stateAccepted ? nextHash : previousHash], runtime.CacheLeases.GetLeasedHashesSnapshot());
        }

        [Fact]
        public async Task Cancellation_before_publication_releases_only_the_attempts_lease()
        {
            var hash = new string('A', 64);
            using var cancellation = new CancellationTokenSource();
            var runtime = new PenumbraRuntimeHarness { BeforeFrameworkDispatch = cancellation.Cancel };
            var integration = runtime.CreateIntegration();
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, 71);
            var desired = SnapshotWithFiles(hash);
            using (var preparation = await integration.AcquireModFileLeaseAsync(desired, cancellation.Token))
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ApplyMods(integration,
                    CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths, cancellation.Token),
                    CachedMaterial(hash), desired));
                Assert.Null(runtime.CacheLeases.TryBeginEviction(hash));
            }
            Assert.Empty(runtime.CacheLeases.GetLeasedHashesSnapshot());
        }

        [Fact]
        public async Task Failed_quiesce_keeps_files_pinned_until_the_empty_state_is_accepted()
        {
            var hash = new string('A', 64);
            var runtime = new PenumbraRuntimeHarness();
            var integration = runtime.CreateIntegration();
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, 71);
            var desired = Snapshot();
            await ApplyMods(integration, CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths),
                CachedMaterial(hash), desired);

            runtime.EnqueueReconcileResult(new PenumbraTemporaryCollectionApplyResult(false, false));
            await integration.QuiesceAsync(CreateCleanupContext(session, target), CancellationToken.None);
            Assert.Null(runtime.CacheLeases.TryBeginEviction(hash));
            await integration.QuiesceAsync(CreateCleanupContext(session, target), CancellationToken.None);
            Assert.Empty(runtime.CacheLeases.GetLeasedHashesSnapshot());
        }

        [Fact]
        public async Task Handler_close_keeps_the_installed_lease_with_the_janitor_until_collection_removal()
        {
            var hash = new string('A', 64);
            await using var persistedJanitor = new PersistedJanitorScenario();
            PairPenumbraSessionSnapshot? handedOff = null;
            var runtime = new PenumbraRuntimeHarness
            {
                OnRegisterJanitor = persistedJanitor.Janitor.Register,
                OnRelinquishCollection = collection =>
                {
                    handedOff = collection;
                    persistedJanitor.Janitor.RelinquishCollectionForCleanupRetry(collection);
                }
            };
            var integration = runtime.CreateIntegration();
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, 71);
            var desired = Snapshot();
            await ApplyMods(integration, CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths),
                CachedMaterial(hash), desired);

            var penumbraSession = TestTargetEffectAdmission.Penumbra(session);
            var installed = penumbraSession.Current;
            var collectionId = integration.CloseSessionAndRelinquishCollection(penumbraSession);
            Assert.NotNull(collectionId);
            Assert.Same(installed, handedOff);
            Assert.Equal($"cache/{hash}.mtrl", handedOff!.ModPaths["chara/body.mtrl"]);
            Assert.Null(penumbraSession.Current);
            Assert.Null(integration.CloseSessionAndRelinquishCollection(penumbraSession));
            penumbraSession.Dispose(); // The former owner can no longer release the transferred lease.
            Assert.Null(runtime.CacheLeases.TryBeginEviction(hash));
            persistedJanitor.Janitor.Unregister(collectionId.Value);
            Assert.Empty(runtime.CacheLeases.GetLeasedHashesSnapshot());
        }

        [Fact]
        public async Task Runtime_ending_after_IPC_acceptance_releases_both_retired_and_unpublished_states()
        {
            var runtime = new PenumbraRuntimeHarness();
            var integration = runtime.CreateIntegration();
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, 71);
            var desired = Snapshot();
            var context = CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths);
            await ApplyMods(integration, context, CachedMaterial(new string('A', 64)), desired);
            runtime.AfterReconcile = () =>
            {
                var oldRuntime = runtime.RuntimeSession;
                runtime.ReplaceRuntimeSession();
                integration.InvalidateRuntimeSession(TestTargetEffectAdmission.Penumbra(session), oldRuntime);
            };

            var result = await ApplyMods(integration, context, CachedMaterial(new string('B', 64)), desired);

            Assert.True(result.RequiresRetry);
            Assert.Null(TestTargetEffectAdmission.Penumbra(session).Current);
            Assert.Empty(runtime.CacheLeases.GetLeasedHashesSnapshot());
        }

        private static CharacterSyncSnapshot SnapshotWithFiles(string hash)
        {
            var builder = new CharacterSyncBuilder();
            builder.SetFiles(PairChangeType.ModdedPaths, ObjectKind.Player,
                [new FileReplacementData { Hash = hash, GamePaths = ["chara/body.mtrl"] }]);
            return builder.Build();
        }

        private static Dictionary<(string GamePath, string? Hash), string> CachedMaterial(string hash)
            => new() { [("chara/body.mtrl", hash)] = $"cache/{hash}.mtrl" };

        [Fact]
        public async Task
            First_mod_apply_creates_and_owns_one_collection_then_assigns_the_acknowledged_state_to_the_current_player()
        {
            var collectionId = Guid.NewGuid();
            var penumbra = new PenumbraRuntimeHarness(collectionId);
            var integration = penumbra.CreateIntegration();
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, 71);
            var paths = ModPaths(("chara/human/c0101/obj/body/b0001/texture/body.tex", "z:/mods/body.tex"),
                ("chara/equipment/e0001/model/c0101e0001_top.mdl", "z:/mods/top.mdl"));
            var desired = Snapshot("initial-manipulation");
            var context = CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths);

            var result = await ApplyMods(integration, context, paths, desired);

            Assert.Equal(IntegrationApplyDisposition.Applied, result.Disposition);
            Assert.Equal(IntegrationRedrawIntent.None, result.RedrawIntent);
            Assert.Equal([CollectionName], penumbra.CreatedCollectionNames);
            Assert.Equal([collectionId], penumbra.RegisteredCollections);
            Assert.True(penumbra.JanitorOwns(collectionId));
            Assert.Empty(penumbra.UnregisteredCollections);
            Assert.Empty(penumbra.ReleasedCollections);

            var mutation = Assert.Single(penumbra.Reconciliations);
            Assert.True(penumbra.IsCollectionCurrent(mutation.Handle));
            Assert.Equal(collectionId, mutation.State.CollectionId);
            Assert.Equal(target.ObjectIndex, mutation.State.ObjectIndex);
            Assert.True(mutation.State.UpdateState);
            Assert.True(mutation.State.AssignCollection);
            Assert.Equal("initial-manipulation", mutation.State.ManipulationData);
            Assert.Equal(ExpectedPaths(paths), mutation.State.ModPaths);

            var acknowledged = Assert.IsType<PairPenumbraSessionSnapshot>(
                TestTargetEffectAdmission.Penumbra(session).Current);
            Assert.Equal(collectionId, acknowledged.CollectionId);
            Assert.Same(mutation.Handle, acknowledged.Handle);
            Assert.Equal(target, acknowledged.Assignment);
            Assert.True(acknowledged.Matches(ExpectedPaths(paths), "initial-manipulation"));
        }

        [Fact]
        public async Task Assignment_retry_reuses_state_that_Penumbra_already_accepted_instead_of_rewriting_it()
        {
            var collectionId = Guid.NewGuid();
            var penumbra = new PenumbraRuntimeHarness(collectionId);
            penumbra.EnqueueReconcileResult(new PenumbraTemporaryCollectionApplyResult(true, false));
            penumbra.EnqueueReconcileResult(Acknowledged);
            var integration = penumbra.CreateIntegration();
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, 81);
            var paths = ModPaths(("chara/common/texture/decal_face/_decal_1.tex", "z:/mods/decal.tex"));
            var desired = Snapshot("accepted-state");
            var context = CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths);
            var first = await ApplyMods(integration, context, paths, desired);

            Assert.True(first.RequiresRetry);
            var afterPartialSuccess = Assert.IsType<PairPenumbraSessionSnapshot>(
                TestTargetEffectAdmission.Penumbra(session).Current);
            Assert.True(afterPartialSuccess.Matches(ExpectedPaths(paths), "accepted-state"));
            Assert.Null(afterPartialSuccess.Assignment);

            var second = await ApplyMods(integration, context, paths, desired);

            Assert.Equal(IntegrationApplyDisposition.Applied, second.Disposition);
            Assert.Single(penumbra.CreatedCollectionNames);
            Assert.Equal(2, penumbra.Reconciliations.Count);
            var initialWrite = penumbra.Reconciliations[0].State;
            var assignmentRetry = penumbra.Reconciliations[1].State;
            Assert.Equal(collectionId, initialWrite.CollectionId);
            Assert.True(initialWrite.UpdateState);
            Assert.True(initialWrite.AssignCollection);
            Assert.Equal(collectionId, assignmentRetry.CollectionId);
            Assert.False(assignmentRetry.UpdateState);
            Assert.True(assignmentRetry.AssignCollection);
            Assert.Equal(target.ObjectIndex, assignmentRetry.ObjectIndex);
            var converged = Assert.IsType<PairPenumbraSessionSnapshot>(TestTargetEffectAdmission.Penumbra(session).Current);
            Assert.Equal(target, converged.Assignment);
            Assert.True(converged.Matches(ExpectedPaths(paths), "accepted-state"));
        }

        [Fact]
        public async Task Reappearing_target_reassigns_the_retained_collection_without_recreating_or_rewriting_it()
        {
            var collectionId = Guid.NewGuid();
            var penumbra = new PenumbraRuntimeHarness(collectionId);
            var integration = penumbra.CreateIntegration();
            using var session = new TestTargetAuthority();
            var firstTarget = BeginTarget(session, 82, (nint)0x7180);
            var paths = ModPaths(("chara/equipment/e0001/model/c0101e0001_top.mdl", "z:/mods/retained.mdl"));
            var desired = Snapshot("retained-state");

            var first = await ApplyMods(integration,
                CreateApplyContext(session, firstTarget, desired, PairChangeType.ModdedPaths), paths, desired);
            Assert.Equal(IntegrationApplyDisposition.Applied, first.Disposition);

            var reappearedTarget = BeginTarget(session, 83, (nint)0x7190);
            var replay = await ApplyMods(integration,
                CreateApplyContext(session, reappearedTarget, desired, PairChangeType.ModdedPaths), paths, desired);

            Assert.Equal(IntegrationApplyDisposition.Applied, replay.Disposition);
            Assert.Single(penumbra.CreatedCollectionNames);
            Assert.Equal(2, penumbra.Reconciliations.Count);
            var rebind = penumbra.Reconciliations[1].State;
            Assert.Equal(collectionId, rebind.CollectionId);
            Assert.False(rebind.UpdateState);
            Assert.True(rebind.AssignCollection);
            Assert.Equal(reappearedTarget.ObjectIndex, rebind.ObjectIndex);
            var acknowledged = Assert.IsType<PairPenumbraSessionSnapshot>(
                TestTargetEffectAdmission.Penumbra(session).Current);
            Assert.Equal(reappearedTarget, acknowledged.Assignment);
            Assert.True(acknowledged.Matches(ExpectedPaths(paths), "retained-state"));
        }

        [Fact]
        public async Task
            Cancellation_after_collection_adoption_but_before_target_mutation_performs_no_Penumbra_mutation_and_retains_cleanup_ownership()
        {
            var collectionId = Guid.NewGuid();
            using var cancellation = new CancellationTokenSource();
            var penumbra = new PenumbraRuntimeHarness(collectionId) { BeforeFrameworkDispatch = cancellation.Cancel };
            var integration = penumbra.CreateIntegration();
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, 91);
            var desired = Snapshot();
            var context = CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths, cancellation.Token);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ApplyMods(integration, context,
                ModPaths(("chara/equipment/e0002/texture/v01_c0101e0002_top.tex", "z:/mods/cancelled.tex")), desired));

            Assert.Empty(penumbra.Reconciliations);
            Assert.True(penumbra.JanitorOwns(collectionId));
            Assert.Empty(penumbra.ReleasedCollections);
            var retained = Assert.IsType<PairPenumbraSessionSnapshot>(TestTargetEffectAdmission.Penumbra(session).Current);
            Assert.Equal(collectionId, retained.CollectionId);
            Assert.Null(retained.Assignment);
            Assert.Empty(retained.ModPaths);
        }

        [Fact]
        public async Task
            Target_replacement_before_framework_mutation_retries_without_mutating_the_replacement_or_losing_collection_ownership()
        {
            var collectionId = Guid.NewGuid();
            using var session = new TestTargetAuthority();
            var original = BeginTarget(session, 101);
            PairTarget replacement = default;
            var penumbra = new PenumbraRuntimeHarness(collectionId)
            {
                BeforeFrameworkDispatch = () =>
                {
                    replacement = BeginTarget(session, 102, (nint)0x7200, "replacement player");
                }
            };
            var integration = penumbra.CreateIntegration();
            var desired = Snapshot();
            var context = CreateApplyContext(session, original, desired, PairChangeType.ModdedPaths);

            var result = await ApplyMods(integration, context,
                ModPaths(("chara/equipment/e0003/model/c0101e0003_top.mdl", "z:/mods/replaced.mdl")), desired);

            Assert.True(result.RequiresRetry);
            Assert.True(replacement.IsValid);
            Assert.True(TestTargetEffectAdmission.IsCurrent(session, replacement.Lease));
            Assert.False(TestTargetEffectAdmission.IsCurrent(session, original.Lease));
            Assert.Empty(penumbra.Reconciliations);
            Assert.True(penumbra.JanitorOwns(collectionId));
            var retained = Assert.IsType<PairPenumbraSessionSnapshot>(TestTargetEffectAdmission.Penumbra(session).Current);
            Assert.Equal(collectionId, retained.CollectionId);
            Assert.Null(retained.Assignment);
            Assert.Empty(retained.ModPaths);
        }

        [Fact]
        public async Task Later_manipulation_checkpoint_preserves_the_mod_paths_already_acknowledged_for_the_collection()
        {
            var collectionId = Guid.NewGuid();
            var penumbra = new PenumbraRuntimeHarness(collectionId);
            var integration = penumbra.CreateIntegration();
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, 111);
            var paths = ModPaths(("chara/equipment/e0004/model/c0101e0004_top.mdl", "z:/mods/kept.mdl"),
                ("chara/equipment/e0004/texture/v01_c0101e0004_top.tex", "z:/mods/kept.tex"));
            var beforeGlamourer = Snapshot("before-glamourer");
            var initialContext = CreateApplyContext(session, target, beforeGlamourer, PairChangeType.ModdedPaths);
            var initial = await ApplyMods(integration, initialContext, paths, beforeGlamourer);
            Assert.Equal(IntegrationApplyDisposition.Applied, initial.Disposition);

            var afterGlamourer = Snapshot("after-glamourer");
            var manipulationContext = CreateApplyContext(session, target, afterGlamourer, PairChangeType.Manipulation);
            var manipulation = await integration.ApplyManipulationAsync(manipulationContext, CollectionName);

            Assert.Equal(IntegrationApplyDisposition.Applied, manipulation.Disposition);
            Assert.Equal(2, penumbra.Reconciliations.Count);
            var manipulationWrite = penumbra.Reconciliations[1].State;
            Assert.Equal(collectionId, manipulationWrite.CollectionId);
            Assert.False(manipulationWrite.AssignCollection);
            Assert.True(manipulationWrite.UpdateState);
            Assert.Equal("after-glamourer", manipulationWrite.ManipulationData);
            Assert.Equal(ExpectedPaths(paths), manipulationWrite.ModPaths);
            var acknowledged = Assert.IsType<PairPenumbraSessionSnapshot>(
                TestTargetEffectAdmission.Penumbra(session).Current);
            Assert.Equal(target, acknowledged.Assignment);
            Assert.True(acknowledged.Matches(ExpectedPaths(paths), "after-glamourer"));
        }

        [Fact]
        public async Task Manipulation_only_first_apply_creates_and_assigns_a_collection_with_empty_mod_paths()
        {
            var collectionId = Guid.NewGuid();
            var penumbra = new PenumbraRuntimeHarness(collectionId);
            var integration = penumbra.CreateIntegration();
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, 116);
            var desired = Snapshot("manipulation-only");

            var result = await integration.ApplyManipulationAsync(
                CreateApplyContext(session, target, desired, PairChangeType.Manipulation), CollectionName);

            Assert.Equal(IntegrationApplyDisposition.Applied, result.Disposition);
            Assert.Equal([CollectionName], penumbra.CreatedCollectionNames);
            Assert.Equal([collectionId], penumbra.RegisteredCollections);
            var mutation = Assert.Single(penumbra.Reconciliations);
            Assert.Equal(collectionId, mutation.State.CollectionId);
            Assert.Equal(target.ObjectIndex, mutation.State.ObjectIndex);
            Assert.True(mutation.State.UpdateState);
            Assert.True(mutation.State.AssignCollection);
            Assert.Empty(mutation.State.ModPaths);
            Assert.Equal("manipulation-only", mutation.State.ManipulationData);
            var acknowledged = Assert.IsType<PairPenumbraSessionSnapshot>(
                TestTargetEffectAdmission.Penumbra(session).Current);
            Assert.Equal(target, acknowledged.Assignment);
            Assert.Empty(acknowledged.ModPaths);
            Assert.Equal("manipulation-only", acknowledged.Manipulation);
            Assert.True(penumbra.JanitorOwns(collectionId));
        }

        [Fact]
        public async Task Manipulation_replay_reactivates_the_same_quiesced_collection_without_recreating_or_reassigning_it()
        {
            var collectionId = Guid.NewGuid();
            var penumbra = new PenumbraRuntimeHarness(collectionId);
            var integration = penumbra.CreateIntegration();
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, 117);
            var initial = Snapshot("before-pause");
            var initialResult = await integration.ApplyManipulationAsync(
                CreateApplyContext(session, target, initial, PairChangeType.Manipulation), CollectionName);
            Assert.Equal(IntegrationApplyDisposition.Applied, initialResult.Disposition);

            var quiesce = await integration.QuiesceAsync(CreateCleanupContext(session, target), CancellationToken.None);
            Assert.True(quiesce.Step.IsSuccessful);
            Assert.True(quiesce.ReleaseRequired);
            var empty = Assert.IsType<PairPenumbraSessionSnapshot>(TestTargetEffectAdmission.Penumbra(session).Current);
            Assert.True(empty.IsQuiesced);
            Assert.Empty(empty.ModPaths);
            Assert.Empty(empty.Manipulation);

            var replay = Snapshot("after-resume");
            var replayResult = await integration.ApplyManipulationAsync(
                CreateApplyContext(session, target, replay, PairChangeType.Manipulation), CollectionName);

            Assert.Equal(IntegrationApplyDisposition.Applied, replayResult.Disposition);
            Assert.Single(penumbra.CreatedCollectionNames);
            Assert.Equal(3, penumbra.Reconciliations.Count);
            var reactivation = penumbra.Reconciliations[2].State;
            Assert.Equal(collectionId, reactivation.CollectionId);
            Assert.True(reactivation.UpdateState);
            Assert.False(reactivation.AssignCollection);
            Assert.Empty(reactivation.ModPaths);
            Assert.Equal("after-resume", reactivation.ManipulationData);
            var active = Assert.IsType<PairPenumbraSessionSnapshot>(TestTargetEffectAdmission.Penumbra(session).Current);
            Assert.False(active.IsQuiesced);
            Assert.Equal(target, active.Assignment);
            Assert.Equal("after-resume", active.Manipulation);
            Assert.True(penumbra.JanitorOwns(collectionId));
        }

        [Fact]
        public async Task
            Runtime_session_invalidation_drops_only_the_exact_old_receipt_and_never_sends_its_collection_to_the_replacement_plugin()
        {
            var oldCollection = Guid.NewGuid();
            var replacementCollection = Guid.NewGuid();
            var penumbra = new PenumbraRuntimeHarness(oldCollection, replacementCollection);
            var integration = penumbra.CreateIntegration();
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, 121);
            var desired = Snapshot();
            var first = await ApplyMods(integration,
                CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths),
                ModPaths(("chara/equipment/e0005/model/c0101e0005_top.mdl", "z:/mods/old.mdl")), desired);
            Assert.Equal(IntegrationApplyDisposition.Applied, first.Disposition);
            var originalRuntimeSession = penumbra.RuntimeSession;

            Assert.False(integration.InvalidateRuntimeSession(TestTargetEffectAdmission.Penumbra(session),
                new PenumbraRuntimeSession()));
            var stillOwned = Assert.IsType<PairPenumbraSessionSnapshot>(TestTargetEffectAdmission.Penumbra(session).Current);
            Assert.Equal(oldCollection, stillOwned.CollectionId);

            Assert.True(integration.InvalidateRuntimeSession(TestTargetEffectAdmission.Penumbra(session),
                originalRuntimeSession));
            Assert.Null(TestTargetEffectAdmission.Penumbra(session).Current);
            Assert.Equal([oldCollection], penumbra.UnregisteredCollections);
            Assert.Empty(penumbra.ReleasedCollections);

            penumbra.ReplaceRuntimeSession();
            var replacementRuntimeSession = penumbra.RuntimeSession;
            var replay = await ApplyMods(integration,
                CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths),
                ModPaths(("chara/equipment/e0005/model/c0101e0005_top.mdl", "z:/mods/new.mdl")), desired);

            Assert.Equal(IntegrationApplyDisposition.Applied, replay.Disposition);
            Assert.Equal([oldCollection, replacementCollection], penumbra.RegisteredCollections);
            Assert.Equal(2, penumbra.Reconciliations.Count);
            Assert.True(penumbra.Reconciliations[0].Handle.BelongsTo(originalRuntimeSession));
            Assert.Equal(oldCollection, penumbra.Reconciliations[0].State.CollectionId);
            Assert.True(penumbra.Reconciliations[1].Handle.BelongsTo(replacementRuntimeSession));
            Assert.Equal(replacementCollection, penumbra.Reconciliations[1].State.CollectionId);
            Assert.True(penumbra.JanitorOwns(replacementCollection));
            Assert.False(penumbra.JanitorOwns(oldCollection));
        }

        [Fact]
        public async Task
            Pap_and_skeleton_filtering_finishes_before_collection_admission_and_only_accepted_mappings_reach_Penumbra()
        {
            var collectionId = Guid.NewGuid();
            var penumbra = new PenumbraRuntimeHarness(collectionId);
            var animationPolicy = new ControlledAnimationPolicy(mappings =>
            {
                var rejected = mappings.Keys.Where(static key => key.GamePath.Contains("rejected", StringComparison.Ordinal))
                    .ToArray();
                foreach (var key in rejected)
                {
                    mappings.Remove(key);
                }

                return rejected.Length;
            });
            var integration = penumbra.CreateIntegration();
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, 131);
            var desired = Snapshot();
            var paths = ModPaths(("chara/equipment/e0006/texture/v01_c0101e0006_top.tex", "z:/mods/ordinary.tex"),
                ("chara/action/accepted.pap", "z:/mods/accepted.pap"), ("chara/action/rejected.pap", "z:/mods/rejected.pap"),
                ("chara/human/c0101/skeleton/base/b0001/accepted.sklb", "z:/mods/accepted.sklb"),
                ("chara/human/c0101/skeleton/base/b0001/rejected.sklb", "z:/mods/rejected.sklb"));
            var apply = ApplyMods(integration, CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths),
                paths, desired, animationPolicy);

            await animationPolicy.FilterEntered.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(4, animationPolicy.ObservedMappings.Count);
            Assert.All(animationPolicy.ObservedMappings.Keys,
                static key => Assert.True(key.GamePath.EndsWith(".pap", StringComparison.OrdinalIgnoreCase) ||
                                          key.GamePath.EndsWith(".sklb", StringComparison.OrdinalIgnoreCase)));
            Assert.Empty(penumbra.CreatedCollectionNames);
            Assert.Empty(penumbra.RegisteredCollections);
            Assert.Empty(penumbra.Reconciliations);
            Assert.Equal(0, penumbra.FrameworkDispatchCalls);

            animationPolicy.CompleteFiltering();
            var result = await apply;

            Assert.Equal(IntegrationApplyDisposition.Applied, result.Disposition);
            Assert.Single(penumbra.CreatedCollectionNames);
            var mutation = Assert.Single(penumbra.Reconciliations);
            Assert.Equal(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["chara/equipment/e0006/texture/v01_c0101e0006_top.tex"] = "z:/mods/ordinary.tex",
                    ["chara/action/accepted.pap"] = "z:/mods/accepted.pap",
                    ["chara/human/c0101/skeleton/base/b0001/accepted.sklb"] = "z:/mods/accepted.sklb"
                }, mutation.State.ModPaths);
            Assert.DoesNotContain(mutation.State.ModPaths.Keys,
                static gamePath => gamePath.Contains("rejected", StringComparison.Ordinal));
        }

        [Fact]
        public async Task
            Cancellation_during_collection_creation_still_adopts_the_created_collection_before_cancellation_escapes()
        {
            var collectionId = Guid.NewGuid();
            var creation = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            var penumbra = new PenumbraRuntimeHarness { CreateCollectionAsync = _ => creation.Task };
            var integration = penumbra.CreateIntegration();
            using var session = new TestTargetAuthority();
            using var cancellation = new CancellationTokenSource();
            var target = BeginTarget(session, 141);
            var desired = Snapshot();
            var apply = ApplyMods(integration,
                CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths, cancellation.Token),
                ModPaths(("chara/equipment/e0007/model/c0101e0007_top.mdl", "z:/mods/in-flight.mdl")), desired);

            Assert.Equal([CollectionName], penumbra.CreatedCollectionNames);
            Assert.Empty(penumbra.RegisteredCollections);
            Assert.False(apply.IsCompleted);

            cancellation.Cancel();
            creation.SetResult(collectionId);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply);

            Assert.Equal([collectionId], penumbra.RegisteredCollections);
            Assert.True(penumbra.JanitorOwns(collectionId));
            Assert.Empty(penumbra.Reconciliations);
            Assert.Empty(penumbra.ReleasedCollections);
            var retained = Assert.IsType<PairPenumbraSessionSnapshot>(TestTargetEffectAdmission.Penumbra(session).Current);
            Assert.Equal(collectionId, retained.CollectionId);
            Assert.Null(retained.Assignment);
            Assert.Empty(retained.ModPaths);
        }

        [Fact]
        public async Task Target_lifetime_retirement_during_collection_creation_releases_the_unadopted_collection()
        {
            var collectionId = Guid.NewGuid();
            var creation = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            var penumbra = new PenumbraRuntimeHarness { CreateCollectionAsync = _ => creation.Task };
            var integration = penumbra.CreateIntegration();
            var session = new TestTargetAuthority();
            var target = BeginTarget(session, 151);
            var desired = Snapshot();
            var apply = ApplyMods(integration, CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths),
                ModPaths(("chara/equipment/e0008/model/c0101e0008_top.mdl", "z:/mods/retired.mdl")), desired);

            Assert.Equal([CollectionName], penumbra.CreatedCollectionNames);
            Assert.False(apply.IsCompleted);

            session.Dispose();
            creation.SetResult(collectionId);
            var result = await apply;

            Assert.True(result.RequiresRetry);
            Assert.Equal([collectionId], penumbra.RegisteredCollections);
            Assert.Equal([collectionId], penumbra.ReleasedCollections);
            Assert.Equal([collectionId], penumbra.UnregisteredCollections);
            Assert.False(penumbra.JanitorOwns(collectionId));
            Assert.Empty(penumbra.Reconciliations);
        }

        [Fact]
        public Task Unavailable_compensation_relinquishes_a_never_adopted_collection_to_persisted_janitor_retry()
        {
            return AssertFailedUnadoptedCompensationBecomesEligibleAsync(static (_, _) =>
                Task.FromResult(PenumbraRuntimeResult<PenumbraApiEc?>.Unavailable()));
        }

        [Fact]
        public Task Throwing_compensation_relinquishes_a_never_adopted_collection_to_persisted_janitor_retry()
        {
            return AssertFailedUnadoptedCompensationBecomesEligibleAsync(static (_, _) =>
                Task.FromException<PenumbraRuntimeResult<PenumbraApiEc?>>(
                    new InvalidOperationException("simulated compensation failure")));
        }

        [Fact]
        public async Task
            Active_collection_is_protected_from_stale_persisted_orphan_cleanup_until_ownership_is_relinquished()
        {
            var collectionId = Guid.NewGuid();
            await using var persistedJanitor = new PersistedJanitorScenario();
            var now = DateTime.UtcNow;

            persistedJanitor.Janitor.Register(collectionId);

            Assert.True(persistedJanitor.ContainsPersisted(collectionId));
            Assert.DoesNotContain(collectionId, persistedJanitor.Janitor.PrepareEligibleCleanupRetries(now));

            persistedJanitor.Janitor.RelinquishCollectionForCleanupRetry(PairPenumbraSessionSnapshot.Empty(
                new PenumbraTemporaryCollectionHandle(collectionId, new PenumbraRuntimeSession())));

            Assert.Contains(collectionId, persistedJanitor.Janitor.PrepareEligibleCleanupRetries(now));
        }

        private static async Task AssertFailedUnadoptedCompensationBecomesEligibleAsync(
            Func<PenumbraTemporaryCollectionHandle, Guid, Task<PenumbraRuntimeResult<PenumbraApiEc?>>> compensate)
        {
            var collectionId = Guid.NewGuid();
            var creation = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var persistedJanitor = new PersistedJanitorScenario();
            var penumbra = new PenumbraRuntimeHarness
            {
                CreateCollectionAsync = _ => creation.Task,
                ReleaseCollectionAsync = compensate,
                OnRegisterJanitor = persistedJanitor.Janitor.Register,
                OnUnregisterJanitor = persistedJanitor.Janitor.Unregister,
                OnRelinquishCollection = persistedJanitor.Janitor.RelinquishCollectionForCleanupRetry
            };
            var integration = penumbra.CreateIntegration();
            var session = new TestTargetAuthority();
            var target = BeginTarget(session, 161);
            var desired = Snapshot();
            var apply = ApplyMods(integration, CreateApplyContext(session, target, desired, PairChangeType.ModdedPaths),
                ModPaths(("chara/equipment/e0009/model/c0101e0009_top.mdl", "z:/mods/orphaned-before-adoption.mdl")),
                desired);

            Assert.False(apply.IsCompleted);
            session.Dispose();
            creation.SetResult(collectionId);

            var result = await apply;

            Assert.True(result.RequiresRetry);
            Assert.Equal([collectionId], penumbra.RegisteredCollections);
            Assert.Empty(penumbra.UnregisteredCollections);
            Assert.Empty(penumbra.ReleasedCollections);
            Assert.Equal([collectionId], penumbra.RelinquishedCollections);
            Assert.False(penumbra.JanitorOwns(collectionId));
            Assert.True(persistedJanitor.ContainsPersisted(collectionId));

            var now = DateTime.UtcNow;
            persistedJanitor.AgeForCleanupRetry(collectionId, now - TimeSpan.FromHours(13));
            Assert.Contains(collectionId, persistedJanitor.Janitor.PrepareEligibleCleanupRetries(now));
            Assert.True(await persistedJanitor.FlushAndReloadContainsAsync(collectionId));
        }

        private static readonly PenumbraTemporaryCollectionApplyResult Acknowledged = new(true, true);

        private static Task<IntegrationApplyResult> ApplyMods(PenumbraIntegration integration,
            PairApplyTargetContext context, IReadOnlyDictionary<(string GamePath, string? Hash), string> paths,
            CharacterSyncSnapshot desired, IPairAnimationPolicy? animationPolicy = null)
        {
            return integration.ApplyModStateAsync(context, paths, animationPolicy ?? UnexpectedAnimationPolicy.Instance,
                CollectionName);
        }

        private static PairTarget BeginTarget(TestTargetAuthority session, int objectIndex, nint? address = null,
            string? identity = null)
        {
            return new PairTarget(ObjectKind.Player, address ?? Address, objectIndex, identity ?? Identity,
                TestTargetEffectAdmission.BeginTarget(session, ObjectKind.Player));
        }

        private static PairApplyTargetContext CreateApplyContext(TestTargetAuthority session, PairTarget target,
            CharacterSyncSnapshot desired, PairChangeType selectedTypes, CancellationToken cancellationToken = default)
        {
            TestApplyTargetExecutor executor = (
                PairTarget candidate, Func<PairTarget, bool> action, CancellationToken token, out bool actionSucceeded) =>
            {
                token.ThrowIfCancellationRequested();
                if (candidate != target || !TestTargetEffectAdmission.IsCurrent(session, candidate.Lease))
                {
                    actionSucceeded = false;
                    return false;
                }

                actionSucceeded = action(candidate);
                return true;
            };
            return new PairApplyTargetContext(Guid.NewGuid(), desired, selectedTypes, target, cancellationToken,
                TestTargetEffectAdmission.For(session,
                    candidate => candidate == target && TestTargetEffectAdmission.IsCurrent(session, candidate.Lease),
                    executor), TestTargetEffectAdmission.Effects(session),
                penumbraSession: TestTargetEffectAdmission.Penumbra(session));
        }

        private static PairCleanupContext CreateCleanupContext(TestTargetAuthority session, PairTarget target)
        {
            var cleanupTarget = target;
            return new PairCleanupContext(Guid.NewGuid(), "quiesce apply scenario collection",
                PairCleanupMode.RevertAndRetainStructuralSources, cleanupTarget, TestTargetEffectAdmission.For(session,
                    isCleanupCurrent: (candidate, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        return ValueTask.FromResult(candidate == cleanupTarget &&
                                                    TestTargetEffectAdmission.IsCurrent(session, candidate.Lease));
                    }, executeCleanup: (candidate, action, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (candidate != cleanupTarget || !TestTargetEffectAdmission.IsCurrent(session, candidate.Lease))
                        {
                            return ValueTask.FromResult(false);
                        }

                        action(candidate);
                        return ValueTask.FromResult(true);
                    }), TestTargetEffectAdmission.Effects(session),
                penumbraSession: TestTargetEffectAdmission.Penumbra(session));
        }

        private static CharacterSyncSnapshot Snapshot(string? manipulation = null)
        {
            var builder = new CharacterSyncBuilder();
            if (manipulation is not null)
            {
                builder.SetString(PairChangeType.Manipulation, ObjectKind.Player, manipulation);
            }

            return builder.Build();
        }

        private static IReadOnlyDictionary<(string GamePath, string? Hash), string> ModPaths(
            params (string GamePath, string FilePath)[] paths)
        {
            return paths.ToDictionary(static path => (path.GamePath, Hash: (string?)null), static path => path.FilePath);
        }

        private static Dictionary<string, string> ExpectedPaths(
            IReadOnlyDictionary<(string GamePath, string? Hash), string> paths)
        {
            return paths.ToDictionary(static entry => entry.Key.GamePath, static entry => entry.Value,
                StringComparer.Ordinal);
        }

        private sealed record Reconciliation(
            Guid ApplicationId,
            PenumbraTemporaryCollectionHandle Handle,
            PenumbraTemporaryCollectionState State);

        private sealed class UnexpectedAnimationPolicy : IPairAnimationPolicy
        {
            public static UnexpectedAnimationPolicy Instance { get; } = new();

            public AnimationValidationSnapshotBuilder? LastSnapshotBuilder => null;

            public Task<int> StripIncompatiblePapAsync(CharacterSyncSnapshot desiredSnapshot,
                Dictionary<(string GamePath, string? Hash), string> papOnly, CancellationToken token)
            {
                throw new InvalidOperationException("This scenario did not supply animation mappings.");
            }

            public bool IsBlockedPapHash(string? hash)
            {
                return false;
            }

            public Task VerifyOutgoingPlayerAnimationBonesAsync(IReadOnlyList<SkeletonDefinition>? playerSkeletons,
                HashSet<FileReplacement> replacements, CancellationToken token)
            {
                return Task.CompletedTask;
            }
        }

        private sealed class ControlledAnimationPolicy(Func<Dictionary<(string GamePath, string? Hash), string>, int> filter)
            : IPairAnimationPolicy
        {
            private readonly TaskCompletionSource<bool> _filterEntered = new(
                TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> _continueFiltering = new(
                TaskCreationOptions.RunContinuationsAsynchronously);

            public Task FilterEntered => _filterEntered.Task;

            public IReadOnlyDictionary<(string GamePath, string? Hash), string> ObservedMappings { get; private set; } =
                new Dictionary<(string GamePath, string? Hash), string>();

            public AnimationValidationSnapshotBuilder? LastSnapshotBuilder => null;

            public async Task<int> StripIncompatiblePapAsync(CharacterSyncSnapshot desiredSnapshot,
                Dictionary<(string GamePath, string? Hash), string> papOnly, CancellationToken token)
            {
                ObservedMappings = new Dictionary<(string GamePath, string? Hash), string>(papOnly);
                _filterEntered.TrySetResult(true);
                await _continueFiltering.Task.WaitAsync(token);
                return filter(papOnly);
            }

            public void CompleteFiltering()
            {
                _continueFiltering.TrySetResult(true);
            }

            public bool IsBlockedPapHash(string? hash)
            {
                return false;
            }

            public Task VerifyOutgoingPlayerAnimationBonesAsync(IReadOnlyList<SkeletonDefinition>? playerSkeletons,
                HashSet<FileReplacement> replacements, CancellationToken token)
            {
                return Task.CompletedTask;
            }
        }

        private sealed class PenumbraRuntimeHarness : IPenumbraRealization
        {
            private readonly Queue<Guid> _createdIds;
            private readonly Queue<PenumbraTemporaryCollectionApplyResult> _reconcileResults = [];
            private readonly HashSet<Guid> _janitorCollections = [];
            public CacheLeaseRegistry CacheLeases { get; } = new();

            public PenumbraRuntimeHarness(params Guid[] createdIds)
            {
                _createdIds = new Queue<Guid>(createdIds);
            }

            public IpcConnectionState ConnectionState { get; set; } = IpcConnectionState.Available;

            public PenumbraRuntimeSession RuntimeSession { get; private set; } = new();

            public Action? BeforeFrameworkDispatch { get; init; }

            public Action? AfterReconcile { get; set; }

            public Func<string, Task<Guid>>? CreateCollectionAsync { get; init; }

            public Func<PenumbraTemporaryCollectionHandle, Guid, Task<PenumbraRuntimeResult<PenumbraApiEc?>>>?
                ReleaseCollectionAsync
            {
                get;
                init;
            }

            public Action<Guid>? OnRegisterJanitor { get; init; }

            public Action<Guid>? OnUnregisterJanitor { get; init; }

            public Action<PairPenumbraSessionSnapshot>? OnRelinquishCollection { get; init; }

            public int FrameworkDispatchCalls { get; private set; }

            public List<string> CreatedCollectionNames { get; } = [];

            public List<Guid> RegisteredCollections { get; } = [];

            public List<Guid> UnregisteredCollections { get; } = [];

            public List<Guid> ReleasedCollections { get; } = [];

            public List<Guid> RelinquishedCollections { get; } = [];

            public List<Reconciliation> Reconciliations { get; } = [];

            public void EnqueueReconcileResult(PenumbraTemporaryCollectionApplyResult result)
            {
                _reconcileResults.Enqueue(result);
            }

            public bool JanitorOwns(Guid collectionId)
            {
                return _janitorCollections.Contains(collectionId);
            }

            public PenumbraIntegration CreateIntegration()
            {
                return new PenumbraIntegration(new TestPenumbraCapture(), this, CacheLeases);
            }

            public bool IsCollectionCurrent(PenumbraTemporaryCollectionHandle handle)
            {
                return handle.BelongsTo(RuntimeSession) && RuntimeSession.IsActive;
            }

            public async Task<PenumbraRuntimeResult<PenumbraTemporaryCollectionHandle>> CreateTemporaryCollectionAsync(
                string collectionName)
            {
                CreatedCollectionNames.Add(collectionName);
                if (ConnectionState != IpcConnectionState.Available)
                {
                    return PenumbraRuntimeResult<PenumbraTemporaryCollectionHandle>.Unavailable();
                }

                var collectionId = CreateCollectionAsync is { } create ? await create(collectionName).ConfigureAwait(false) :
                    _createdIds.Count > 0 ? _createdIds.Dequeue() : Guid.NewGuid();
                return PenumbraRuntimeResult<PenumbraTemporaryCollectionHandle>.Success(
                    new PenumbraTemporaryCollectionHandle(collectionId, RuntimeSession));
            }

            public Task RunFrameworkTransactionAsync(Action action)
            {
                FrameworkDispatchCalls++;
                BeforeFrameworkDispatch?.Invoke();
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

                Reconciliations.Add(new Reconciliation(applicationId, handle, Copy(state)));
                AfterReconcile?.Invoke();
                return PenumbraRuntimeResult<PenumbraTemporaryCollectionApplyResult>.Success(_reconcileResults.Count > 0
                    ? _reconcileResults.Dequeue()
                    : Acknowledged);
            }

            public Task<PenumbraRuntimeResult<PenumbraApiEc?>> ReleaseAsync(PenumbraTemporaryCollectionHandle handle,
                Guid applicationId)
            {
                if (ReleaseCollectionAsync is { } release)
                {
                    return release(handle, applicationId);
                }

                if (!IsCollectionCurrent(handle))
                {
                    return Task.FromResult(PenumbraRuntimeResult<PenumbraApiEc?>.SessionEnded());
                }

                if (ConnectionState != IpcConnectionState.Available)
                {
                    return Task.FromResult(PenumbraRuntimeResult<PenumbraApiEc?>.Unavailable());
                }

                ReleasedCollections.Add(handle.CollectionId);
                return Task.FromResult(PenumbraRuntimeResult<PenumbraApiEc?>.Success(PenumbraApiEc.Success));
            }

            public void ReplaceRuntimeSession()
            {
                RuntimeSession.Invalidate();
                RuntimeSession = new PenumbraRuntimeSession();
            }

            public void RegisterJanitor(Guid collectionId)
            {
                if (!_janitorCollections.Add(collectionId))
                {
                    throw new InvalidOperationException("The scenario attempted to register the same collection twice.");
                }

                RegisteredCollections.Add(collectionId);
                OnRegisterJanitor?.Invoke(collectionId);
            }

            public void UnregisterJanitor(Guid collectionId)
            {
                if (!_janitorCollections.Remove(collectionId))
                {
                    throw new InvalidOperationException("The scenario attempted to unregister a collection it did not own.");
                }

                UnregisteredCollections.Add(collectionId);
                OnUnregisterJanitor?.Invoke(collectionId);
            }

            public void RelinquishJanitor(PairPenumbraSessionSnapshot collection)
            {
                var collectionId = collection.CollectionId;
                if (!_janitorCollections.Remove(collectionId))
                {
                    throw new InvalidOperationException("The scenario attempted to relinquish a collection it did not own.");
                }

                RelinquishedCollections.Add(collectionId);
                if (OnRelinquishCollection is { } relinquish)
                    relinquish(collection);
                else
                    collection.ModState.Dispose();
            }

            private static PenumbraTemporaryCollectionState Copy(PenumbraTemporaryCollectionState state)
            {
                return state with { ModPaths = new Dictionary<string, string>(state.ModPaths, StringComparer.Ordinal) };
            }
        }

        private sealed class PersistedJanitorScenario : IAsyncDisposable
        {
            private readonly string _root;
            private readonly LightlessConfigService _lightlessConfig;
            private readonly TempCollectionConfigService _tempCollectionConfig;
            private readonly ConfigurationSaveService _saveService;
            private bool _saveStopped;

            public PersistedJanitorScenario()
            {
                _root = Path.Combine(Path.GetTempPath(), "lightless-penumbra-janitor-tests", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(_root);
                _lightlessConfig = new LightlessConfigService(_root);
                _tempCollectionConfig = new TempCollectionConfigService(_root);
                var mediator = new LightlessMediator(NullLogger<LightlessMediator>.Instance,
                    new PerformanceCollectorService(NullLogger<PerformanceCollectorService>.Instance, _lightlessConfig),
                    _lightlessConfig);
                Janitor = new PenumbraTempCollectionJanitor(NullLogger<PenumbraTempCollectionJanitor>.Instance, mediator,
                    null!, _tempCollectionConfig);
                _saveService = new ConfigurationSaveService(NullLogger<ConfigurationSaveService>.Instance,
                    [(IConfigService<ILightlessConfiguration>)_tempCollectionConfig]);
                _saveService.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
            }

            public PenumbraTempCollectionJanitor Janitor { get; }

            public bool ContainsPersisted(Guid collectionId)
            {
                return _tempCollectionConfig.Current.OrphanableTempCollectionEntries.Any(entry => entry.Id == collectionId);
            }

            public void AgeForCleanupRetry(Guid collectionId, DateTime lastSeenAtUtc)
            {
                var entry = Assert.Single(_tempCollectionConfig.Current.OrphanableTempCollectionEntries,
                    candidate => candidate.Id == collectionId);
                entry.LastSeenAtUtc = lastSeenAtUtc;
                _tempCollectionConfig.Save();
            }

            public async Task<bool> FlushAndReloadContainsAsync(Guid collectionId)
            {
                await StopSaveServiceAsync();
                using var reloaded = new TempCollectionConfigService(_root);
                return reloaded.Current.OrphanableTempCollectionEntries.Any(entry => entry.Id == collectionId);
            }

            public async ValueTask DisposeAsync()
            {
                Janitor.Dispose();
                await StopSaveServiceAsync();
                _tempCollectionConfig.Dispose();
                _lightlessConfig.Dispose();
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, true);
                }
            }

            private async Task StopSaveServiceAsync()
            {
                if (_saveStopped)
                {
                    return;
                }

                _saveStopped = true;
                await _saveService.StopAsync(CancellationToken.None);
            }
        }
    }
}
