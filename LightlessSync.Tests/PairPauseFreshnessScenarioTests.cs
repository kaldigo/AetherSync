using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using System.Threading.Channels;

namespace LightlessSync.Tests
{
    public sealed class PairPauseFreshnessScenarioTests
    {
        [Fact]
        public async Task Auto_paused_payload_is_not_replayed_on_unpause_before_fresh_data_arrives()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var user = new UserData("auto-paused-pair");
            var pair = CreateStateOnlyPair(user, engine);
            var handler = new ThresholdSimulatingPairHandler(pair, user);
            AttachReadyRuntime(pair, handler);

            pair.ApplyReceivedUpdate(FullUpdate(user, engine, ExpensiveData("before pause")));
            Assert.Equal(1, handler.AutoPauseRequests);
            Assert.Equal(1, handler.ApplyCalls);

            await pair.EnterConfirmedPause();
            Assert.True(handler.IsPaused);
            Assert.Equal(1, handler.RemoteBaselineInvalidations);
            Assert.False(pair.HasReceivedState);

            // The sender changes to this safe state while paused. The server does
            // not relay it, so the receiver still has no current remote baseline.
            var changedWhilePaused = SafeData("changed while paused");

            await pair.SetRuntimePaused(false);

            Assert.False(handler.IsPaused);
            Assert.Equal(1, handler.ApplyCalls);
            Assert.Equal(1, handler.AutoPauseRequests);
            Assert.False(pair.HasReceivedState);

            // Recipient re-entry causes the sender to provide a fresh full baseline.
            pair.ApplyReceivedUpdate(FullUpdate(user, engine, changedWhilePaused));

            Assert.Equal(2, handler.ApplyCalls);
            Assert.Equal(1, handler.AutoPauseRequests);
            Assert.Equal("changed while paused", Assert.IsType<CharacterData>(pair.LastReceivedCharacterData).HonorificData);
        }

        [Fact]
        public async Task Fresh_over_threshold_payload_after_unpause_can_auto_pause_again()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var user = new UserData("still-expensive-pair");
            var pair = CreateStateOnlyPair(user, engine);
            var handler = new ThresholdSimulatingPairHandler(pair, user);
            AttachReadyRuntime(pair, handler);
            var expensive = ExpensiveData("still expensive");

            pair.ApplyReceivedUpdate(FullUpdate(user, engine, expensive));
            Assert.Equal(1, handler.AutoPauseRequests);

            await pair.EnterConfirmedPause();
            await pair.SetRuntimePaused(false);
            Assert.Equal(1, handler.AutoPauseRequests);

            // Clearing the paused baseline must not become a permanent threshold
            // bypass: a genuinely fresh full payload is evaluated normally, even
            // when it is byte-for-byte equal to the pre-pause payload.
            pair.ApplyReceivedUpdate(FullUpdate(user, engine, expensive));

