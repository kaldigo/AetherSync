using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Integrations;
using Microsoft.Extensions.Logging.Abstractions;

namespace LightlessSync.Tests
{
    public sealed class PlayerDataFactoryIncrementalCaptureScenarioTests
    {
        [Fact]
        public async Task Incremental_capture_composes_active_sources_and_reports_follow_up_metadata()
        {
            LocalCaptureResult honorificResult = default;
            LocalCaptureResult modResult = default;
            var honorific = new ScriptedIntegration([HonorificIntegration.FieldDefinition],
                _ => ValueTask.FromResult(honorificResult));
            var penumbra = new ScriptedIntegration([PenumbraIntegration.ModdedPathsDefinition],
                _ => ValueTask.FromResult(modResult));
            CharacterFieldIntegration[] sources = [honorific, penumbra];
            var algebra = TestCharacterIntegrationComposition.CreateEngine(sources);
            honorificResult = new LocalCaptureResult(HonorificIntegration.FieldDefinition.CreatePatch("new-title"),
                fullCaptureRequiredKinds: ObjectKindSet.From(ObjectKind.MinionOrMount));
            var modKey = new CharacterFieldKey(PairChangeType.ModdedPaths, ObjectKind.Player);
            modResult = new LocalCaptureResult(algebra.CreatePatch(CharacterSyncSnapshot.Empty, [modKey]),
                new Dictionary<ObjectKind, LocalModCaptureSidecar> { [ObjectKind.Player] = LocalModCaptureSidecar.Empty });
            honorific.Activate();
            penumbra.Activate();

            var baselineBuilder = new CharacterSyncBuilder();
            baselineBuilder.SetString(PairChangeType.Honorific, ObjectKind.Player, "old-title");
            var baseline = baselineBuilder.Build();
            var oldSidecar = new LocalModCaptureSidecar([]);
            var currentSidecars = new Dictionary<ObjectKind, LocalModCaptureSidecar> { [ObjectKind.Player] = oldSidecar };
            var factory = new PlayerDataFactory(NullLogger<PlayerDataFactory>.Instance, sources, algebra);

            var captured = await factory.CaptureIncrementalAsync(baseline, currentSidecars, Environment(),
                CancellationToken.None);

            Assert.Equal("new-title", captured.Snapshot.GetString(PairChangeType.Honorific, ObjectKind.Player));
            Assert.Contains(ObjectKind.MinionOrMount, captured.FullCaptureRequiredKinds);
            Assert.Contains(ObjectKind.Player, captured.PatchedModKinds);
            Assert.Empty(captured.RetrySources);
            Assert.NotSame(currentSidecars, captured.ModSidecars);
            Assert.Same(oldSidecar, currentSidecars[ObjectKind.Player]);
            Assert.Equal("old-title", baseline.GetString(PairChangeType.Honorific, ObjectKind.Player));
        }

        [Fact]
        public async Task Incremental_failures_preserve_fields_then_recovery_converges_both_sources()
        {
            var recovered = false;
            var unavailable = new ScriptedIntegration([SimpleHeelsIntegration.FieldDefinition],
                _ => recovered
                    ? ValueTask.FromResult(
                        new LocalCaptureResult(SimpleHeelsIntegration.FieldDefinition.CreatePatch("new-heels")))
                    : ValueTask.FromException<LocalCaptureResult>(new OptionalPluginUnavailableForCaptureException(
                        "Simple Heels", IpcConnectionState.PluginDisabled)));
            var failed = new ScriptedIntegration([MoodlesIntegration.FieldDefinition],
                _ => recovered
                    ? ValueTask.FromResult(
                        new LocalCaptureResult(MoodlesIntegration.FieldDefinition.CreatePatch("new-moodles")))
                    : ValueTask.FromException<LocalCaptureResult>(new InvalidOperationException("Moodles capture failed")));
            CharacterFieldIntegration[] sources = [unavailable, failed];
            var algebra = TestCharacterIntegrationComposition.CreateEngine(sources);
            unavailable.Activate();
            failed.Activate();
            var baselineBuilder = new CharacterSyncBuilder();
            baselineBuilder.SetString(PairChangeType.Heels, ObjectKind.Player, "old-heels");
            baselineBuilder.SetString(PairChangeType.Moodles, ObjectKind.Player, "old-moodles");
            var baseline = baselineBuilder.Build();
            var factory = new PlayerDataFactory(NullLogger<PlayerDataFactory>.Instance, sources, algebra);

            var captured = await factory.CaptureIncrementalAsync(baseline,
                new Dictionary<ObjectKind, LocalModCaptureSidecar>(), Environment(), CancellationToken.None);

            Assert.True(captured.Snapshot.SemanticallyEquals(baseline));
            Assert.Same(failed, Assert.Single(captured.RetrySources));
            Assert.DoesNotContain(unavailable, captured.RetrySources);
            Assert.True(captured.FullCaptureRequiredKinds.IsEmpty);
            Assert.True(captured.PatchedModKinds.IsEmpty);

            unavailable.CaptureSlot.CompleteActive(DateTimeOffset.UtcNow);
            failed.CaptureSlot.CompleteActive(DateTimeOffset.UtcNow);
            recovered = true;
            unavailable.Activate();
            failed.Activate();

            var converged = await factory.CaptureIncrementalAsync(captured.Snapshot, captured.ModSidecars, Environment(),
                CancellationToken.None);

            Assert.Equal("new-heels", converged.Snapshot.GetString(PairChangeType.Heels, ObjectKind.Player));
            Assert.Equal("new-moodles", converged.Snapshot.GetString(PairChangeType.Moodles, ObjectKind.Player));
            Assert.Empty(converged.RetrySources);
        }

