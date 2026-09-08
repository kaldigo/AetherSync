using Dalamud.Plugin;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace LightlessSync.Tests
{
    public sealed class CharacterIntegrationAvailabilityScenarioTests
    {
        [Fact]
        public void Non_available_ipc_states_are_non_authoritative_capture_unavailability()
        {
            var config = new LightlessConfigService(Path.Combine(Path.GetTempPath(),
                "lightless-integration-availability-tests", Guid.NewGuid().ToString("N")));
            var performance = new PerformanceCollectorService(NullLogger<PerformanceCollectorService>.Instance, config);
            var mediator = new LightlessMediator(NullLogger<LightlessMediator>.Instance, performance, config);
            var exposedPlugin = CreateProxy<IExposedPlugin>((method, _) => method.Name switch
            {
                "get_InternalName" => "OptionalCaptureHarness",
                "get_IsLoaded" => true,
                "get_Version" => new Version(1, 0),
                _ => DefaultValue(method.ReturnType)
            });
            var pluginInterface = CreateProxy<IDalamudPluginInterface>((method, _) =>
                method.Name == "get_InstalledPlugins" ? new[] { exposedPlugin } : DefaultValue(method.ReturnType));
            using var harness = new CaptureAvailabilityHarness(pluginInterface, mediator);

            foreach (var state in new[]
                     {
                         IpcConnectionState.VersionMismatch, IpcConnectionState.Error, IpcConnectionState.NotReady
                     })
            {
                harness.SetState(state);
                var exception = Assert.Throws<OptionalPluginUnavailableForCaptureException>(harness.Capture);
                Assert.Equal(state, exception.State);
                Assert.Equal(state, harness.State);
            }
        }

        [Fact]
        public async Task Raw_ready_signal_waits_for_confirmed_availability_before_waking_pairs()
        {
            var config = new LightlessConfigService(Path.Combine(Path.GetTempPath(),
                "lightless-integration-availability-tests", Guid.NewGuid().ToString("N")));
            var performance = new PerformanceCollectorService(NullLogger<PerformanceCollectorService>.Instance, config);
            var mediator = new LightlessMediator(NullLogger<LightlessMediator>.Instance, performance, config);
            var subscriber = new TestSubscriber(mediator);
            List<PairChangeType> ready = [];
            mediator.Subscribe<CharacterIntegrationReadyMessage>(subscriber, message => ready.Add(message.Type));
            mediator.Subscribe<BarrierMessage>(subscriber, message => message.Completion.TrySetResult());

            await mediator.StartAsync(CancellationToken.None);
            mediator.StartQueueProcessing();
            try
            {
                var plugin = new HonorificPluginHarness();
                var dalamudUtil = (DalamudUtilService)RuntimeHelpers.GetUninitializedObject(typeof(DalamudUtilService));
                using var honorific = new IpcCallerHonorific(NullLogger<IpcCallerHonorific>.Instance, plugin.PluginInterface,
                    dalamudUtil, mediator);

                plugin.RaiseReady();
                await DrainAsync(mediator);
                Assert.Empty(ready);

                plugin.IsLoaded = true;
                honorific.CheckPluginState();
                await DrainAsync(mediator);
                Assert.Equal([PairChangeType.Honorific], ready);

                honorific.CheckPluginState();
                await DrainAsync(mediator);
                Assert.Equal([PairChangeType.Honorific], ready);
            }
            finally
            {
                await mediator.StopAsync(CancellationToken.None);
            }
        }

        private static async Task DrainAsync(LightlessMediator mediator)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            mediator.Publish(new BarrierMessage(completion));
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        private sealed record BarrierMessage(TaskCompletionSource Completion) : MessageBase;

        private sealed class TestSubscriber(LightlessMediator mediator) : IMediatorSubscriber
        {
            public LightlessMediator Mediator { get; } = mediator;
        }

        private sealed class HonorificPluginHarness
        {
            private Action? _ready;

            public HonorificPluginHarness()
            {
                var exposedPlugin = CreateProxy<IExposedPlugin>((method, _) => method.Name switch
                {
                    "get_InternalName" => "Honorific",
                    "get_IsLoaded" => IsLoaded,
                    "get_Version" => new Version(1, 0),
                    _ => DefaultValue(method.ReturnType)
                });

                PluginInterface = CreateProxy<IDalamudPluginInterface>((method, arguments) =>
                {
                    if (method.Name == "get_InstalledPlugins")
                    {
                        return new[] { exposedPlugin };
                    }

                    if (method.Name != "GetIpcSubscriber")
                    {
                        return DefaultValue(method.ReturnType);
                    }

                    var gateName = Assert.IsType<string>(arguments![0]);
                    return CreateProxy(method.ReturnType, (gateMethod, gateArguments) =>
                    {
                        if (gateName == "Honorific.Ready" && gateMethod.Name == "Subscribe")
                        {
                            _ready = Assert.IsType<Action>(gateArguments![0]);
                        }

                        if (gateName == "Honorific.ApiVersion" && gateMethod.Name == "InvokeFunc")
                        {
                            return (3u, 1u);
                        }

                        return DefaultValue(gateMethod.ReturnType);
                    });
                });
            }

            public IDalamudPluginInterface PluginInterface { get; }
            public bool IsLoaded { get; set; }

            public void RaiseReady()
            {
                Assert.NotNull(_ready);
                _ready();
            }
        }

        private sealed class CaptureAvailabilityHarness : IpcServiceBase
        {
            public CaptureAvailabilityHarness(IDalamudPluginInterface pluginInterface, LightlessMediator mediator) : base(
                NullLogger.Instance, mediator, pluginInterface,
                new IpcServiceDescriptor("OptionalCaptureHarness", "Optional capture harness", new Version(2, 0)))
            {
                CheckAPI();
            }

            public void Capture()
            {
                CaptureAuthoritative(static () => true);
            }

            public void SetState(IpcConnectionState state)
            {
                SetConnectionState(state);
            }
        }

        private static T CreateProxy<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
        {
            return (T)CreateProxy(typeof(T), handler);
        }

        private static object CreateProxy(Type interfaceType, Func<MethodInfo, object?[]?, object?> handler)
        {
            var proxy = DispatchProxy.Create(interfaceType, typeof(ScenarioDispatchProxy));
            ((ScenarioDispatchProxy)proxy).Handler = handler;
            return proxy;
        }

        private static object? DefaultValue(Type type)
        {
            return type == typeof(void) ? null : type.IsValueType ? Activator.CreateInstance(type) : null;
        }

        public class ScenarioDispatchProxy : DispatchProxy
        {
            public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = null!;

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                return Handler(targetMethod!, args);
            }
        }
    }
}