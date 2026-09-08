using LightlessSync.Utils;
using System.Collections.Concurrent;

namespace LightlessSync.Tests
{
    public sealed class RuntimeScopeShutdownScenarioTests
    {
        [Fact]
        public async Task Repeated_shutdown_waits_for_one_teardown_without_disposing_the_scope_twice()
        {
            var drainStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disposeCount = 0;
            var scope = new TestScope("full");
            var lifecycle = new RuntimeScopeLifecycle<TestScope>(async detached =>
            {
                Assert.Same(scope, detached);
                Interlocked.Increment(ref disposeCount);
                drainStarted.TrySetResult();
                await allowDrain.Task.ConfigureAwait(false);
            });

            await PublishAsync(lifecycle, RuntimeScopeKind.Full, scope);

            var first = lifecycle.BeginShutdown(false);
            await drainStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = lifecycle.BeginShutdown(false);

            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);

            allowDrain.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, Volatile.Read(ref disposeCount));
        }

        [Fact]
        public async Task Consecutive_relogin_launches_publish_only_after_the_previous_scope_is_disposed()
        {
            const int transitions = 3;
            var teardownStarted = Enumerable.Range(0, transitions)
                .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                .ToArray();
            var allowTeardown = Enumerable.Range(0, transitions)
                .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                .ToArray();
            var events = new ConcurrentQueue<string>();
            var lifecycle = new RuntimeScopeLifecycle<TestScope>(async detached =>
            {
                var generation = int.Parse(detached.Name, System.Globalization.CultureInfo.InvariantCulture);
                teardownStarted[generation].TrySetResult();
                await allowTeardown[generation].Task.ConfigureAwait(false);
                events.Enqueue($"disposed {generation}");
            });

            await PublishAsync(lifecycle, RuntimeScopeKind.Full, new TestScope("0"));
            for (var generation = 1; generation <= transitions; generation++)
            {
                var previousGeneration = generation - 1;
                var nextScope = new TestScope(generation.ToString(System.Globalization.CultureInfo.InvariantCulture));
                var shutdown = lifecycle.BeginShutdown(false);
                await teardownStarted[previousGeneration].Task.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.True(lifecycle.TryStartLaunch(RuntimeScopeKind.Full, context =>
                {
                    events.Enqueue($"launched {generation}");
                    Assert.True(lifecycle.TryPublish(context, nextScope));
                    return Task.CompletedTask;
                }, out var reloginLaunch));
                Assert.False(lifecycle.TryUseCurrent(static _ => { }));

                allowTeardown[previousGeneration].TrySetResult();
                await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
                await reloginLaunch.WaitAsync(TimeSpan.FromSeconds(5));

                TestScope? published = null;
                Assert.True(lifecycle.TryUseCurrent(current => published = current));
                Assert.Same(nextScope, published);
            }

            Assert.Equal([
                "disposed 0", "launched 1",
                "disposed 1", "launched 2",
                "disposed 2", "launched 3"
            ], events);
        }

        [Fact]
        public async Task Valid_setup_request_upgrades_a_published_ui_only_scope_after_disposal()
        {
            var uiScope = new TestScope("ui");
            var fullScope = new TestScope("full");
            var disposed = new List<TestScope>();
            var lifecycle = new RuntimeScopeLifecycle<TestScope>(scope =>
            {
                disposed.Add(scope);
                return Task.CompletedTask;
            });

            await PublishAsync(lifecycle, RuntimeScopeKind.UiOnly, uiScope);

            Assert.True(lifecycle.TryStartLaunch(RuntimeScopeKind.Full, context =>
            {
                Assert.True(lifecycle.TryPublish(context, fullScope));
                return Task.CompletedTask;
            }, out var upgrade));
            await upgrade.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal([uiScope], disposed);
            TestScope? published = null;
            Assert.True(lifecycle.TryUseCurrent(current => published = current));
            Assert.Same(fullScope, published);
        }

        [Fact]
        public async Task Failed_recoverable_transition_is_reported_once_and_does_not_poison_a_later_launch()
        {
            var firstScope = new TestScope("first");
            var secondScope = new TestScope("second");
            var shutdownAttempts = 0;
            var lifecycle = new RuntimeScopeLifecycle<TestScope>(_ =>
            {
                if (Interlocked.Increment(ref shutdownAttempts) == 1)
                {
                    throw new InvalidOperationException("first teardown failed");
                }

                return Task.CompletedTask;
            });

            await PublishAsync(lifecycle, RuntimeScopeKind.Full, firstScope);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                lifecycle.BeginShutdown(false).WaitAsync(TimeSpan.FromSeconds(5)));

            await PublishAsync(lifecycle, RuntimeScopeKind.Full, secondScope);
            TestScope? published = null;
            Assert.True(lifecycle.TryUseCurrent(current => published = current));
            Assert.Same(secondScope, published);

            await lifecycle.BeginShutdown(false).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, Volatile.Read(ref shutdownAttempts));
        }

        [Fact]
        public async Task Blocked_outbound_work_is_joined_and_new_work_is_rejected_after_shutdown_admission_closes()
        {
            using var tracker = new RuntimeScopeWorkTracker();
            var workStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowWorkToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Assert.True(tracker.TryRun(async token =>
            {
                workStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token)
                    .ContinueWith(_ => cancellationObserved.TrySetResult(), CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)
                    .ConfigureAwait(false);
                await allowWorkToFinish.Task.ConfigureAwait(false);
            }, out _));
            await workStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var shutdown = tracker.ShutdownAsync();
            await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(shutdown.IsCompleted);
            Assert.False(tracker.TryRun(_ => Task.CompletedTask, out _));

            allowWorkToFinish.TrySetResult();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task Dispose_preserves_shutdown_failures_and_still_closes_and_finalizes_the_tracker()
        {
            var tracker = new RuntimeScopeWorkTracker();
            var workStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancellationFailure = new InvalidOperationException("cancellation callback failed");
            var workFailure = new InvalidOperationException("tracked work failed");

            Assert.True(tracker.TryRun(async token =>
            {
                using var registration = token.Register(() => throw cancellationFailure);
                workStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw workFailure;
                }
            }, out _));
            await workStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var observed = await Task.Run(() => Record.Exception(tracker.Dispose)).WaitAsync(TimeSpan.FromSeconds(5));
            var aggregate = Assert.IsType<AggregateException>(observed).Flatten();

            Assert.Contains(cancellationFailure, aggregate.InnerExceptions);
            Assert.Contains(workFailure, aggregate.InnerExceptions);
            Assert.True(tracker.IsClosed);
            tracker.Dispose();
            Assert.False(tracker.TryRun(_ => Task.CompletedTask, out _));
        }

        [Fact]
        public async Task Participants_close_together_and_failure_does_not_skip_peer_drain_or_scope_disposal()
        {
            using var framework = new SingleThreadFrameworkPump();
            var participants = new ShutdownParticipants();
            var expectedFailure = new InvalidOperationException("participant drain failed");
            var peerDrainStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowPeerDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            participants.Register(() => Task.FromException(expectedFailure));
            participants.Register(async () =>
            {
                peerDrainStarted.TrySetResult();
                await allowPeerDrain.Task.ConfigureAwait(false);
            });

            var disposeThread = 0;
            var scope = new CallbackDisposable(() => disposeThread = Environment.CurrentManagedThreadId);
            var shutdown = ShutdownSequence.RunAsync(participants.ShutdownAsync, () => framework.InvokeAsync(scope.Dispose));
            Assert.True(peerDrainStarted.Task.IsCompleted);
            Assert.False(shutdown.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref disposeThread));

            allowPeerDrain.TrySetResult();
            var observed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                shutdown.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.Same(expectedFailure, observed);
            Assert.Equal(framework.ThreadId, disposeThread);
        }

        [Fact]
        public async Task Terminal_shutdown_rejects_every_later_launch()
        {
            var lifecycle = new RuntimeScopeLifecycle<TestScope>(_ => Task.CompletedTask);
            await PublishAsync(lifecycle, RuntimeScopeKind.Full, new TestScope("full"));

            await lifecycle.BeginShutdown(true);
            Assert.False(lifecycle.TryStartLaunch(RuntimeScopeKind.Full, _ => Task.CompletedTask, out _));
        }

        [Fact]
        public async Task Shutdown_sequence_reports_every_failure_without_skipping_later_cleanup()
        {
            var shutdowns = new ShutdownParticipants();
            var firstParticipantFailure = new InvalidOperationException("first participant drain failed");
            var stopFailure = new InvalidOperationException("host stop failed");
            var secondParticipantFailure = new InvalidOperationException("second participant drain failed");
            var disposalFailure = new InvalidOperationException("host disposal failed");
            var participantCalls = 0;

            shutdowns.Register(() =>
            {
                participantCalls++;
                return Task.FromException(firstParticipantFailure);
            });
            shutdowns.Register(() =>
            {
                participantCalls++;
                return Task.FromException(secondParticipantFailure);
            });

            var observed = await Assert.ThrowsAsync<AggregateException>(() =>
                ShutdownSequence.RunAsync(() => Task.FromException(stopFailure), shutdowns.ShutdownAsync,
                    () => Task.FromException(disposalFailure)));
            var failures = observed.Flatten().InnerExceptions;

            Assert.Equal(2, participantCalls);
            Assert.Contains(stopFailure, failures);
            Assert.Contains(firstParticipantFailure, failures);
            Assert.Contains(secondParticipantFailure, failures);
            Assert.Contains(disposalFailure, failures);
        }

        private static async Task PublishAsync(RuntimeScopeLifecycle<TestScope> lifecycle, RuntimeScopeKind kind,
            TestScope scope)
        {
            Assert.True(lifecycle.TryStartLaunch(kind, context =>
            {
                Assert.True(lifecycle.TryPublish(context, scope));
                return Task.CompletedTask;
            }, out var launch));
            await launch.WaitAsync(TimeSpan.FromSeconds(5));
        }

        private sealed record TestScope(string Name);

        private sealed class CallbackDisposable(Action callback) : IDisposable
        {
            public void Dispose()
            {
                callback();
            }
        }
    }

    internal sealed class SingleThreadFrameworkPump : IDisposable
    {
        private readonly BlockingCollection<Action> _queue = [];
        private readonly Thread _thread;

        public SingleThreadFrameworkPump()
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _thread = new Thread(() =>
            {
                ThreadId = Environment.CurrentManagedThreadId;
                started.TrySetResult();
                foreach (var action in _queue.GetConsumingEnumerable())
                {
                    action();
                }
            }) { IsBackground = true, Name = "ShutdownScenario.Framework" };
            _thread.Start();
            started.Task.GetAwaiter().GetResult();
        }

        public int ThreadId { get; private set; }

        public Task InvokeAsync(Action action)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add(() =>
            {
                try
                {
                    action();
                    completion.TrySetResult();
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            });
            return completion.Task;
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            if (!_thread.Join(TimeSpan.FromSeconds(5)))
            {
                throw new InvalidOperationException("Framework scenario pump did not stop.");
            }

            _queue.Dispose();
        }
    }
}