using Dalamud.Plugin.Services;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace LightlessSync.Tests
{
    public sealed class PairRuntimeAdmissionScenarioTests
    {
        [Fact]
        public async Task Stored_full_desired_replays_when_an_already_ready_handler_is_first_admitted()
        {
            await using var scenario = RuntimeAdmissionScenario.Create();
            scenario.Pair.ApplyReceivedUpdate(scenario.FullUpdate("retained before admission"));
            scenario.SetOnline();

            // The handler can finish initialization just as the pair becomes invisible,
            // before PairManager adds it to the active set.
            Assert.True(await scenario.Pair.EnsureCachedPlayerAsync());
            var handler = Assert.Single(scenario.Handlers);
            Assert.Equal(0, handler.ApplyCalls);

            scenario.MakeVisible();
            await scenario.ActivateAsync();

            Assert.Equal(["retained before admission"], handler.AppliedTitles);
            Assert.Equal("retained before admission",
                Assert.IsType<CharacterData>(scenario.Pair.LastReceivedCharacterData).HonorificData);
        }

        [Fact]
        public async Task Desired_arriving_during_handler_initialization_replays_latest_state_after_admission()
        {
            await using var scenario = RuntimeAdmissionScenario.Create(true);
            scenario.Pair.ApplyReceivedUpdate(scenario.FullUpdate("before initialization"));
            scenario.SetOnline();
            scenario.MakeVisible();

            var activation = scenario.ActivateAsync();
            var handler = await scenario.FirstHandlerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await handler.InitializationStarted.WaitAsync(TimeSpan.FromSeconds(5));

            scenario.Pair.ApplyReceivedUpdate(scenario.PatchUpdate("during initialization 1"));
            scenario.Pair.ApplyReceivedUpdate(scenario.PatchUpdate("during initialization 2"));
            scenario.Pair.ApplyReceivedUpdate(scenario.PatchUpdate("during initialization 3"));
            Assert.Equal(0, handler.ApplyCalls);
            Assert.False(activation.IsCompleted);

            handler.ReleaseInitialization();
            await activation.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(["during initialization 3"], handler.AppliedTitles);
            Assert.Equal("during initialization 3",
                Assert.IsType<CharacterData>(scenario.Pair.LastReceivedCharacterData).HonorificData);
        }

        [Fact]
        public async Task Desired_arriving_while_the_old_runtime_retires_converges_only_on_the_replacement()
        {
            await using var scenario = RuntimeAdmissionScenario.Create(gateFirstRetirement: true);
            scenario.Pair.ApplyReceivedUpdate(scenario.FullUpdate("old target"));
            scenario.SetOnline();
            scenario.MakeVisible();
            await scenario.ActivateAsync();
            var oldHandler = Assert.Single(scenario.Handlers);
            Assert.Equal(["old target"], oldHandler.AppliedTitles);

            scenario.MakeInvisible();
            scenario.UntrackRuntime();
            var retirement = scenario.Pair.ClearRuntimeEffectsAsync("visibility loss");
            await oldHandler.RetirementStarted.WaitAsync(TimeSpan.FromSeconds(5));

            scenario.Pair.ApplyReceivedUpdate(scenario.PatchUpdate("hidden update 1"));
            scenario.Pair.ApplyReceivedUpdate(scenario.PatchUpdate("hidden update 2"));
            scenario.Pair.ApplyReceivedUpdate(scenario.PatchUpdate("latest while hidden"));
            Assert.Equal(["old target"], oldHandler.AppliedTitles);

            scenario.MakeVisible();
            var reacquisition = scenario.ActivateAsync();
            Assert.False(reacquisition.IsCompleted);
            Assert.Single(scenario.Handlers);

            oldHandler.ReleaseRetirement();
            await retirement.WaitAsync(TimeSpan.FromSeconds(5));
            await reacquisition.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(2, scenario.Handlers.Count);
            var replacement = scenario.Handlers[1];
            Assert.Equal(["latest while hidden"], replacement.AppliedTitles);
            Assert.Equal(["old target"], oldHandler.AppliedTitles);
        }

        private sealed class RuntimeAdmissionScenario : IAsyncDisposable
        {
            private const string PairUid = "runtime-admission-pair";
            private const string PairIdent = "runtime-admission-ident";
            private static readonly nint ActorAddress = (nint)0x1234;

            private readonly ServiceProvider _metadata;
            private readonly PairRuntimeDisposalService _disposal;
            private readonly PairManager _manager;
            private readonly ActorObjectService _actors;
            private readonly CharacterSyncAlgebra _algebra;
            private readonly bool _gateFirstInitialization;
            private readonly bool _gateFirstRetirement;

            private RuntimeAdmissionScenario(ServiceProvider metadata, CharacterSyncAlgebra algebra,
                PairRuntimeDisposalService disposal, Pair pair, PairManager manager, ActorObjectService actors,
                bool gateFirstInitialization, bool gateFirstRetirement)
            {
                _metadata = metadata;
                _algebra = algebra;
                _disposal = disposal;
                Pair = pair;
                _manager = manager;
                _actors = actors;
                _gateFirstInitialization = gateFirstInitialization;
                _gateFirstRetirement = gateFirstRetirement;
            }

            public Pair Pair { get; }
            public List<RecordingRuntimeHandler> Handlers { get; } = [];

            public TaskCompletionSource<RecordingRuntimeHandler> FirstHandlerCreated { get; } = new(
                TaskCreationOptions.RunContinuationsAsynchronously);

            public static RuntimeAdmissionScenario Create(bool gateFirstInitialization = false,
                bool gateFirstRetirement = false)
            {
                var services = new ServiceCollection();
                services.AddTestSyncIntegrations();
                var metadata = services.BuildServiceProvider(true);
                var engine = metadata.GetRequiredService<CharacterSyncAlgebra>();
                var mediator = new LightlessMediator(NullLogger<LightlessMediator>.Instance, null!, null!);
                var framework = DefaultDispatchProxy.Create<IFramework>();
                var drawObjects =
                    (DrawObjectTrackingService)RuntimeHelpers.GetUninitializedObject(typeof(DrawObjectTrackingService));
                var actors = (ActorObjectService)RuntimeHelpers.GetUninitializedObject(typeof(ActorObjectService));
                SetField(actors, "_framework", framework);
                SetField(actors, "_drawObjectTracking", drawObjects);
                var snapshotType = typeof(ActorObjectService).GetNestedType("ActorSnapshot", BindingFlags.NonPublic)!;
                SetField(actors, "_snapshot",
                    snapshotType.GetProperty("Empty", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!);
                SetField(actors, "_visiblePlayersByHash",
                    new Dictionary<string, ActorObjectService.ActorDescriptor>(StringComparer.OrdinalIgnoreCase));
                var disposal = new PairRuntimeDisposalService(NullLogger<PairRuntimeDisposalService>.Instance);
                var user = new UserData(PairUid);
                var pair = new Pair(NullLogger<Pair>.Instance,
                    new UserFullPairDto(user, IndividualPairStatus.Bidirectional, [], UserPermissions.NoneSet,
                        UserPermissions.NoneSet), null!, mediator, disposal, null!, engine);
                var manager = new PairManager(NullLogger<PairManager>.Instance, null!, null!, null!, actors,
                    DefaultDispatchProxy.Create<IContextMenu>(), mediator, engine, disposal);
                var scenario = new RuntimeAdmissionScenario(metadata, engine, disposal, pair, manager, actors,
                    gateFirstInitialization, gateFirstRetirement);

                var runtime = new PairRuntimeController(pair, scenario.CreateHandler, disposal);
                SetField(pair, "_runtime", runtime);
                scenario.RegisterPair();
                // These tests do not inspect UI snapshots, so disable that notification
                // worker and keep runtime activation as the only background work.
                SetField(manager, "_snapshotRefreshScheduled", 1);
                return scenario;
            }

            public PairReceivedUpdate FullUpdate(string title)
            {
                return PairReceivedUpdate.Replace(Pair.UserData,
                    _algebra.ImportFull(new CharacterData { HonorificData = title }));
            }

            public PairReceivedUpdate PatchUpdate(string title)
            {
                return PairReceivedUpdate.ApplyPatch(Pair.UserData, _algebra.ImportVisualPatch(new PairVisualDeltaDto([
                    new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.Honorific, title)
                ])));
            }

            public void SetOnline()
            {
                Pair.SetOnlineState(new OnlineUserIdentDto(Pair.UserData, PairIdent, null));
            }

            public void MakeVisible()
            {
                var descriptor = new ActorObjectService.ActorDescriptor("Runtime Scenario", PairIdent, ActorAddress, 7,
                    false, false, Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc, null, 0);
                SetField(_actors, "_visiblePlayersByHash",
                    new Dictionary<string, ActorObjectService.ActorDescriptor>(StringComparer.OrdinalIgnoreCase)
                    {
                        [PairIdent] = descriptor
                    });
            }

            public void MakeInvisible()
            {
                SetField(_actors, "_visiblePlayersByHash",
                    new Dictionary<string, ActorObjectService.ActorDescriptor>(StringComparer.OrdinalIgnoreCase));
            }

            public async Task ActivateAsync()
            {
                var method = typeof(PairManager).GetMethod("ActivatePairRuntimeAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                var task = Assert.IsAssignableFrom<Task>(method.Invoke(_manager, [Pair, CancellationToken.None]));
                await task.ConfigureAwait(false);
            }

            public void UntrackRuntime()
            {
                var method = typeof(PairManager).GetMethod("UntrackActiveRuntime",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                method.Invoke(_manager, [Pair]);
            }

            public async ValueTask DisposeAsync()
            {
                foreach (var handler in Handlers)
                {
                    handler.ReleaseInitialization();
                    handler.ReleaseRetirement();
                }

                _manager.Dispose();
                await _disposal.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
                _disposal.Dispose();
                _metadata.Dispose();
            }

            private RecordingRuntimeHandler CreateHandler()
            {
                var index = Handlers.Count;
                var handler = new RecordingRuntimeHandler(Pair, PairIdent, index == 0 && _gateFirstInitialization,
                    index == 0 && _gateFirstRetirement);
                Handlers.Add(handler);
                FirstHandlerCreated.TrySetResult(handler);
                return handler;
            }

            private void RegisterPair()
            {
                var registry =
                    typeof(PairManager).GetField("_registryState", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(_manager)!;
                var pairs = Assert.IsType<Dictionary<string, Pair>>(
                    registry.GetType().GetProperty("PairsByUid")!.GetValue(registry));
                pairs.Add(Pair.UserData.UID, Pair);
            }

            private static void SetField(object target, string name, object value)
            {
                target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
            }
        }

        private sealed class RecordingRuntimeHandler : IPairHandler
        {
            private readonly Pair _pair;
            private readonly TaskCompletionSource? _initializationRelease;
            private readonly TaskCompletionSource? _retirementRelease;

            private readonly TaskCompletionSource _initializationStarted = new(
                TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource _retirementStarted = new(
                TaskCreationOptions.RunContinuationsAsynchronously);

            public RecordingRuntimeHandler(Pair pair, string ident, bool gateInitialization, bool gateRetirement)
            {
                _pair = pair;
                Ident = ident;
                UserData = pair.UserData;
                if (gateInitialization)
                {
                    _initializationRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                if (gateRetirement)
                {
                    _retirementRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            public Task InitializationStarted => _initializationStarted.Task;
            public Task RetirementStarted => _retirementStarted.Task;
            public int ApplyCalls => AppliedTitles.Count;
            public List<string?> AppliedTitles { get; } = [];
            public string Ident { get; }
            public bool Initialized { get; private set; }
            public bool IsVisible => true;
            public bool ScheduledForDeletion { get; private set; }
            public long LastAppliedDataBytes => -1;
            public PairTriangleMetrics? Triangles => null;
            public string PlayerName => string.Empty;
            public string PlayerNameHash => Ident;
            public nint PlayerCharacter => nint.Zero;
            public uint PlayerCharacterId => uint.MaxValue;
            public ulong PlayerObjectId => ulong.MaxValue;
            public DateTime? LastDataReceivedAt => null;
            public DateTime? LastApplyAttemptAt => null;
            public DateTime? LastSuccessfulApplyAt => null;
            public DateTime? LastVisibilityLossAt => null;
            public string? LastDownloadCancelReason => null;
            public DateTime? LastDownloadCancelAt => null;
            public string? LastFailureReason => null;
            public IReadOnlyList<string> LastBlockingConditions => [];
            public bool IsApplying => false;
            public bool IsDownloading => false;
            public int PendingDownloadCount => 0;
            public int ForbiddenDownloadCount => 0;
            public int MissingCriticalMods => 0;
            public int MissingNonCriticalMods => 0;
            public int MissingForbiddenMods => 0;
            public int MissingInvalidMods => 0;
            public Guid PenumbraCollectionId => Guid.Empty;
            public ushort LastKnownObjectIndex => ushort.MaxValue;
            public IReadOnlyDictionary<string, string>? LastAppliedModPaths => null;
            public string? LastAppliedManipulationData => null;
            public AnimationValidationSnapshot? LastAnimationValidationSnapshot => null;
            public UserData UserData { get; }
            public bool IsPaused => false;
            public bool IsDirectlyPaired => true;
            public bool HasStickyPermissions => false;
            public long LastAppliedApproximateVRAMBytes { get; set; }
            public long LastAppliedApproximateEffectiveVRAMBytes { get; set; }
            public long LastAppliedDataTris { get; set; }
            public long LastAppliedApproximateEffectiveTris { get; set; }

            public async Task InitializeAsync(CancellationToken cancellationToken = default)
            {
                _initializationStarted.TrySetResult();
                if (_initializationRelease is not null)
                {
                    await _initializationRelease.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                Initialized = true;
            }

            public void ApplyLastReceivedData(bool forced = false)
            {
                AppliedTitles.Add(_pair.LastReceivedCharacterData?.HonorificData);
            }

            public Task RetireAsync(string reason)
            {
                ScheduledForDeletion = true;
                _retirementStarted.TrySetResult();
                return _retirementRelease?.Task ?? Task.CompletedTask;
            }

            public Task SetPaused(bool paused)
            {
                return Task.CompletedTask;
            }

            public void SetUploading(bool uploading) { }
            public void InvalidateRemoteBaseline() { }

            public void ReleaseInitialization()
            {
                _initializationRelease?.TrySetResult();
            }

            public void ReleaseRetirement()
            {
                _retirementRelease?.TrySetResult();
            }

            public PairApplyMetricsInfo GetApplyMetrics()
            {
                return PairApplyMetricsInfo.Empty;
            }

            public Task RefreshRenderedSkeletonSnapshotAsync()
            {
                return Task.CompletedTask;
            }

            public PairVisibilityDebugInfo GetVisibilityDebugInfo()
            {
                return PairVisibilityDebugInfo.Empty;
            }

            public PairHeightThresholdDebugInfo GetHeightThresholdDebugInfo()
            {
                return PairHeightThresholdDebugInfo.Empty;
            }

            public Dictionary<string, object?>? GetDownloadManagerDiagnostics()
            {
                return null;
            }

            public bool ShouldUseOriginalTexture(string hash)
            {
                return false;
            }

            public bool ShouldUseOriginalModel(string hash)
            {
                return false;
            }

            public bool IsCurrentHeightThresholdState(string? inputFingerprint)
            {
                return true;
            }
        }

        private class DefaultDispatchProxy : DispatchProxy
        {
            public static T Create<T>() where T : class
            {
                return DispatchProxy.Create<T, DefaultDispatchProxy>();
            }

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                var returnType = targetMethod!.ReturnType;
                return returnType == typeof(void) || !returnType.IsValueType ? null : Activator.CreateInstance(returnType);
            }
        }
    }
}
