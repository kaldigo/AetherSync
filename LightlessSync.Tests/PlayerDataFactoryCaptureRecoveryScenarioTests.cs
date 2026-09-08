using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging.Abstractions;

namespace LightlessSync.Tests
{
    public sealed class PlayerDataFactoryCaptureRecoveryScenarioTests
    {
        private static readonly DateTimeOffset Start = new(2026, 8, 20, 12, 0, 0, TimeSpan.Zero);

        [Fact]
        public async Task Optional_failure_against_an_empty_baseline_commits_other_fields_and_later_recovery_converges()
        {
            var failHonorific = true;
            var capturedTitle = "first-recovered-title";
            var honorific = new HonorificIntegration(new TestHonorificCharacterIpc
            {
                CaptureTitle = _ => failHonorific
                    ? ValueTask.FromException<string>(new InvalidOperationException("Honorific capture failed"))
                    : ValueTask.FromResult(capturedTitle)
            });
            var heels = new SimpleHeelsIntegration(new TestSimpleHeelsCharacterIpc
            {
                CaptureOffset = static _ => ValueTask.FromResult("captured-heels")
            });
            var penumbra = new PenumbraIntegration(
                new TestPenumbraCapture
                {
                    Capture = static (_, objectKinds, _, includeManipulation, _) => Task.FromResult(
                        new PenumbraCaptureResult(
                            objectKinds.ToDictionary(static kind => kind, static _ => CreateSidecar()),
                            includeManipulation ? "captured-manipulation" : string.Empty))
                }, new TestPenumbraRealization(), new CacheLeaseRegistry());
            CharacterFieldIntegration[] integrations =
            [
                heels,
                honorific,
                penumbra
            ];
            var captureSources = TestCharacterIntegrationComposition.CreateCaptureSources(integrations);
            var engine = TestCharacterIntegrationComposition.CreateEngine(integrations);

            var partial = await CaptureAsync(captureSources, engine, CharacterSyncSnapshot.Empty);

            Assert.DoesNotContain(honorific, partial.SuccessfulSources);
            Assert.Contains(heels, partial.SuccessfulSources);
            Assert.Contains(penumbra, partial.SuccessfulSources);
            Assert.Equal(string.Empty, partial.Snapshot.GetString(PairChangeType.Honorific, ObjectKind.Player));
            Assert.Equal("captured-heels", partial.Snapshot.GetString(PairChangeType.Heels, ObjectKind.Player));
            Assert.Equal("captured-manipulation",
                partial.Snapshot.GetString(PairChangeType.Manipulation, ObjectKind.Player));
            Assert.Single(partial.Snapshot.GetFiles(PairChangeType.ModdedPaths, ObjectKind.Player));
            Assert.Single(partial.ModSidecars[ObjectKind.Player].PhysicalReplacements);

            failHonorific = false;
            var recovered = await CaptureAsync(captureSources, engine, partial.Snapshot, partial.ModSidecars);

            Assert.Equal("first-recovered-title", recovered.Snapshot.GetString(PairChangeType.Honorific, ObjectKind.Player));
            Assert.Equal("captured-heels", recovered.Snapshot.GetString(PairChangeType.Heels, ObjectKind.Player));
            Assert.Single(recovered.ModSidecars[ObjectKind.Player].PhysicalReplacements);

            capturedTitle = "latest-recovered-title";
            var latest = await CaptureAsync(captureSources, engine, recovered.Snapshot, recovered.ModSidecars);

            Assert.Equal("latest-recovered-title", latest.Snapshot.GetString(PairChangeType.Honorific, ObjectKind.Player));
            Assert.Equal("captured-heels", latest.Snapshot.GetString(PairChangeType.Heels, ObjectKind.Player));
            Assert.Single(latest.ModSidecars[ObjectKind.Player].PhysicalReplacements);
        }

        [Fact]
        public async Task Owner_cancellation_inside_an_optional_source_aborts_the_full_capture()
        {
            var captureStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var integrations = CreateCancellationIntegrations(captureStarted);
            var captureSources = TestCharacterIntegrationComposition.CreateCaptureSources(integrations);
            var engine = TestCharacterIntegrationComposition.CreateEngine(integrations);
            using var ownerCancellation = new CancellationTokenSource();
            LocalFullCaptureResult? candidate = null;

            var attempt = CaptureCandidateAsync();
            await captureStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ownerCancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Null(candidate);

            async Task CaptureCandidateAsync()
            {
                candidate = await CaptureAsync(captureSources, engine, CharacterSyncSnapshot.Empty,
                    cancellationToken: ownerCancellation.Token);
            }
        }

        [Fact]
        public async Task Per_object_timeout_inside_an_optional_source_aborts_the_full_capture()
        {
            var captureStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var integrations = CreateCancellationIntegrations(captureStarted);
            var captureSources = TestCharacterIntegrationComposition.CreateCaptureSources(integrations);
            var engine = TestCharacterIntegrationComposition.CreateEngine(integrations);
            LocalFullCaptureResult? candidate = null;

            var attempt = CaptureCandidateAsync();
            await captureStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Null(candidate);

            async Task CaptureCandidateAsync()
            {
                candidate = await CaptureAsync(captureSources, engine, CharacterSyncSnapshot.Empty,
                    perObjectTimeout: TimeSpan.FromMilliseconds(150));
            }
        }

