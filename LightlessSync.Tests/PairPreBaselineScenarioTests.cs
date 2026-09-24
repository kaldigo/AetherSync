using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;

namespace LightlessSync.Tests
{
    public sealed class PairPreBaselineScenarioTests
    {
        [Fact]
        public void Deltas_received_before_the_full_baseline_replay_in_arrival_order()
        {
            using var provider = BuildMetadataComposition();
            var user = new UserData("pair-under-test");
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var pair = CreateStateOnlyPair(user, engine);

            pair.ApplyReceivedUpdate(VisualUpdate(user, engine, PairChangeType.Glamourer, "pending-glamourer"));
            pair.ApplyReceivedUpdate(VisualUpdate(user, engine, PairChangeType.Glamourer, string.Empty));
            pair.ApplyReceivedUpdate(ModUpdate(user, engine,
                new PairModDeltaDto
                {
                    FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Player] = [Replacement('b', "chara/equipment/pending.tex")]
                    }
                }, "pending-manipulation"));

            Assert.False(pair.HasReceivedState);
            Assert.Null(pair.LastReceivedCharacterData);

            pair.ApplyReceivedUpdate(FullUpdate(user, engine,
                new CharacterData
                {
                    GlamourerData = new Dictionary<ObjectKind, string> { [ObjectKind.Player] = "baseline-glamourer" },
                    ManipulationData = "baseline-manipulation",
                    FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Player] = [Replacement('a', "chara/equipment/baseline.tex")]
                    }
                }));

            Assert.True(pair.HasReceivedState);
            var reconstructed = Assert.IsType<CharacterData>(pair.LastReceivedCharacterData);
            Assert.DoesNotContain(ObjectKind.Player, reconstructed.GlamourerData);
            Assert.Equal("pending-manipulation", reconstructed.ManipulationData);
            Assert.Equal(Hash('b'), Assert.Single(reconstructed.FileReplacements[ObjectKind.Player]).Hash);
        }

        [Fact]
        public void More_than_thirty_two_prebaseline_deltas_preserve_a_field_touched_only_by_the_first()
        {
            using var provider = BuildMetadataComposition();
            var user = new UserData("pair-under-test");
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var pair = CreateStateOnlyPair(user, engine);
            var pending = new PendingInboundUpdateBuffer(NullLogger.Instance, engine);

            pending.Buffer(PairReceivedUpdate.ApplyPatch(user, engine.ImportVisualPatch(new PairVisualDeltaDto([
                new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.Honorific, "first-only honorific"),
                new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.Glamourer, "pending glamourer 0")
            ]))));
            for (var index = 1; index <= 40; index++)
            {
                pending.Buffer(VisualUpdate(user, engine, PairChangeType.Glamourer, $"pending glamourer {index}"));
            }

            pending.Buffer(FullUpdate(user, engine,
                new CharacterData
                {
                    HonorificData = "baseline honorific",
                    GlamourerData = new Dictionary<ObjectKind, string> { [ObjectKind.Player] = "baseline glamourer" }
                }));
            Assert.True(pending.TryDrain(user.UID, out var buffered));
            pair.ApplyReceivedUpdate(buffered);

            var reconstructed = Assert.IsType<CharacterData>(pair.LastReceivedCharacterData);
            Assert.Equal("first-only honorific", reconstructed.HonorificData);
            Assert.Equal("pending glamourer 40", reconstructed.GlamourerData[ObjectKind.Player]);
        }

        [Fact]
        public void Interleaved_prebaseline_updates_for_three_pairs_drain_without_cross_pair_contamination()
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var users = Enumerable.Range(0, 3).Select(index => new UserData($"pending-pair-{index}")).ToArray();
            var pairs = users.ToDictionary(static user => user.UID, user => CreateStateOnlyPair(user, engine),
                StringComparer.Ordinal);
            var pending = new PendingInboundUpdateBuffer(NullLogger.Instance, engine);

            pending.Buffer(VisualUpdate(users[0], engine, PairChangeType.Honorific, "a-title-1"));
            pending.Buffer(VisualUpdate(users[1], engine, PairChangeType.Glamourer, "b-glamour"));
            pending.Buffer(VisualUpdate(users[2], engine, PairChangeType.Honorific, "c-title"));
            pending.Buffer(VisualUpdate(users[1], engine, PairChangeType.Honorific, "b-title"));
            pending.Buffer(VisualUpdate(users[0], engine, PairChangeType.Honorific, "a-title-2"));
            pending.Buffer(VisualUpdate(users[2], engine, PairChangeType.Honorific, string.Empty));

            foreach (var user in users.Reverse())
            {
                pending.Buffer(FullUpdate(user, engine,
                    new CharacterData
                    {
                        HonorificData = $"baseline-{user.UID}",
                        GlamourerData = new Dictionary<ObjectKind, string>
                        {
                            [ObjectKind.Player] = $"baseline-glamour-{user.UID}"
                        }
                    }));
            }

            foreach (var user in new[] { users[1], users[0], users[2] })
            {
                Assert.True(pending.TryDrain(user.UID, out var buffered));
                pairs[user.UID].ApplyReceivedUpdate(buffered);
                Assert.False(pending.TryDrain(user.UID, out _));
            }

            var first = Assert.IsType<CharacterData>(pairs[users[0].UID].LastReceivedCharacterData);
            Assert.Equal("a-title-2", first.HonorificData);
            Assert.Equal($"baseline-glamour-{users[0].UID}", first.GlamourerData[ObjectKind.Player]);

            var second = Assert.IsType<CharacterData>(pairs[users[1].UID].LastReceivedCharacterData);
            Assert.Equal("b-title", second.HonorificData);
            Assert.Equal("b-glamour", second.GlamourerData[ObjectKind.Player]);

            var third = Assert.IsType<CharacterData>(pairs[users[2].UID].LastReceivedCharacterData);
            Assert.Equal(string.Empty, third.HonorificData);
            Assert.Equal($"baseline-glamour-{users[2].UID}", third.GlamourerData[ObjectKind.Player]);
        }

        [Fact]
        public void Same_value_updates_are_no_ops()
        {
            using var provider = BuildMetadataComposition();
            var user = new UserData("pair-under-test");
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var pair = CreateStateOnlyPair(user, engine);
            var handler = new RecordingPairHandler();
            AttachReadyRuntime(pair, handler);
            var pulsar = new PulsarData { CurrentHash = Hash('p'), Cursor = "same playback" };

            pair.ApplyReceivedUpdate(VisualUpdate(user, engine, PairChangeType.Pulsar, PulsarIntegration.Encode(pulsar)));
            var callsBeforeBaseline = handler.ApplyCurrentReceivedStateCalls;
            pair.ApplyReceivedUpdate(FullUpdate(user, engine, new CharacterData { PulsarData = pulsar }));
            var callsAfterFull = handler.ApplyCurrentReceivedStateCalls;
            Assert.Equal(callsBeforeBaseline + 1, callsAfterFull);

            pair.ApplyReceivedUpdate(FullUpdate(user, engine, new CharacterData { PulsarData = pulsar }));
            pair.ApplyReceivedUpdate(VisualUpdate(user, engine, PairChangeType.Pulsar, PulsarIntegration.Encode(pulsar)));

            Assert.Equal(callsAfterFull, handler.ApplyCurrentReceivedStateCalls);
        }

        [Fact]
        public void Unchanged_inbound_full_state_clears_uploading_without_forcing_a_realization()
        {
            using var provider = BuildMetadataComposition();
            var user = new UserData("uploading-pair");
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var pair = CreateStateOnlyPair(user, engine);
            var handler = new RecordingPairHandler();
            AttachReadyRuntime(pair, handler);
            var update = FullUpdate(user, engine, new CharacterData { HonorificData = "unchanged" });

            pair.ApplyReceivedUpdate(update);
            var applyCalls = handler.ApplyCurrentReceivedStateCalls;
            pair.SetIsUploading();

            Assert.True(handler.IsUploading);

            pair.ApplyReceivedUpdate(update);

            Assert.False(handler.IsUploading);
            Assert.Equal(applyCalls, handler.ApplyCurrentReceivedStateCalls);
        }

        [Fact]
        public void Optimization_forced_reapply_replays_current_desired_state()
        {
            using var provider = BuildMetadataComposition();
            var user = new UserData("pair-under-test");
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var pair = CreateStateOnlyPair(user, engine);
            var handler = new RecordingPairHandler();
            AttachReadyRuntime(pair, handler);
            var pulsar = new PulsarData { CurrentHash = Hash('p'), Cursor = "current playback" };

            pair.ApplyReceivedUpdate(FullUpdate(user, engine, new CharacterData { PulsarData = pulsar }));
            var callsBeforeReapply = handler.ApplyCurrentReceivedStateCalls;

            PairOptimizationService.ReapplyPair(pair);

            Assert.Equal(callsBeforeReapply + 1, handler.ApplyCurrentReceivedStateCalls);
            Assert.True(handler.LastForceApplyCustomization);
            Assert.Equal("current playback",
                Assert.IsType<CharacterData>(pair.LastReceivedCharacterData).PulsarData?.Cursor);
        }

        [Fact]
        public void Normal_reconciliation_neither_forces_replay_nor_masquerades_as_new_data()
        {
            using var provider = BuildMetadataComposition();
            var user = new UserData("pair-under-test");
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var pair = CreateStateOnlyPair(user, engine);
            var handler = new RecordingPairHandler();
            AttachReadyRuntime(pair, handler);

            pair.ApplyReceivedUpdate(FullUpdate(user, engine, new CharacterData { HonorificData = "desired title" }));
            var receivedAt = Assert.IsType<DateTime>(pair.LastDataReceivedAt);
            var callsBeforeReconciliation = handler.ApplyCurrentReceivedStateCalls;

            pair.ApplyLastReceivedData();

            Assert.Equal(callsBeforeReconciliation + 1, handler.ApplyCurrentReceivedStateCalls);
            Assert.False(handler.LastForceApplyCustomization);
            Assert.Equal(receivedAt, pair.LastDataReceivedAt);
        }

        [Fact]
        public async Task Runtime_effect_cleanup_preserves_raw_desired_state()
        {
            using var provider = BuildMetadataComposition();
            var user = new UserData("pair-under-test");
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            using var disposalService = new PairRuntimeDisposalService(NullLogger<PairRuntimeDisposalService>.Instance);
            var pair = CreateStateOnlyPair(user, engine, disposalService);
            var handler = new RecordingPairHandler();
            AttachReadyRuntime(pair, handler);
            pair.ApplyReceivedUpdate(FullUpdate(user, engine, new CharacterData { HonorificData = "retained desired" }));
            pair.SetUseOriginalTextureOverrides([Hash('t')], true);
            var receivedAt = pair.LastDataReceivedAt;

            await pair.ClearRuntimeEffectsAsync("compatibility suspension");
            await disposalService.ShutdownAsync();

            Assert.Equal("retained desired", Assert.IsType<CharacterData>(pair.LastReceivedCharacterData).HonorificData);
            Assert.Equal(receivedAt, pair.LastDataReceivedAt);
            Assert.True(pair.ShouldUseOriginalTexture(Hash('t')));
            Assert.Equal(1, handler.RetireAsyncCalls);
        }

        private static PairReceivedUpdate FullUpdate(UserData user, CharacterSyncAlgebra algebra, CharacterData data)
        {
            return PairReceivedUpdate.Replace(user, algebra.ImportFull(data));
        }

        private static PairReceivedUpdate VisualUpdate(UserData user, CharacterSyncAlgebra algebra, PairChangeType type,
            string data)
        {
            return PairReceivedUpdate.ApplyPatch(user, algebra.ImportVisualPatch(new PairVisualDeltaDto([
                new PairVisualDeltaEntryDto(ObjectKind.Player, type, data)
            ])));
        }

        private static PairReceivedUpdate ModUpdate(UserData user, CharacterSyncAlgebra algebra, PairModDeltaDto mod,
            string manipulation)
        {
            return PairReceivedUpdate.ApplyPatch(user, algebra.ImportPatch(new PairVisualDeltaDto([
                new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.Manipulation, manipulation)
            ]), mod));
        }

        private static Pair CreateStateOnlyPair(UserData user, CharacterSyncAlgebra syncAlgebra,
            PairRuntimeDisposalService? runtimeDisposalService = null)
        {
            // This test never creates a pair handler, so its factory and disposal
            // service are unused while incoming state still passes through Pair.
            return new Pair(NullLogger<Pair>.Instance,
                new UserFullPairDto(user, IndividualPairStatus.Bidirectional, [], UserPermissions.NoneSet,
                    UserPermissions.NoneSet), null!, null!, runtimeDisposalService!, null!, syncAlgebra);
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

        private static FileReplacementData Replacement(char value, params string[] gamePaths)
        {
            return new FileReplacementData { Hash = Hash(value), GamePaths = gamePaths };
        }

        private static string Hash(char value)
        {
            return new string(char.ToUpperInvariant(value), 64);
        }

        private sealed class RecordingPairHandler : IPairHandler
        {
            public string Ident => "visibility-epoch-scenario";
            public bool Initialized => true;
            public bool IsVisible => true;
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
            public UserData UserData { get; } = new("visibility-epoch-scenario");
            public bool IsPaused => false;
            public bool IsDirectlyPaired => true;
            public bool HasStickyPermissions => false;
            public long LastAppliedApproximateVRAMBytes { get; set; }
            public long LastAppliedApproximateEffectiveVRAMBytes { get; set; }
            public long LastAppliedDataTris { get; set; }
            public long LastAppliedApproximateEffectiveTris { get; set; }
            public int ApplyCurrentReceivedStateCalls { get; private set; }
            public bool LastForceApplyCustomization { get; private set; }
            public int RetireAsyncCalls { get; private set; }
            public bool IsUploading { get; private set; }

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
                ApplyCurrentReceivedStateCalls++;
                LastForceApplyCustomization = forced;
            }

            public void InvalidateRemoteBaseline() { }

            public Task RetireAsync(string reason)
            {
                RetireAsyncCalls++;
                return Task.CompletedTask;
            }

            public void SetUploading(bool uploading)
            {
                IsUploading = uploading;
            }

            public Task SetPaused(bool paused)
            {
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