        [Fact]
        public async Task Owner_cancellation_aborts_incremental_capture_without_returning_a_candidate()
        {
            var captureStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocked = new ScriptedIntegration([HonorificIntegration.FieldDefinition], async cancellationToken =>
            {
                captureStarted.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return LocalCaptureResult.Empty;
            });
            CharacterFieldIntegration[] sources = [blocked];
            var algebra = TestCharacterIntegrationComposition.CreateEngine(sources);
            var factory = new PlayerDataFactory(NullLogger<PlayerDataFactory>.Instance, sources, algebra);
            blocked.Activate();
            using var ownerCancellation = new CancellationTokenSource();
            LocalIncrementalCaptureResult? candidate = null;

            var attempt = CaptureCandidateAsync();
            await captureStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ownerCancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Null(candidate);

            async Task CaptureCandidateAsync()
            {
                candidate = await factory.CaptureIncrementalAsync(CharacterSyncSnapshot.Empty,
                    new Dictionary<ObjectKind, LocalModCaptureSidecar>(), Environment(), ownerCancellation.Token);
            }
        }

        private static ILocalCaptureEnvironment Environment()
        {
            return new TestLocalCaptureEnvironment(static (_, _) => ValueTask.FromResult(true),
                static (snapshot, sidecars) => new LocalCaptureContext(snapshot,
                    new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = (nint)0x1234 }, currentModSidecars: sidecars));
        }

        private sealed class ScriptedIntegration(
            IReadOnlyList<CharacterFieldDefinition> fields,
            Func<CancellationToken, ValueTask<LocalCaptureResult>> capture) : CharacterFieldIntegration(fields)
        {
            private readonly ScriptedCaptureSlot _slot = new(capture);

            public override string DisplayName => "Scripted";
            public override LocalCaptureSlot CaptureSlot => _slot;

            public void Activate()
            {
                _slot.Activate();
            }

            public override void Subscribe(LocalChangeSubscriptionContext context) { }
        }

        private sealed class ScriptedCaptureSlot(Func<CancellationToken, ValueTask<LocalCaptureResult>> capture)
            : LocalCaptureSlot(0)
        {
            public void Activate()
            {
                lock (Gate)
                {
                    MarkPendingUnderLock(DateTimeOffset.MinValue);
                }

                if (!TryBegin(DateTimeOffset.MaxValue))
                {
                    throw new InvalidOperationException("The scripted capture slot could not become active.");
                }
            }

            protected override void MovePendingToActiveUnderLock() { }
            protected override void MergeActiveIntoPendingUnderLock() { }
            protected override void ClearActiveUnderLock() { }

            protected override ValueTask<LocalCaptureResult> CaptureActiveCoreAsync(LocalCaptureContext context,
                CancellationToken cancellationToken)
            {
                return capture(cancellationToken);
            }

            public override ValueTask<LocalCaptureResult> CaptureFullAsync(ObjectKindSet capturableObjectKinds,
                LocalCaptureContext context, CancellationToken cancellationToken)
            {
                return ValueTask.FromResult(LocalCaptureResult.Empty);
            }
        }
    }
}