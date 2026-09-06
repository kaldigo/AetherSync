using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Interop.Ipc.Penumbra;
using LightlessSync.PlayerData.Integrations;
using System.Collections.Immutable;

namespace LightlessSync.Tests
{
    public sealed class PairPenumbraSessionScenarioTests
    {
        [Fact]
        public async Task Replacing_owned_paths_keeps_shared_files_pinned_and_stale_cleanup_cannot_release_them()
        {
            var registry = new CacheLeaseRegistry();
            var firstHash = new string('A', 64);
            var sharedHash = new string('B', 64);
            var nextHash = new string('C', 64);
            using var session = new PairPenumbraSession();
            var runtime = new PenumbraRuntimeSession();
            var collection = Adopt(session, runtime);
            var first = new PenumbraModState(
                ImmutableDictionary<string, string>.Empty.Add("chara/first.mtrl", $"cache/{firstHash}.mtrl")
                    .Add("chara/shared.tex", $"cache/{sharedHash}.tex"),
                await registry.AcquireAsync([firstHash, sharedHash]));
            Assert.True(session.TryAcknowledgeState(collection, first, string.Empty, 0));
            var stale = Current(session);
            var next = new PenumbraModState(
                ImmutableDictionary<string, string>.Empty.Add("chara/next.mtrl", $"cache/{nextHash}.mtrl")
                    .Add("chara/shared.tex", $"cache/{sharedHash}.tex"),
                await registry.AcquireAsync([nextHash, sharedHash]));
            Assert.True(session.TryAcknowledgeState(stale, next, string.Empty, 0));

            Assert.Same(next, Current(session).ModState);
            using var eviction = registry.TryBeginEviction(firstHash);
            Assert.NotNull(eviction);
            Assert.Null(registry.TryBeginEviction(sharedHash));
            Assert.Null(session.CommitQuiesced(stale, Guid.NewGuid()));
            Assert.Null(session.InvalidateRuntimeSession(new PenumbraRuntimeSession()));
            Assert.Null(registry.TryBeginEviction(nextHash));
            Assert.Null(registry.TryBeginEviction(sharedHash));

            session.InvalidateRuntimeSession(runtime);
            Assert.Empty(registry.GetLeasedHashesSnapshot());
        }

        [Fact]
        public void Admission_is_runtime_session_fenced_and_disposal_is_terminal()
        {
            var session = new PairPenumbraSession();
            var endedRuntime = new PenumbraRuntimeSession();
            endedRuntime.Invalidate();
            Assert.False(
                session.TryAdoptJanitorOwnedCollection(new PenumbraTemporaryCollectionHandle(Guid.NewGuid(), endedRuntime)));

            var runtime = new PenumbraRuntimeSession();
            var current = Adopt(session, runtime);
            Assert.False(
                session.TryAdoptJanitorOwnedCollection(new PenumbraTemporaryCollectionHandle(Guid.NewGuid(), runtime)));

            session.Dispose();

            Assert.Null(session.Current);
            Assert.False(
                session.TryAdoptJanitorOwnedCollection(new PenumbraTemporaryCollectionHandle(Guid.NewGuid(), runtime)));
            Assert.False(session.TryAcknowledgeState(current, new Dictionary<string, string>(), string.Empty, -1));
        }

        [Fact]
        public void Acknowledged_state_is_immutable_and_assignment_is_incarnation_specific()
        {
            using var session = new PairPenumbraSession();
            var collection = Adopt(session, new PenumbraRuntimeSession());
            var paths = new Dictionary<string, string>
            {
                ["chara/body.mdl"] = "/managed/body.mdl", ["chara/body.tex"] = "/managed/body.tex"
            };

            Assert.True(session.TryAcknowledgeState(collection, paths, "manipulation", 8192));
            paths["chara/body.mdl"] = "/mutated/after/ack.mdl";

            var state = Current(session);
            Assert.Null(state.Assignment);
            Assert.True(state.Matches(
                new Dictionary<string, string>
                {
                    ["chara/body.mdl"] = "/managed/body.mdl", ["chara/body.tex"] = "/managed/body.tex"
                }, "manipulation"));
            Assert.Equal(8192, state.DiagnosticBytes);

            var handler = Guid.NewGuid();
            var target = Target(handler, 1, 12);
            Assert.True(session.TryConfirmAssignment(collection, target));

            state = Current(session);
            Assert.True(state.IsAssignedTo(target));
            Assert.False(state.IsAssignedTo(Target(handler, 2, 12)));
            Assert.False(session.TryAcknowledgeState(
                collection with
                {
                    Handle = new PenumbraTemporaryCollectionHandle(Guid.NewGuid(), new PenumbraRuntimeSession())
                }, new Dictionary<string, string>(), string.Empty, -1));
        }

        [Fact]
        public void Prepared_immutable_state_is_adopted_without_an_apply_time_copy()
        {
            using var session = new PairPenumbraSession();
            var collection = Adopt(session, new PenumbraRuntimeSession());
            var paths = ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal)
                .Add("chara/body.mdl", "/managed/body.mdl");

            Assert.True(session.TryAcknowledgeState(collection, paths, "manipulation", 8192));
            Assert.Same(paths, Current(session).ModPaths);
        }

