using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LightlessSync.API.Data;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace LightlessSync.Tests
{
    public sealed class ConnectionInboundCallbackScopeScenarioTests
    {
        [Fact]
        public void Bootstrap_callbacks_drain_in_order_and_active_callbacks_continue_immediately()
        {
            List<int> applied = [];
            var scope = new ConnectionInboundCallbackScope((_, callback) => callback());

            Assert.True(scope.Post(() =>
            {
                applied.Add(1);
                Assert.True(scope.Post(() => applied.Add(4)));
            }));
            Assert.True(scope.Post(() => applied.Add(2)));
            Assert.True(scope.Post(() => applied.Add(3)));
            Assert.Empty(applied);

            scope.Activate();
            Assert.Equal([1, 2, 3, 4], applied);

            Assert.True(scope.Post(() => applied.Add(5)));
            Assert.Equal([1, 2, 3, 4, 5], applied);
        }

        [Fact]
        public void Callbacks_from_two_retired_generations_cannot_enter_the_current_scope()
        {
            List<string> applied = [];
            var first = new ConnectionInboundCallbackScope((_, callback) => callback());
            var second = new ConnectionInboundCallbackScope((_, callback) => callback());
            var current = new ConnectionInboundCallbackScope((_, callback) => callback());
            first.Activate();
            first.Retire();
            Assert.True(second.Post(() => applied.Add("discarded bootstrap")));
            second.Retire();
            current.Activate();

            Assert.False(first.Post(() => applied.Add("stale first")));
            Assert.False(second.Post(() => applied.Add("stale second")));
            Assert.True(current.Post(() => applied.Add("current one")));
            Assert.True(current.Post(() => applied.Add("current two")));

            Assert.Equal(["current one", "current two"], applied);
        }

        [Fact]
        public void Retirement_discards_bootstrap_work_and_disposes_every_registration_once()
        {
            var applied = false;
            var registrations = Enumerable.Range(0, 3).Select(_ => new RecordingDisposable()).ToArray();
            var ownedAfterRetirement = new RecordingDisposable();
            var scope = new ConnectionInboundCallbackScope((_, callback) => callback());
            foreach (var registration in registrations)
            {
                scope.Own(registration);
            }

            scope.Post(() => applied = true);

            scope.Retire();
            scope.Retire();
            scope.Own(ownedAfterRetirement);
            scope.Activate();

            Assert.False(applied);
            Assert.All(registrations, registration => Assert.Equal(1, registration.DisposeCount));
            Assert.Equal(1, ownedAfterRetirement.DisposeCount);
        }

        [Fact]
        public void Retired_scope_rejects_deferred_mediator_delivery()
        {
            var applied = false;
            var scope = new ConnectionInboundCallbackScope((_, callback) => callback());
            scope.Activate();
            var guard = Assert.IsAssignableFrom<IMediatorExecutionGuard>(scope);

            Assert.True(guard.TryRun(() => applied = true));
            scope.Retire();
            Assert.False(guard.TryRun(() => applied = false));

            Assert.True(applied);
        }

        [Fact]
        public async Task Retiring_scope_discards_queued_moodles_effects_and_the_replacement_applies_new_work()
        {
            await using var fixture = await MoodlesFixture.CreateAsync();
            var retired = new ConnectionInboundCallbackScope(ExecuteInScope);
            retired.Activate();

            foreach (var value in new[] { "stale one", "stale two", "stale three" })
            {
                Assert.True(retired.Post(() =>
                    fixture.Mediator.Publish(new ApplyMoodlesMessage(new UserData("retired-pair"), value))));
            }

            await fixture.Framework.WaitForQueuedWorkCountAsync(3);

            retired.Retire();
            var replacement = new ConnectionInboundCallbackScope(ExecuteInScope);
            replacement.Activate();
            fixture.Framework.RunNextQueuedWork();
            fixture.Framework.RunNextQueuedWork();
            fixture.Framework.RunNextQueuedWork();
            Assert.Empty(fixture.MoodlesApplications);

            foreach (var value in new[] { "current one", "current two", "current three" })
            {
                Assert.True(replacement.Post(() =>
                    fixture.Mediator.Publish(new ApplyMoodlesMessage(new UserData("current-pair"), value))));
            }

            await fixture.Framework.WaitForQueuedWorkCountAsync(6);
            fixture.Framework.RunNextQueuedWork();
            fixture.Framework.RunNextQueuedWork();
            fixture.Framework.RunNextQueuedWork();

            Assert.Equal(["current one", "current two", "current three"], fixture.MoodlesApplications);
        }

        private static void ExecuteInScope(ConnectionInboundCallbackScope scope, Action callback)
        {
            using var execution = MediatorExecutionScope.Enter(scope);
            callback();
        }

        private sealed class MoodlesFixture : IAsyncDisposable
        {
            private readonly ConcurrentQueue<string> _moodlesApplications = [];
            private readonly IpcCallerMoodles _moodles;

            private MoodlesFixture(LightlessMediator mediator, DeferredFramework framework, IpcCallerMoodles moodles)
            {
                Mediator = mediator;
                Framework = framework;
                _moodles = moodles;
            }

            public LightlessMediator Mediator { get; }
            public DeferredFramework Framework { get; }
            public IReadOnlyList<string> MoodlesApplications => _moodlesApplications.ToArray();

            public static async Task<MoodlesFixture> CreateAsync()
            {
                var config = new LightlessConfigService(Path.Combine(Path.GetTempPath(), "lightless-callback-scope-tests",
                    Guid.NewGuid().ToString("N")));
                var performance = new PerformanceCollectorService(NullLogger<PerformanceCollectorService>.Instance, config);
                var mediator = new LightlessMediator(NullLogger<LightlessMediator>.Instance, performance, config);
                var framework = new DeferredFramework();
                var dalamudUtil = (DalamudUtilService)RuntimeHelpers.GetUninitializedObject(typeof(DalamudUtilService));
                SetField(dalamudUtil, "_framework", framework.Proxy);
                SetField(dalamudUtil, "_performanceCollector", performance);

                MoodlesFixture? fixture = null;
                var moodles = new IpcCallerMoodles(NullLogger<IpcCallerMoodles>.Instance,
                    CreatePluginInterfaceProxy(value => fixture!._moodlesApplications.Enqueue(value)), dalamudUtil,
                    mediator);
                fixture = new MoodlesFixture(mediator, framework, moodles);
                SetField(fixture._moodles, "<State>k__BackingField", IpcConnectionState.Available, typeof(IpcServiceBase));

                await mediator.StartAsync(CancellationToken.None);
                mediator.StartQueueProcessing();
                return fixture;
            }

            public async ValueTask DisposeAsync()
            {
                _moodles.Dispose();
                await Mediator.StopAsync(CancellationToken.None);
            }

            private static IDalamudPluginInterface CreatePluginInterfaceProxy(Action<string> applyMoodles)
            {
                return CreateProxy<IDalamudPluginInterface>((method, arguments) =>
                {
                    if (method.Name != "GetIpcSubscriber")
                    {
                        return DefaultValue(method.ReturnType);
                    }

                    var gateName = Assert.IsType<string>(arguments![0]);
                    return CreateProxy(method.ReturnType, (gateMethod, gateArguments) =>
                    {
                        if (gateName == "Moodles.ApplyMoodlesByString" && gateMethod.Name == "InvokeAction")
                        {
                            applyMoodles(Assert.IsType<string>(gateArguments![0]));
                        }

                        return DefaultValue(gateMethod.ReturnType);
                    });
                });
            }

            public static T CreateProxy<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
            {
                return (T)CreateProxy(typeof(T), handler);
            }

            private static object CreateProxy(Type interfaceType, Func<MethodInfo, object?[]?, object?> handler)
            {
                var proxy = DispatchProxy.Create(interfaceType, typeof(ScenarioDispatchProxy));
                ((ScenarioDispatchProxy)proxy).Handler = handler;
                return proxy;
            }

            public static object? DefaultValue(Type type)
            {
                return type == typeof(void) ? null : type.IsValueType ? Activator.CreateInstance(type) : null;
            }

            private static void SetField(object instance, string fieldName, object value, Type? declaringType = null)
            {
                (declaringType ?? instance.GetType()).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(instance, value);
            }
        }

        public class ScenarioDispatchProxy : DispatchProxy
        {
            public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = null!;

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                return Handler(targetMethod!, args);
            }
        }

        public sealed class DeferredFramework
        {
            private readonly Lock _gate = new();
            private readonly Queue<QueuedWork> _queued = [];
            private readonly SemaphoreSlim _workQueued = new(0);
            private int _queuedWorkCount;

            public DeferredFramework()
            {
                Proxy = MoodlesFixture.CreateProxy<IFramework>((method, arguments) =>
                {
                    if (method.Name == "get_IsInFrameworkUpdateThread")
                    {
                        return false;
                    }

                    if (method.Name == "RunOnTick" && arguments![0] is Action action)
                    {
                        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        lock (_gate)
                        {
                            _queued.Enqueue(new QueuedWork(action, completion));
                        }

                        Interlocked.Increment(ref _queuedWorkCount);
                        _workQueued.Release();
                        return completion.Task;
                    }

                    return MoodlesFixture.DefaultValue(method.ReturnType);
                });
            }

            public IFramework Proxy { get; }

            public async Task WaitForQueuedWorkCountAsync(int expected)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (Volatile.Read(ref _queuedWorkCount) < expected)
                {
                    await _workQueued.WaitAsync(timeout.Token);
                }
            }

            public void RunNextQueuedWork()
            {
                QueuedWork queued;
                lock (_gate)
                {
                    Assert.True(_queued.TryDequeue(out queued!));
                }

                try
                {
                    queued.Action();
                    queued.Completion.TrySetResult();
                }
                catch (Exception exception)
                {
                    queued.Completion.TrySetException(exception);
                    throw;
                }
            }

            private sealed record QueuedWork(Action Action, TaskCompletionSource Completion);
        }

        private sealed class RecordingDisposable : IDisposable
        {
            public int DisposeCount { get; private set; }

            public void Dispose()
            {
                DisposeCount++;
            }
        }
    }
}