        [Fact]
        public async Task Failed_optional_full_capture_leaves_a_newer_integration_event_eligible()
        {
            var fullCaptureStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFullCapture = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var queryCount = 0;
            var honorific = new HonorificIntegration(new TestHonorificCharacterIpc
            {
                CaptureTitle = async _ =>
                {
                    queryCount++;
                    fullCaptureStarted.TrySetResult(true);
                    await releaseFullCapture.Task;
                    throw new InvalidOperationException("Honorific capture failed");
                }
            });
            var slot = honorific.CaptureSlot;
            var subscriptions = new TestSubscriptionSink();
            var subscriptionContext = new LocalChangeSubscriptionContext(subscriptions, static _ => { });
            subscriptionContext.Attach(slot);
            honorific.Subscribe(subscriptionContext);
            var actor = new LocalCaptureActorState([slot], TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(5));
            var captureSources = TestCharacterIntegrationComposition.CreateCaptureSources([honorific]);
            var engine = TestCharacterIntegrationComposition.CreateEngine([honorific]);

            subscriptions.Publish(new HonorificMessage("older-event"));
            actor.InvalidateFull(ObjectKindSet.From(ObjectKind.Player), Start);
            var fullAttempt = actor.TryBegin(Start, false, true, true);
            Assert.Equal(LocalCaptureActorAttemptKind.Full, fullAttempt.Kind);
            Assert.True(fullAttempt.CoversPendingBaselineChanges);

            var capture = CaptureAsync(captureSources, engine, CharacterSyncSnapshot.Empty);
            await fullCaptureStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            subscriptions.Publish(new HonorificMessage("newer-event"));
            releaseFullCapture.TrySetResult(true);

            var partial = await capture.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(string.Empty, partial.Snapshot.GetString(PairChangeType.Honorific, ObjectKind.Player));
            Assert.DoesNotContain(honorific, partial.SuccessfulSources);
            actor.CompleteFull(fullAttempt, true, Start.AddMilliseconds(1));

            var incrementalAttempt = actor.TryBegin(DateTimeOffset.MaxValue, true, true, true);
            Assert.Equal(LocalCaptureActorAttemptKind.Incremental, incrementalAttempt.Kind);
            var incremental = await slot.CaptureActiveAsync(EmptyContext(), CancellationToken.None);

            Assert.True(incremental.Patch.TryGetString(PairChangeType.Honorific, ObjectKind.Player, out var title));
            Assert.Equal("newer-event", title);
            Assert.Equal(1, queryCount);
            slot.CompleteActive(Start.AddMinutes(1));
            actor.CompleteIncremental();
            Assert.False(actor.HasWork);
        }

        private static CharacterFieldIntegration[] CreateCancellationIntegrations(TaskCompletionSource<bool> captureStarted)
        {
            return
            [
                new SimpleHeelsIntegration(new TestSimpleHeelsCharacterIpc
                {
                    CaptureOffset = static _ => ValueTask.FromResult("captured-before-cancellation")
                }),
                new HonorificIntegration(new TestHonorificCharacterIpc
                {
                    CaptureTitle = async cancellationToken =>
                    {
                        captureStarted.TrySetResult(true);
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                        return "unreachable";
                    }
                })
            ];
        }

        private static Task<LocalFullCaptureResult> CaptureAsync(IReadOnlyList<CharacterFieldIntegration> captureSources,
            CharacterSyncAlgebra algebra, CharacterSyncSnapshot baseline,
            IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar>? sidecars = null,
            CancellationToken cancellationToken = default, TimeSpan? perObjectTimeout = null)
        {
            var factory = new PlayerDataFactory(NullLogger<PlayerDataFactory>.Instance, captureSources, algebra);
            var environment = new TestLocalCaptureEnvironment(static (_, _) => ValueTask.FromResult(true),
                static (snapshot, currentSidecars) => new LocalCaptureContext(snapshot,
                    new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = (nint)0x1234 },
                    currentModSidecars: currentSidecars));
            return factory.CaptureFullDetachedAsync(baseline,
                sidecars ?? new Dictionary<ObjectKind, LocalModCaptureSidecar>(), ObjectKindSet.From(ObjectKind.Player),
                environment, cancellationToken, perObjectTimeout);
        }

        private static LocalCaptureContext EmptyContext()
        {
            return new LocalCaptureContext(CharacterSyncSnapshot.Empty,
                new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = (nint)0x1234 });
        }

        private static LocalModCaptureSidecar CreateSidecar()
        {
            return new LocalModCaptureSidecar([
                new FileReplacement(["chara/equipment/e0001/model.mdl"], PhysicalPath("captured.mdl")) { Hash = "CAPTURED" }
            ]);
        }

        private static string PhysicalPath(string relativePath)
        {
            return Path.GetFullPath(Path.Combine("Mods", relativePath)).Replace('\\', '/');
        }

        private sealed class TestSubscriptionSink : ILocalMessageSubscriptionSink
        {
            private readonly Dictionary<Type, List<Delegate>> _handlers = [];

            public void Subscribe<TMessage>(Action<TMessage> handler) where TMessage : MessageBase
            {
                if (!_handlers.TryGetValue(typeof(TMessage), out var handlers))
                {
                    handlers = [];
                    _handlers.Add(typeof(TMessage), handlers);
                }

                handlers.Add(handler);
            }

            public void Publish<TMessage>(TMessage message) where TMessage : MessageBase
            {
                if (!_handlers.TryGetValue(typeof(TMessage), out var handlers))
                {
                    return;
                }

                foreach (var handler in handlers.Cast<Action<TMessage>>())
                {
                    handler(message);
                }
            }
        }
    }
}