using LightlessSync.Interop.Ipc.Framework;
using System.Collections.Concurrent;

namespace LightlessSync.Tests
{
    public sealed class PenumbraReadinessEventScenarioTests
    {
        [Fact]
        public void Operations_are_owned_by_one_active_runtime_session()
        {
            var available = true;
            using var lifetime = new PenumbraRuntimeLifetime(() => available);

            lifetime.ObserveAvailable();
            lifetime.ObserveAvailable();
            var initialSession = Assert.IsType<PenumbraRuntimeSession>(lifetime.Current);

            var current = lifetime.Execute(static _ => "current");
            available = false;
            var unavailable = lifetime.Execute(static _ => "unavailable");
            PenumbraRuntimeSession? disposedSession = null;
            lifetime.Invalidate(session => disposedSession = session);

            var operationCalls = 0;
            var inactive = lifetime.Execute(initialSession, _ =>
            {
                operationCalls++;
                return "stale";
            });

            PenumbraRuntimeSession? replacementSession = null;
            lifetime.Initialize(session => replacementSession = session);
            var replaced = lifetime.Execute(initialSession, _ =>
            {
                operationCalls++;
                return "stale";
            });

            Assert.True(current.Completed);
            Assert.Equal("current", current.Value);
            Assert.Equal(PenumbraRuntimeOperationStatus.Unavailable, unavailable.Status);
            Assert.Equal(PenumbraRuntimeOperationStatus.SessionEnded, inactive.Status);
            Assert.Equal(PenumbraRuntimeOperationStatus.SessionEnded, replaced.Status);
            Assert.Same(replacementSession, lifetime.Current);
            Assert.Same(initialSession, disposedSession);
            Assert.False(initialSession.IsActive);
            Assert.True(replacementSession!.IsActive);
            Assert.Equal(0, operationCalls);
        }

        [Fact]
        public async Task Lifecycle_callbacks_are_ordered_and_owner_disposal_fences_late_callbacks()
        {
            var events = new ConcurrentQueue<(string Event, PenumbraRuntimeSession Session)>();
            using var callbackEntered = new ManualResetEventSlim();
            using var releaseCallback = new ManualResetEventSlim();
            var lifetime = new PenumbraRuntimeLifetime(static () => true);
            PenumbraRuntimeSession? inactiveSession = new();
            lifetime.Invalidate(session => inactiveSession = session);

            var initialize = Task.Run(() => lifetime.Initialize(session =>
            {
                events.Enqueue(("initialized", session));
                callbackEntered.Set();
                releaseCallback.Wait();
            }));
            Assert.True(callbackEntered.Wait(TimeSpan.FromSeconds(5)));

            var invalidate = Task.Run(() => lifetime.Invalidate(session => events.Enqueue(("disposed", session!))));
            releaseCallback.Set();
            await Task.WhenAll(initialize, invalidate).WaitAsync(TimeSpan.FromSeconds(5));

            lifetime.Dispose();
            lifetime.Initialize(session => events.Enqueue(("late initialized", session)));
            lifetime.Invalidate(session => events.Enqueue(("late disposed", session!)));
            var operationCalls = 0;
            var disposed = lifetime.Execute(_ => ++operationCalls);

            var ordered = events.ToArray();
            Assert.Equal(["initialized", "disposed"], ordered.Select(static item => item.Event));
            Assert.Same(ordered[0].Session, ordered[1].Session);
            Assert.Null(inactiveSession);
            Assert.Equal(PenumbraRuntimeOperationStatus.SessionEnded, disposed.Status);
            Assert.Equal(0, operationCalls);
        }

        [Fact]
        public async Task Invalidation_waits_for_admitted_work_and_rejects_late_work()
        {
            using var admitted = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var session = new PenumbraRuntimeSession();
            var work = Task.Run(() => session.TryRun(() =>
            {
                admitted.Set();
                release.Wait();
            }));
            Assert.True(admitted.Wait(TimeSpan.FromSeconds(5)));

            var invalidation = Task.Run(session.Invalidate);
            Assert.False(invalidation.IsCompleted);
            release.Set();
            await Task.WhenAll(work, invalidation).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(await work);
            Assert.False(session.TryRun(static () => { }));
        }
    }
}