            Assert.Equal(2, handler.ApplyCalls);
            Assert.Equal(2, handler.AutoPauseRequests);
        }

        [Fact]
        public async Task Manual_pause_uses_the_same_fresh_baseline_boundary()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var user = new UserData("manually-paused-pair");
            var pair = CreateStateOnlyPair(user, engine);
            var handler = new ThresholdSimulatingPairHandler(pair, user);
            AttachReadyRuntime(pair, handler);

            pair.ApplyReceivedUpdate(FullUpdate(user, engine, SafeData("before pause")));
            await pair.EnterConfirmedPause();
            await pair.SetRuntimePaused(false);

            Assert.Equal(1, handler.ApplyCalls);
            Assert.False(pair.HasReceivedState);

            pair.ApplyReceivedUpdate(FullUpdate(user, engine, SafeData("fresh after manual pause")));

            Assert.Equal(2, handler.ApplyCalls);
            Assert.Equal("fresh after manual pause",
                Assert.IsType<CharacterData>(pair.LastReceivedCharacterData).HonorificData);
        }

        [Fact]
        public async Task Cycle_pause_waits_for_confirmed_pause_and_does_not_replay_the_old_baseline()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var user = new UserData("cycle-paused-pair");
            var pair = CreateStateOnlyPair(user, engine);
            var handler = new ThresholdSimulatingPairHandler(pair, user);
            AttachReadyRuntime(pair, handler);
            var pauseService = new PairPauseService(
                NullLogger<PairPauseService>.Instance, uid => uid == user.UID ? pair : null);
            var requests = Channel.CreateUnbounded<bool>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            pair.ApplyReceivedUpdate(FullUpdate(user, engine, SafeData("before cycle")));

            var cycle = pauseService.CyclePauseAsync(user.UID, (paused, cancellationToken) =>
            {
                pauseService.TryTrackPauseRequest(user.UID, paused);
                return WriteAcceptedRequestAsync(requests.Writer, paused, cancellationToken);
            }, timeout.Token);

            Assert.True(await requests.Reader.ReadAsync(timeout.Token));
            Assert.False(cycle.IsCompleted);

            var pausedPermissions = pair.UserPair.OwnPermissions;
            pausedPermissions.SetPaused(true);
            var reconciledPause = pauseService.ReconcileSelfPermissionUpdate(
                user.UID, pausedPermissions, pair.UserPair.OwnPermissions);

            // Receiving the callback is not enough. The cycle may continue only after
            // PairManager has stored the paused value.
            Assert.False(requests.Reader.TryRead(out _));
            Assert.False(cycle.IsCompleted);

            pair.SetPersistentOwnPermissions(reconciledPause);
            await pair.EnterConfirmedPause();
            pauseService.ObserveConfirmedOwnPauseState(user.UID, true);

            Assert.False(await requests.Reader.ReadAsync(timeout.Token));
            Assert.False(pair.HasReceivedState);
            Assert.Equal(1, handler.ApplyCalls);

            var unpausedPermissions = pair.UserPair.OwnPermissions;
            unpausedPermissions.SetPaused(false);
            var reconciledUnpause = pauseService.ReconcileSelfPermissionUpdate(
                user.UID, unpausedPermissions, pair.UserPair.OwnPermissions);
            pair.SetPersistentOwnPermissions(reconciledUnpause);
            await pair.SetRuntimePaused(false);
            pauseService.ObserveConfirmedOwnPauseState(user.UID, false);

            Assert.Equal(PairPauseCycleResult.Completed, await cycle);
            Assert.False(handler.IsPaused);
            Assert.False(pair.HasReceivedState);
            Assert.Equal(1, handler.ApplyCalls);

            pair.ApplyReceivedUpdate(FullUpdate(user, engine, SafeData("fresh after cycle")));

            Assert.Equal(2, handler.ApplyCalls);
            Assert.Equal("fresh after cycle", Assert.IsType<CharacterData>(pair.LastReceivedCharacterData).HonorificData);
        }

        [Fact]
        public async Task Cycle_pause_does_not_request_unpause_when_pause_request_is_rejected()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var user = new UserData("failed-cycle-pair");
            var pair = CreateStateOnlyPair(user, engine);
            var pauseService = new PairPauseService(
                NullLogger<PairPauseService>.Instance, uid => uid == user.UID ? pair : null);
            List<bool> requests = [];

            var result = await pauseService.CyclePauseAsync(user.UID, (paused, _) =>
            {
                requests.Add(paused);
                return Task.FromResult(false);
            }, CancellationToken.None);

            Assert.Equal(PairPauseCycleResult.PauseRequestFailed, result);
            Assert.Equal([true], requests);
        }

        [Fact]
        public async Task Canceling_one_of_three_pause_cycles_retires_only_that_pairs_optimistic_state()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var entries = Enumerable.Range(0, 3)
                .Select(index =>
                {
                    var user = new UserData($"cancelled-cycle-pair-{index}");
                    var pair = CreateStateOnlyPair(user, engine);
                    var handler = new ThresholdSimulatingPairHandler(pair, user);
                    AttachReadyRuntime(pair, handler);
                    return (User: user, Pair: pair, Handler: handler);
                })
                .ToArray();
            var pairs = entries.ToDictionary(static entry => entry.User.UID, static entry => entry.Pair,
                StringComparer.Ordinal);
            var pauseService = new PairPauseService(
                NullLogger<PairPauseService>.Instance, uid => pairs.GetValueOrDefault(uid));
            var requests = Channel.CreateUnbounded<(string Uid, bool Paused)>();
            var connectionLifetimes = entries.Select(static _ => new CancellationTokenSource()).ToArray();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            try
            {
                var cycles = entries.Select((entry, index) => pauseService.CyclePauseAsync(entry.User.UID,
                        async (paused, cancellationToken) =>
                        {
                            pauseService.TryTrackPauseRequest(entry.User.UID, paused);
                            await requests.Writer.WriteAsync((entry.User.UID, paused), cancellationToken);
                            return true;
                        }, connectionLifetimes[index].Token))
                    .ToArray();

                var initialRequests = new Dictionary<string, bool>(StringComparer.Ordinal);
                for (var index = 0; index < entries.Length; index++)
                {
                    var request = await requests.Reader.ReadAsync(timeout.Token);
                    initialRequests.Add(request.Uid, request.Paused);
                }

                Assert.Equal(entries.Select(static entry => entry.User.UID).Order(), initialRequests.Keys.Order());
                Assert.All(initialRequests.Values, Assert.True);
                Assert.All(entries, static entry => Assert.True(entry.Handler.IsPaused));

                connectionLifetimes[1].Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cycles[1]);

                Assert.True(entries[0].Handler.IsPaused);
                Assert.False(entries[1].Handler.IsPaused);
                Assert.True(entries[2].Handler.IsPaused);
                Assert.False(cycles[0].IsCompleted);
                Assert.False(cycles[2].IsCompleted);
                Assert.All(entries, static entry => Assert.False(entry.Pair.UserPair.OwnPermissions.IsPaused()));
                Assert.False(requests.Reader.TryRead(out _));

                connectionLifetimes[0].Cancel();
                connectionLifetimes[2].Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cycles[0]);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cycles[2]);
                Assert.All(entries, static entry => Assert.False(entry.Handler.IsPaused));
            }
            finally
            {
                foreach (var lifetime in connectionLifetimes)
                {
                    lifetime.Cancel();
                    lifetime.Dispose();
                }
            }
        }

        private static async Task<bool> WriteAcceptedRequestAsync(ChannelWriter<bool> writer, bool paused,
            CancellationToken cancellationToken)
        {
            await writer.WriteAsync(paused, cancellationToken);
            return true;
        }

        private static PairReceivedUpdate FullUpdate(UserData user, CharacterSyncAlgebra algebra, CharacterData data)
        {
            return PairReceivedUpdate.Replace(user, algebra.ImportFull(data));
        }

        private static CharacterData ExpensiveData(string title)
        {
            return new CharacterData
            {
                HonorificData = title,
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] =
                    [
                        new FileReplacementData { Hash = new string('A', 64), GamePaths = ["chara/equipment/expensive.tex"] }
                    ]
                }
            };
        }

        private static CharacterData SafeData(string title)
        {
            return new CharacterData { HonorificData = title };
        }

        private static Pair CreateStateOnlyPair(UserData user, CharacterSyncAlgebra syncAlgebra)
        {
            return new Pair(NullLogger<Pair>.Instance,
                new UserFullPairDto(user, IndividualPairStatus.Bidirectional, [], UserPermissions.NoneSet,
                    UserPermissions.NoneSet), null!, null!, null!, null!, syncAlgebra);
        }

        private static void AttachReadyRuntime(Pair pair, IPairHandler handler)
        {
            var runtime = typeof(Pair).GetField("_runtime", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pair)!;
            var slotType = runtime.GetType().GetNestedType("PairRuntimeSlot", BindingFlags.NonPublic)!;
            var slot = Activator.CreateInstance(slotType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [handler], null)!;
            slotType.GetField("Ready", BindingFlags.Instance | BindingFlags.Public)!.SetValue(slot, true);
            runtime.GetType().GetField("_currentSlot", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(runtime,
                slot);
        }

        private static ServiceProvider BuildMetadataComposition()
        {
            var services = new ServiceCollection();
            services.AddTestSyncIntegrations();
            return services.BuildServiceProvider(true);
        }

        private sealed class ThresholdSimulatingPairHandler(Pair pair, UserData userData) : IPairHandler
        {
            public string Ident => userData.UID;
            public bool Initialized => true;
            public bool IsVisible => true;
            public bool ScheduledForDeletion { get; set; }
            public long LastAppliedDataBytes => -1;
            public PairTriangleMetrics? Triangles => null;
            public string PlayerName => "Threshold Test Pair";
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
            public UserData UserData => userData;
            public bool IsPaused { get; private set; }
            public bool IsDirectlyPaired => true;
            public bool HasStickyPermissions => false;
            public long LastAppliedApproximateVRAMBytes { get; set; }
            public long LastAppliedApproximateEffectiveVRAMBytes { get; set; }
            public long LastAppliedDataTris { get; set; }
            public long LastAppliedApproximateEffectiveTris { get; set; }
            public int ApplyCalls { get; private set; }
            public int AutoPauseRequests { get; private set; }
            public int RemoteBaselineInvalidations { get; private set; }

            public bool IsCurrentHeightThresholdState(string? inputFingerprint)
            {
                return true;
            }

            public PairHeightThresholdDebugInfo GetHeightThresholdDebugInfo()
            {
                return PairHeightThresholdDebugInfo.Empty;
            }

            public Task InitializeAsync(CancellationToken cancellationToken = default)
            {
                return Task.CompletedTask;
            }

            public void ApplyLastReceivedData(bool forced = false)
            {
                ApplyCalls++;
                var data = Assert.IsType<CharacterData>(pair.LastReceivedCharacterData);
                if (data.FileReplacements.TryGetValue(ObjectKind.Player, out var replacements) && replacements.Count > 0)
                {
                    AutoPauseRequests++;
                }
            }

            public void InvalidateRemoteBaseline()
            {
                RemoteBaselineInvalidations++;
            }

            public Task RetireAsync(string reason)
            {
                return Task.CompletedTask;
            }

            public void SetUploading(bool uploading) { }

            public Task SetPaused(bool paused)
            {
                IsPaused = paused;
                if (!paused && pair.HasReceivedState)
                {
                    ApplyLastReceivedData();
                }

                return Task.CompletedTask;
            }

            public PairVisibilityDebugInfo GetVisibilityDebugInfo()
            {
                return PairVisibilityDebugInfo.Empty;
            }

            public Dictionary<string, object?>? GetDownloadManagerDiagnostics()
            {
                return null;
            }

            public PairApplyMetricsInfo GetApplyMetrics()
            {
                return PairApplyMetricsInfo.Empty;
            }

            public Task RefreshRenderedSkeletonSnapshotAsync()
            {
                return Task.CompletedTask;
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