        [Fact]
        public void Cleanup_commits_are_snapshot_and_owner_fenced()
        {
            using var session = new PairPenumbraSession();
            var stale = Adopt(session, new PenumbraRuntimeSession());
            Assert.True(session.TryAcknowledgeState(stale,
                new Dictionary<string, string> { ["chara/current.tex"] = "/managed/current.tex" }, "current", 100));
            Assert.Null(session.CommitQuiesced(stale, Guid.NewGuid()));

            var firstOwner = Guid.NewGuid();
            var quiesced = Assert.IsType<PairPenumbraSessionSnapshot>(session.CommitQuiesced(Current(session), firstOwner));
            Assert.True(quiesced.IsQuiesced);
            Assert.Empty(quiesced.ModPaths);
            Assert.Equal(-1, quiesced.DiagnosticBytes);
            Assert.Null(session.CommitReleased(quiesced, Guid.NewGuid()));

            var finalOwner = Guid.NewGuid();
            var transferred = Assert.IsType<PairPenumbraSessionSnapshot>(session.CommitQuiesced(quiesced, finalOwner));
            Assert.Null(session.CommitReleased(transferred, firstOwner));
            Assert.Equal(transferred.CollectionId, session.CommitReleased(transferred, finalOwner));
            Assert.Null(session.Current);
        }

        [Fact]
        public void Reactivation_and_collection_id_reuse_fence_old_cleanup_work()
        {
            using var session = new PairPenumbraSession();
            var collectionId = Guid.NewGuid();
            var firstRuntime = new PenumbraRuntimeSession();
            var first = Adopt(session, firstRuntime, collectionId);
            var owner = Guid.NewGuid();
            var quiesced = Assert.IsType<PairPenumbraSessionSnapshot>(session.CommitQuiesced(first, owner));

            Assert.True(session.TryAcknowledgeState(first,
                new Dictionary<string, string> { ["chara/new.mdl"] = "/managed/new.mdl" }, "new", 256));
            Assert.Null(session.CommitReleased(quiesced, owner));
            Assert.False(Current(session).IsQuiesced);

            Assert.Equal(collectionId, session.InvalidateRuntimeSession(firstRuntime));
            var secondRuntime = new PenumbraRuntimeSession();
            var second = Adopt(session, secondRuntime, collectionId);
            Assert.False(session.TryAcknowledgeState(first, new Dictionary<string, string>(), "late", -1));
            Assert.Null(session.InvalidateRuntimeSession(firstRuntime));
            Assert.Same(second, session.Current);
        }

        [Fact]
        public async Task State_acknowledgement_wins_a_race_with_its_earlier_cleanup_snapshot()
        {
            for (var attempt = 0; attempt < 16; attempt++)
            {
                using var session = new PairPenumbraSession();
                var collection = Adopt(session, new PenumbraRuntimeSession());
                using var start = new ManualResetEventSlim();
                var cleanup = Task.Run(() =>
                {
                    start.Wait();
                    return session.CommitQuiesced(collection, Guid.NewGuid());
                });
                var apply = Task.Run(() =>
                {
                    start.Wait();
                    return session.TryAcknowledgeState(collection,
                        new Dictionary<string, string> { ["chara/latest.tex"] = "/managed/latest.tex" }, "latest", 4096);
                });

                start.Set();
                await Task.WhenAll(cleanup, apply);

                var current = Current(session);
                Assert.False(current.IsQuiesced);
                Assert.True(current.Matches(current.ModPaths, "latest"));
                Assert.Equal(4096, current.DiagnosticBytes);
            }
        }

        [Fact]
        public async Task Runtime_invalidation_and_collection_adoption_are_linearized()
        {
            for (var attempt = 0; attempt < 64; attempt++)
            {
                using var session = new PairPenumbraSession();
                var runtime = new PenumbraRuntimeSession();
                var handle = new PenumbraTemporaryCollectionHandle(Guid.NewGuid(), runtime);
                using var start = new ManualResetEventSlim();
                var adoption = Task.Run(() =>
                {
                    start.Wait();
                    return session.TryAdoptJanitorOwnedCollection(handle);
                });
                var invalidation = Task.Run(() =>
                {
                    start.Wait();
                    runtime.Invalidate();
                    return session.InvalidateRuntimeSession(runtime);
                });

                start.Set();
                await Task.WhenAll(adoption, invalidation);

                Assert.Null(session.Current);
            }
        }

        private static PairPenumbraSessionSnapshot Adopt(PairPenumbraSession session, PenumbraRuntimeSession runtimeSession,
            Guid? id = null)
        {
            Assert.True(session.TryAdoptJanitorOwnedCollection(
                new PenumbraTemporaryCollectionHandle(id ?? Guid.NewGuid(), runtimeSession)));
            return Current(session);
        }

        private static PairPenumbraSessionSnapshot Current(PairPenumbraSession session)
        {
            return Assert.IsType<PairPenumbraSessionSnapshot>(session.Current);
        }

        private static PairTarget Target(Guid handler, long incarnation, int objectIndex)
        {
            return new PairTarget(ObjectKind.Player, (nint)0x1234, objectIndex, "test",
                new PairTargetIncarnationLease(handler, ObjectKind.Player, incarnation));
        }
    }
}
