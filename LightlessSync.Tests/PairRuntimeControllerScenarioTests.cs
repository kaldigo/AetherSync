using LightlessSync.API.Data;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging.Abstractions;

namespace LightlessSync.Tests
{
    public sealed class PairRuntimeControllerScenarioTests
    {
        [Fact]
        public async Task Replacement_waits_for_the_previous_cleanup_even_when_the_ident_changes()
        {
            using var service = CreateDisposalService();
            var owner = new ScenarioRuntimeOwner("pair");
            var handlers = new List<ScenarioPairHandler>();
            var gateFirstRetirement = true;
            var controller = CreateController(owner, service, () =>
            {
                var handler = new ScenarioPairHandler(owner.FactoryIdent, gateFirstRetirement);
                gateFirstRetirement = false;
                handlers.Add(handler);
                return handler;
            });

            try
            {
                SetOnline(controller, owner, "ident-a");
                Assert.True(await controller.EnsureCachedPlayerAsync());
                var first = Assert.Single(handlers);

                Assert.True(controller.TryLeaseCachedPlayer(out var firstLease));
                Assert.True(controller.TryReleaseCachedPlayer(firstLease));
                firstLease.Dispose();
                await first.RetirementStarted.WaitAsync(TimeSpan.FromSeconds(5));

                SetOnline(controller, owner, "ident-b");
                var replacement = controller.EnsureCachedPlayerAsync();
                Assert.False(replacement.IsCompleted);
                Assert.Single(handlers);

                first.ReleaseRetirement();
                Assert.True(await replacement.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(2, handlers.Count);
                Assert.Equal("ident-b", handlers[1].Ident);
                Assert.Equal(1, first.RetireCount);
            }
            finally
            {
                await DrainAsync(controller, service, handlers);
            }
        }

        [Fact]
        public async Task Failed_initialization_is_retired_before_a_retry_can_create_another_handler()
        {
            using var service = CreateDisposalService();
            var owner = new ScenarioRuntimeOwner("pair");
            var handlers = new List<ScenarioPairHandler>();
            var first = true;
            var controller = CreateController(owner, service, () =>
            {
                var handler = new ScenarioPairHandler(owner.FactoryIdent, first, first);
                first = false;
                handlers.Add(handler);
                return handler;
            });

            try
            {
                SetOnline(controller, owner, "ident-a");
                await Assert.ThrowsAsync<InvalidOperationException>(() => controller.EnsureCachedPlayerAsync());
                var failed = Assert.Single(handlers);
                await failed.RetirementStarted.WaitAsync(TimeSpan.FromSeconds(5));

                var replacement = controller.EnsureCachedPlayerAsync();
                Assert.False(replacement.IsCompleted);
                Assert.Single(handlers);

                failed.ReleaseRetirement();
                Assert.True(await replacement.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(2, handlers.Count);
                Assert.Equal(1, failed.RetireCount);
            }
            finally
            {
                await DrainAsync(controller, service, handlers);
            }
        }

        [Fact]
        public async Task A_stale_lease_cannot_retire_the_replacement()
        {
            using var service = CreateDisposalService();
            var owner = new ScenarioRuntimeOwner("pair");
            var handlers = new List<ScenarioPairHandler>();
            var gateFirstRetirement = true;
            var controller = CreateController(owner, service, () =>
            {
                var handler = new ScenarioPairHandler(owner.FactoryIdent, gateFirstRetirement);
                gateFirstRetirement = false;
                handlers.Add(handler);
                return handler;
            });

            try
            {
                SetOnline(controller, owner, "ident-a");
                Assert.True(await controller.EnsureCachedPlayerAsync());
                Assert.True(controller.TryLeaseCachedPlayer(out var staleLease));
                staleLease.Dispose();

                controller.MarkOffline();
                SetOnline(controller, owner, "ident-a");
                var replacement = controller.EnsureCachedPlayerAsync();
                Assert.False(replacement.IsCompleted);

                handlers[0].ReleaseRetirement();
                Assert.True(await replacement.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.False(controller.TryReleaseCachedPlayer(staleLease));
                Assert.True(controller.TryLeaseCachedPlayer(out var currentLease));
                using (currentLease)
                {
                    Assert.Same(handlers[1], currentLease.Handler);
                }
            }
            finally
            {
                await DrainAsync(controller, service, handlers);
            }
        }

        [Fact]
        public async Task Existing_leases_finish_before_cleanup_and_disposal()
        {
            using var service = CreateDisposalService();
            var owner = new ScenarioRuntimeOwner("pair");
            ScenarioPairHandler? handler = null;
            var controller = CreateController(owner, service, () => handler = new ScenarioPairHandler(owner.FactoryIdent));

            SetOnline(controller, owner, "ident-a");
            Assert.True(await controller.EnsureCachedPlayerAsync());
            Assert.True(controller.TryLeaseCachedPlayer(out var lease));

            controller.MarkOffline();
            Assert.False(handler!.RetirementStarted.IsCompleted);
            Assert.Equal(0, handler.RetireCount);

            lease.Dispose();
            await handler.RetirementStarted.WaitAsync(TimeSpan.FromSeconds(5));
            await controller.ClearCachedPlayerAsync("test cleanup").WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, handler.RetireCount);
            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task Repeated_clear_and_terminal_shutdown_dispose_each_slot_once()
        {
            using var service = CreateDisposalService();
            var owner = new ScenarioRuntimeOwner("pair");
            ScenarioPairHandler? handler = null;
            var controller = CreateController(owner, service, () => handler = new ScenarioPairHandler(owner.FactoryIdent));

            SetOnline(controller, owner, "ident-a");
            Assert.True(await controller.EnsureCachedPlayerAsync());

            var firstClear = controller.ClearCachedPlayerAsync("compatibility suspension");
            var secondClear = controller.ClearCachedPlayerAsync("duplicate cleanup");
            var thirdClear = controller.ClearCachedPlayerAsync("third duplicate cleanup");

            await Task.WhenAll(firstClear, secondClear, thirdClear, service.ShutdownAsync())
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, handler!.RetireCount);
        }

        [Fact]
        public async Task Terminal_activation_boundary_drains_initialization_before_disposal_admission_closes()
        {
            using var service = CreateDisposalService();
            using var activationWork = new RuntimeScopeWorkTracker();
            var owner = new ScenarioRuntimeOwner("pair");
            var handlerCreated = new TaskCompletionSource<ScenarioPairHandler>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var handlerCount = 0;
            var controller = CreateController(owner, service, () =>
            {
                Interlocked.Increment(ref handlerCount);
                var handler = new ScenarioPairHandler(owner.FactoryIdent, gateInitialization: true);
                handlerCreated.TrySetResult(handler);
                return handler;
            });

            SetOnline(controller, owner, "ident-a");
            Assert.True(activationWork.TryRun(async token =>
            {
                _ = await controller.EnsureCachedPlayerAsync(token).ConfigureAwait(false);
            }, out _));
            var handler = await handlerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await handler.InitializationStarted.WaitAsync(TimeSpan.FromSeconds(5));

            await ShutdownSequence.RunAsync(
                    activationWork.ShutdownAsync, () => controller.ClearCachedPlayerAsync("terminal cleanup"),
                    service.ShutdownAsync)
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, handler.RetireCount);
            Assert.False(activationWork.TryRun(_ => controller.EnsureCachedPlayerAsync(), out _));
            Assert.Equal(1, Volatile.Read(ref handlerCount));
        }

        [Fact]
        public async Task Late_offline_after_terminal_runtime_cleanup_does_not_request_another_disposal()
        {
            using var service = CreateDisposalService();
            using var activationWork = new RuntimeScopeWorkTracker();
            var owner = new ScenarioRuntimeOwner("pair");
            ScenarioPairHandler? handler = null;
            var controller = CreateController(owner, service, () => handler = new ScenarioPairHandler(owner.FactoryIdent));

            SetOnline(controller, owner, "ident-a");
            Assert.True(await controller.EnsureCachedPlayerAsync());

            await ShutdownSequence.RunAsync(
                    activationWork.ShutdownAsync, () => controller.ClearCachedPlayerAsync("terminal cleanup"),
                    service.ShutdownAsync)
                .WaitAsync(TimeSpan.FromSeconds(5));

            var lateDisconnect = Record.Exception(controller.MarkOffline);

            Assert.Null(lateDisconnect);
            Assert.Equal(1, handler!.RetireCount);
        }

        [Fact]
        public async Task Failed_retirement_blocks_replacement_and_remains_an_unresolved_lifetime()
        {
            using var service = CreateDisposalService();
            var owner = new ScenarioRuntimeOwner("pair");
            var handlers = new List<ScenarioPairHandler>();
            var first = true;
            var controller = CreateController(owner, service, () =>
            {
                var handler = new ScenarioPairHandler(owner.FactoryIdent, failRetirement: first);
                first = false;
                handlers.Add(handler);
                return handler;
            });

            SetOnline(controller, owner, "ident-a");
            Assert.True(await controller.EnsureCachedPlayerAsync());
            controller.MarkOffline();
            SetOnline(controller, owner, "ident-b");

            await Assert.ThrowsAsync<InvalidOperationException>(() => controller.EnsureCachedPlayerAsync());

            Assert.Single(handlers);
            Assert.True(controller.HasUnresolvedRuntimeLifetime);
            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        private static PairRuntimeController CreateController(ScenarioRuntimeOwner owner, PairRuntimeDisposalService service,
            Func<IPairHandler> createHandler)
        {
            return new PairRuntimeController(owner, createHandler, service);
        }

        private static PairRuntimeDisposalService CreateDisposalService()
        {
            return new PairRuntimeDisposalService(NullLogger<PairRuntimeDisposalService>.Instance);
        }

        private static void SetOnline(PairRuntimeController controller, ScenarioRuntimeOwner owner, string ident)
        {
            owner.FactoryIdent = ident;
            controller.SetOnlineState(new OnlineUserIdentDto(new UserData(owner.RuntimeUid), ident, null));
        }

        private static async Task DrainAsync(PairRuntimeController controller, PairRuntimeDisposalService service,
            IEnumerable<ScenarioPairHandler> handlers)
        {
            foreach (var handler in handlers)
            {
                handler.ReleaseRetirement();
            }

            await controller.ClearCachedPlayerAsync("scenario cleanup").WaitAsync(TimeSpan.FromSeconds(5));
            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        private sealed class ScenarioRuntimeOwner(string runtimeUid) : IPairRuntimeOwner
        {
            public string RuntimeUid { get; } = runtimeUid;
            public bool IsEffectivelyPaused { get; set; }
            public string FactoryIdent { get; set; } = string.Empty;
        }

        private sealed class ScenarioPairHandler : IPairHandler
        {
            private readonly TaskCompletionSource _retirementStarted = new(
                TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource _initializationStarted = new(
                TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource? _releaseRetirement;
            private readonly bool _gateInitialization;
            private readonly bool _failInitialization;
            private readonly bool _failRetirement;
            private int _retireCount;

            public ScenarioPairHandler(string ident, bool gateRetirement = false, bool failInitialization = false,
                bool gateInitialization = false, bool failRetirement = false)
            {
                Ident = ident;
                UserData = new UserData(ident);
                _gateInitialization = gateInitialization;
                _failInitialization = failInitialization;
                _failRetirement = failRetirement;
                if (gateRetirement)
                {
                    _releaseRetirement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            public Task RetirementStarted => _retirementStarted.Task;
            public Task InitializationStarted => _initializationStarted.Task;
            public int RetireCount => Volatile.Read(ref _retireCount);
            public int InitializeCount { get; private set; }

            public string Ident { get; }
            public bool Initialized { get; private set; }
            public bool IsVisible => false;
            public bool ScheduledForDeletion { get; set; }
            public long LastAppliedDataBytes => -1;
            public PairTriangleMetrics? Triangles => null;
            public string PlayerName => string.Empty;
            public string PlayerNameHash => string.Empty;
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
            public IReadOnlyList<string> LastBlockingConditions => Array.Empty<string>();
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

            public bool IsCurrentHeightThresholdState(string? inputFingerprint)
            {
                return true;
            }

            public PairHeightThresholdDebugInfo GetHeightThresholdDebugInfo()
            {
                return PairHeightThresholdDebugInfo.Empty;
            }

            public async Task InitializeAsync(CancellationToken cancellationToken = default)
            {
                InitializeCount++;
                _initializationStarted.TrySetResult();
                if (_failInitialization)
                {
                    throw new InvalidOperationException("scenario initialization failure");
                }

                if (_gateInitialization)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                }

                Initialized = true;
            }

            public Task RetireAsync(string reason)
            {
                ScheduledForDeletion = true;
                Interlocked.Increment(ref _retireCount);
                _retirementStarted.TrySetResult();
                if (_failRetirement)
                {
                    return Task.FromException(new InvalidOperationException("scenario retirement failure"));
                }

                return _releaseRetirement?.Task ?? Task.CompletedTask;
            }

            public Task SetPaused(bool paused)
            {
                return Task.CompletedTask;
            }

            public void ReleaseRetirement()
            {
                _releaseRetirement?.TrySetResult();
            }

            public void ApplyLastReceivedData(bool forced = false) { }
            public void InvalidateRemoteBaseline() { }

            public PairApplyMetricsInfo GetApplyMetrics()
            {
                return PairApplyMetricsInfo.Empty;
            }

            public Task RefreshRenderedSkeletonSnapshotAsync()
            {
                return Task.CompletedTask;
            }

            public void SetUploading(bool uploading) { }

            public PairVisibilityDebugInfo GetVisibilityDebugInfo()
            {
                return PairVisibilityDebugInfo.Empty;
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
        }
    }
}