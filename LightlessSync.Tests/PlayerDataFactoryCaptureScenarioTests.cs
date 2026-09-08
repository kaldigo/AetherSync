using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Integrations;
using Microsoft.Extensions.Logging.Abstractions;
using ApiCharacterData = LightlessSync.API.Data.CharacterData;
using ApiFileReplacementData = LightlessSync.API.Data.FileReplacementData;

namespace LightlessSync.Tests
{
    public sealed class PlayerDataFactoryCaptureScenarioTests
    {
        [Fact]
        public async Task Heels_and_honorific_full_capture_use_their_authoritative_readers()
        {
            var heels = new SimpleHeelsIntegration(new TestSimpleHeelsCharacterIpc
            {
                CaptureOffset = static _ => ValueTask.FromResult("heels-value")
            });
            var honorific = new HonorificIntegration(new TestHonorificCharacterIpc
            {
                CaptureTitle = static _ => ValueTask.FromResult("honorific-value")
            });
            var context = EmptyPlayerContext();

            var heelsResult = await heels.CaptureSlot.CaptureFullAsync(
                ObjectKindSet.From(PlayerOnly()), context, CancellationToken.None);
            var honorificResult =
                await honorific.CaptureSlot.CaptureFullAsync(ObjectKindSet.From(PlayerOnly()), context,
                    CancellationToken.None);

            Assert.True(heelsResult.Patch.TryGetString(PairChangeType.Heels, ObjectKind.Player, out var heelsValue));
            Assert.Equal("heels-value", heelsValue);
            Assert.True(honorificResult.Patch.TryGetString(PairChangeType.Honorific, ObjectKind.Player,
                out var honorificValue));
            Assert.Equal("honorific-value", honorificValue);
        }

        [Fact]
        public async Task Penumbra_full_capture_carries_mods_and_manipulation_and_can_explicitly_clear_both()
        {
            var nextCapture = CapturePenumbra([
                new FileReplacement(["chara/equipment/e0001/model.mdl"], PhysicalPath("model.mdl")) { Hash = "ABC" }
            ], "manipulation");
            var integration = new PenumbraIntegration(
                new TestPenumbraCapture { Capture = (_, _, _, _, _) => Task.FromResult(nextCapture) },
                new TestPenumbraRealization(), new CacheLeaseRegistry());
            var populated = await integration.CaptureSlot.CaptureFullAsync(ObjectKindSet.From(PlayerOnly()),
                EmptyPlayerContext(), CancellationToken.None);

            Assert.True(populated.Patch.TryGetString(PairChangeType.Manipulation, ObjectKind.Player, out var manipulation));
            Assert.Equal("manipulation", manipulation);
            Assert.True(populated.Patch.TryGetFiles(PairChangeType.ModdedPaths, ObjectKind.Player, out var files));
            Assert.Single(files);
            Assert.Contains(new CharacterFieldKey(PairChangeType.ModdedPaths, ObjectKind.Player), populated.Patch.Fields);
            Assert.Contains(new CharacterFieldKey(PairChangeType.Manipulation, ObjectKind.Player), populated.Patch.Fields);

            nextCapture = CapturePenumbra([], string.Empty);
            var cleared = await integration.CaptureSlot.CaptureFullAsync(ObjectKindSet.From(PlayerOnly()),
                EmptyPlayerContext(), CancellationToken.None);

            Assert.True(cleared.Patch.TryGetString(PairChangeType.Manipulation, ObjectKind.Player,
                out var clearedManipulation));
            Assert.Empty(clearedManipulation);
            Assert.True(cleared.Patch.TryGetFiles(PairChangeType.ModdedPaths, ObjectKind.Player, out var clearedFiles));
            Assert.Empty(clearedFiles);
            Assert.Empty(cleared.ModSidecars[ObjectKind.Player].PhysicalReplacements);
            Assert.Equal(2, cleared.Patch.Fields.Count());
        }

        [Theory]
        [InlineData(IpcConnectionState.VersionMismatch)]
        [InlineData(IpcConnectionState.Error)]
        public async Task Unavailable_pulsar_preserves_its_baseline_while_unrelated_sources_commit(IpcConnectionState state)
        {
            var pulsarCaptureCalls = 0;
            CharacterFieldIntegration[] integrations =
            [
                TestCharacterIntegrationComposition.CreateGlamourer(),
                TestCharacterIntegrationComposition.CreateCustomizePlus(),
                TestCharacterIntegrationComposition.CreateSimpleHeels(),
                new HonorificIntegration(new TestHonorificCharacterIpc
                {
                    CaptureTitle = static _ => ValueTask.FromResult(string.Empty)
                }),
                TestCharacterIntegrationComposition.CreateMoodles(),
                TestCharacterIntegrationComposition.CreatePetNames(),
                new PenumbraIntegration(
                    new TestPenumbraCapture
                    {
                        Capture = (_, objectKinds, _, includeManipulation, _) =>
                            Task.FromResult(EmptyPenumbraCapture(objectKinds, includeManipulation))
                    }, new TestPenumbraRealization(), new CacheLeaseRegistry()),
                PulsarScenarioFixture.CreateStoppedIntegration(() => pulsarCaptureCalls++, () => state)
            ];
            var captureSources = TestCharacterIntegrationComposition.CreateCaptureSources(integrations);
            var engine = TestCharacterIntegrationComposition.CreateEngine(integrations);
            var runner = new CaptureDriver(captureSources, engine);
            var baselineData = CreatePopulatedBaseline();
            baselineData.PulsarData = new PulsarData
            {
                CurrentHash = new string('A', 64), Cursor = "last authoritative playback"
            };

            var captured = await runner.CaptureAsync(engine.ImportFull(baselineData),
                new Dictionary<ObjectKind, LocalModCaptureSidecar> { [ObjectKind.Player] = CreateSidecar("player") },
                PlayerOnly(), static (_, _) => ValueTask.FromResult(true),
                (snapshot, sidecars) => new LocalCaptureContext(snapshot, TrackedAddresses(), currentModSidecars: sidecars),
                CancellationToken.None);

            Assert.Equal(0, pulsarCaptureCalls);
            Assert.Equal("last authoritative playback", engine.ExportFull(captured.Snapshot).PulsarData?.Cursor);
            Assert.Equal(string.Empty, captured.Snapshot.GetString(PairChangeType.Honorific, ObjectKind.Player));
        }

        [Theory]
        [InlineData(IpcConnectionState.MissingPlugin)]
        [InlineData(IpcConnectionState.VersionMismatch)]
        [InlineData(IpcConnectionState.Error)]
        public async Task Unavailable_required_glamourer_rejects_the_full_capture(IpcConnectionState state)
        {
            var integration = new GlamourerIntegration(new TestGlamourerCharacterIpc
            {
                CaptureCustomization = (_, _) => ValueTask.FromException<string>(
                    new OptionalPluginUnavailableForCaptureException("Glamourer", state))
            });
            CharacterFieldIntegration[] integrations = [integration];
            var captureSources = TestCharacterIntegrationComposition.CreateCaptureSources(integrations);
            var engine = TestCharacterIntegrationComposition.CreateEngine(integrations);
            var runner = new CaptureDriver(captureSources, engine);

            await Assert.ThrowsAsync<OptionalPluginUnavailableForCaptureException>(() => runner.CaptureAsync(
                CharacterSyncAlgebra.Empty, new Dictionary<ObjectKind, LocalModCaptureSidecar>(), PlayerOnly(),
                static (_, _) => ValueTask.FromResult(true),
                static (snapshot, _) => new LocalCaptureContext(snapshot,
                    new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = (nint)0x1234 }), CancellationToken.None));
        }

        [Fact]
        public async Task Failed_required_glamourer_rejects_the_full_capture()
        {
            var integration = new GlamourerIntegration(new TestGlamourerCharacterIpc
            {
                CaptureCustomization = static (_, _) =>
                    ValueTask.FromException<string>(new InvalidOperationException("Glamourer capture failed"))
            });
            CharacterFieldIntegration[] integrations = [integration];
            var captureSources = TestCharacterIntegrationComposition.CreateCaptureSources(integrations);
            var engine = TestCharacterIntegrationComposition.CreateEngine(integrations);
            var runner = new CaptureDriver(captureSources, engine);

            await Assert.ThrowsAsync<InvalidOperationException>(() => runner.CaptureAsync(CharacterSyncAlgebra.Empty,
                new Dictionary<ObjectKind, LocalModCaptureSidecar>(), PlayerOnly(),
                static (_, _) => ValueTask.FromResult(true),
                static (snapshot, _) => new LocalCaptureContext(snapshot,
                    new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = (nint)0x1234 }), CancellationToken.None));
        }

        [Fact]
        public async Task Authoritative_empty_full_capture_clears_selected_fields_and_absent_owned_objects_atomically()
        {
            IReadOnlySet<ObjectKind>? penumbraKinds = null;
            var integrations = new CharacterFieldIntegration[]
            {
                TestCharacterIntegrationComposition.CreateGlamourer(),
                TestCharacterIntegrationComposition.CreateCustomizePlus(),
                TestCharacterIntegrationComposition.CreateSimpleHeels(),
                TestCharacterIntegrationComposition.CreateHonorific(), TestCharacterIntegrationComposition.CreateMoodles(),
                TestCharacterIntegrationComposition.CreatePetNames(), new PenumbraIntegration(new TestPenumbraCapture
                {
                    Capture = (_, objectKinds, _, includeManipulation, _) =>
                    {
                        penumbraKinds = objectKinds.ToHashSet();
                        return Task.FromResult(new PenumbraCaptureResult(
                            objectKinds.ToDictionary(static kind => kind, static _ => LocalModCaptureSidecar.Empty),
                            string.Empty));
                    }
                }, new TestPenumbraRealization(), new CacheLeaseRegistry()),
                PulsarScenarioFixture.CreateStoppedIntegration()
            };
            var captureSources = TestCharacterIntegrationComposition.CreateCaptureSources(integrations);
            var engine = TestCharacterIntegrationComposition.CreateEngine(integrations);
            var runner = new CaptureDriver(captureSources, engine);
            var baseline = engine.ImportFull(CreatePopulatedBaseline());
            var currentSidecars = new Dictionary<ObjectKind, LocalModCaptureSidecar>
            {
                [ObjectKind.Player] = CreateSidecar("player"), [ObjectKind.MinionOrMount] = CreateSidecar("minion")
            };
            var requested = new HashSet<ObjectKind> { ObjectKind.Player, ObjectKind.MinionOrMount };
            var present = PlayerOnly();
            var addresses = new Dictionary<ObjectKind, nint>
            {
                [ObjectKind.Player] = nint.Zero, [ObjectKind.MinionOrMount] = nint.Zero
            };

            var captured = await runner.CaptureAsync(baseline, currentSidecars, requested,
                (objectKind, _) => ValueTask.FromResult(present.Contains(objectKind)),
                (snapshot, sidecars) => new LocalCaptureContext(snapshot, addresses, currentModSidecars: sidecars),
                CancellationToken.None);

            Assert.Equal("moodles", captured.Snapshot.GetString(PairChangeType.Moodles, ObjectKind.Player));
            Assert.True(captured.Snapshot.GetFiles(PairChangeType.ModdedPaths, ObjectKind.Player).IsEmpty);
            Assert.Empty(captured.ModSidecars[ObjectKind.Player].PhysicalReplacements);
            Assert.DoesNotContain(ObjectKind.MinionOrMount, captured.ModSidecars);
            Assert.NotNull(penumbraKinds);
            Assert.True(PlayerOnly().SetEquals(penumbraKinds));
            Assert.DoesNotContain(ObjectKind.MinionOrMount, penumbraKinds);
        }

        [Fact]
        public async Task Transiently_unreadable_player_cannot_turn_a_populated_character_into_an_authoritative_clear()
        {
            var (engine, runner) = CreateRunner(static _ => { });
            var baseline = engine.ImportFull(CreatePopulatedBaseline());
            var baselineBefore = engine.ImportFull(engine.ExportFull(baseline));
            var sidecars = new Dictionary<ObjectKind, LocalModCaptureSidecar>
            {
                [ObjectKind.Player] = CreateSidecar("player")
            };
            LocalFullCaptureResult? candidate = null;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                candidate = await runner.CaptureAsync(baseline, sidecars, PlayerOnly(),
                    static (_, _) => ValueTask.FromResult(false),
                    (snapshot, capturedSidecars) =>
                        new LocalCaptureContext(snapshot, TrackedAddresses(), currentModSidecars: capturedSidecars),
                    CancellationToken.None);
            });

            Assert.Contains("player became unreadable", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Null(candidate);
            Assert.True(baselineBefore.SemanticallyEquals(baseline));
            Assert.Single(baseline.GetFiles(PairChangeType.ModdedPaths, ObjectKind.Player));
            Assert.Single(sidecars[ObjectKind.Player].PhysicalReplacements);
        }

        [Fact]
        public async Task Owned_object_that_spawns_during_an_earlier_turn_is_captured_when_its_turn_arrives()
        {
            var minionPresent = false;
            var capturedKinds = new List<ObjectKind>();
            var (engine, runner) = CreateRunner(objectKinds =>
            {
                var capturedKind = Assert.Single(objectKinds);
                capturedKinds.Add(capturedKind);
                if (capturedKind == ObjectKind.Player)
                {
                    minionPresent = true;
                }
            });
            var requested = PlayerAndMinion();

            var captured = await runner.CaptureAsync(CharacterSyncAlgebra.Empty,
                new Dictionary<ObjectKind, LocalModCaptureSidecar>(), requested,
                (objectKind, _) => ValueTask.FromResult(objectKind == ObjectKind.Player || minionPresent),
                (snapshot, sidecars) => new LocalCaptureContext(snapshot, TrackedAddresses(), currentModSidecars: sidecars),
                CancellationToken.None);

            Assert.Equal([ObjectKind.Player, ObjectKind.MinionOrMount], capturedKinds);
            Assert.Contains(ObjectKind.MinionOrMount, captured.ModSidecars);
        }

        [Fact]
        public async Task Owned_object_that_despawns_during_an_earlier_turn_is_cleared_without_aborting_the_capture()
        {
            var minionPresent = true;
            var capturedKinds = new List<ObjectKind>();
            var (engine, runner) = CreateRunner(objectKinds =>
            {
                var capturedKind = Assert.Single(objectKinds);
                capturedKinds.Add(capturedKind);
                if (capturedKind == ObjectKind.Player)
                {
                    minionPresent = false;
                }
            });
            var baseline = engine.ImportFull(CreatePopulatedBaseline());
            var currentSidecars = new Dictionary<ObjectKind, LocalModCaptureSidecar>
            {
                [ObjectKind.Player] = CreateSidecar("player"), [ObjectKind.MinionOrMount] = CreateSidecar("minion")
            };

            var captured = await runner.CaptureAsync(baseline, currentSidecars, PlayerAndMinion(),
                (objectKind, _) => ValueTask.FromResult(objectKind == ObjectKind.Player || minionPresent),
                (snapshot, sidecars) => new LocalCaptureContext(snapshot, TrackedAddresses(), currentModSidecars: sidecars),
                CancellationToken.None);

            Assert.Equal([ObjectKind.Player], capturedKinds);
            Assert.True(captured.Snapshot.GetFiles(PairChangeType.ModdedPaths, ObjectKind.MinionOrMount).IsDefaultOrEmpty);
            Assert.DoesNotContain(ObjectKind.MinionOrMount, captured.ModSidecars);
        }

        [Fact]
        public async Task Per_object_timeout_cancels_blocked_capture_without_returning_a_partial_candidate()
        {
            var blockMinionCapture = true;
            var cancellationObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var (engine, runner) = CreateRunner(async (objectKinds, includeManipulation, cancellationToken) =>
            {
                if (blockMinionCapture && objectKinds.Contains(ObjectKind.MinionOrMount))
                {
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        cancellationObserved.TrySetResult(true);
                        throw;
                    }
                }

                return EmptyPenumbraCapture(objectKinds, includeManipulation);
            });
            var baseline = engine.ImportFull(CreatePopulatedBaseline());
            var baselineBefore = engine.ImportFull(engine.ExportFull(baseline));
            var currentSidecars = new Dictionary<ObjectKind, LocalModCaptureSidecar>
            {
                [ObjectKind.Player] = CreateSidecar("player"), [ObjectKind.MinionOrMount] = CreateSidecar("minion")
            };
            LocalFullCaptureResult? partialCandidate = null;

            var attempt = CaptureCandidateAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt.WaitAsync(TimeSpan.FromSeconds(5)));

            async Task CaptureCandidateAsync()
            {
                partialCandidate = await runner.CaptureAsync(baseline, currentSidecars, PlayerAndMinion(),
                    static (_, _) => ValueTask.FromResult(true),
                    (snapshot, sidecars) =>
                        new LocalCaptureContext(snapshot, TrackedAddresses(), currentModSidecars: sidecars),
                    CancellationToken.None, TimeSpan.FromMilliseconds(200));
            }

            Assert.True(await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.Null(partialCandidate);
            Assert.True(baselineBefore.SemanticallyEquals(baseline));
            Assert.Equal(PhysicalPath("player.mdl"),
                currentSidecars[ObjectKind.Player].PhysicalReplacements.Single().ResolvedPath);
            Assert.Equal(PhysicalPath("minion.mdl"),
                currentSidecars[ObjectKind.MinionOrMount].PhysicalReplacements.Single().ResolvedPath);

            blockMinionCapture = false;
            var recovered = await runner.CaptureAsync(baseline, currentSidecars, PlayerAndMinion(),
                static (_, _) => ValueTask.FromResult(true),
                (snapshot, sidecars) => new LocalCaptureContext(snapshot, TrackedAddresses(), currentModSidecars: sidecars),
                CancellationToken.None, TimeSpan.FromSeconds(2));

            Assert.Equal("moodles", recovered.Snapshot.GetString(PairChangeType.Moodles, ObjectKind.Player));
            Assert.True(recovered.Snapshot.GetFiles(PairChangeType.ModdedPaths, ObjectKind.Player).IsEmpty);
            Assert.Empty(recovered.ModSidecars[ObjectKind.Player].PhysicalReplacements);
            Assert.Empty(recovered.ModSidecars[ObjectKind.MinionOrMount].PhysicalReplacements);
        }

        [Fact]
        public async Task Per_object_timeout_abandons_a_non_cooperative_async_reader_without_committing_its_late_result()
        {
            var captureStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCapture = new TaskCompletionSource<PenumbraCaptureResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var (engine, runner) = CreateRunner((objectKinds, _, _) =>
            {
                captureStarted.TrySetResult(true);
                return releaseCapture.Task;
            });
            var baseline = engine.ImportFull(CreatePopulatedBaseline());
            var baselineBefore = engine.ImportFull(engine.ExportFull(baseline));
            var sidecars = new Dictionary<ObjectKind, LocalModCaptureSidecar>
            {
                [ObjectKind.Player] = CreateSidecar("player")
            };
            LocalFullCaptureResult? candidate = null;

            var attempt = Task.Run(async () =>
            {
                candidate = await runner.CaptureAsync(baseline, sidecars, PlayerOnly(),
                    static (_, _) => ValueTask.FromResult(true),
                    (snapshot, capturedSidecars) =>
                        new LocalCaptureContext(snapshot, TrackedAddresses(), currentModSidecars: capturedSidecars),
                    CancellationToken.None, TimeSpan.FromMilliseconds(150));
            });
            await captureStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt.WaitAsync(TimeSpan.FromSeconds(5)));

            releaseCapture.TrySetResult(EmptyPenumbraCapture(ObjectKindSet.From(PlayerOnly()), true));
            Assert.Null(candidate);
            Assert.True(baselineBefore.SemanticallyEquals(baseline));
            Assert.Single(sidecars[ObjectKind.Player].PhysicalReplacements);
        }

        [Fact]
        public async Task Later_optional_source_failure_preserves_its_field_while_other_sources_commit_and_retry_converges()
        {
            var failPetNames = true;
            var penumbraCaptureCount = 0;
            CharacterFieldIntegration[] integrations =
            [
                TestCharacterIntegrationComposition.CreateGlamourer(),
                TestCharacterIntegrationComposition.CreateCustomizePlus(),
                new SimpleHeelsIntegration(new TestSimpleHeelsCharacterIpc
                {
                    CaptureOffset = static _ => ValueTask.FromResult("new-heels")
                }),
                new HonorificIntegration(new TestHonorificCharacterIpc
                {
                    CaptureTitle = static _ => ValueTask.FromResult("new-honorific")
                }),
                new MoodlesIntegration(new TestMoodlesCharacterIpc
                {
                    CaptureStatus = static (_, _) => ValueTask.FromResult("new-moodles")
                }),
                new PetNamesIntegration(new TestPetNamesCharacterIpc
                {
                    Capture = () =>
                    {
                        if (failPetNames)
                        {
                            throw new InvalidOperationException("PetNames capture failed");
                        }

                        return "new-pet-names";
                    }
                }),
                new PenumbraIntegration(new TestPenumbraCapture
                {
                    Capture = (_, objectKinds, _, includeManipulation, _) =>
                    {
                        penumbraCaptureCount++;
                        return Task.FromResult(EmptyPenumbraCapture(objectKinds, includeManipulation));
                    }
                }, new TestPenumbraRealization(), new CacheLeaseRegistry()),
                PulsarScenarioFixture.CreateStoppedIntegration()
            ];
            var captureSources = TestCharacterIntegrationComposition.CreateCaptureSources(integrations);
            var engine = TestCharacterIntegrationComposition.CreateEngine(integrations);
            var runner = new CaptureDriver(captureSources, engine);
            var baseline = engine.ImportFull(CreatePopulatedBaseline());
            var baselineBefore = engine.ImportFull(engine.ExportFull(baseline));
            var currentSidecars = new Dictionary<ObjectKind, LocalModCaptureSidecar>
            {
                [ObjectKind.Player] = CreateSidecar("player")
            };
            var partial = await runner.CaptureAsync(baseline, currentSidecars, PlayerOnly(),
                static (_, _) => ValueTask.FromResult(true),
                (snapshot, sidecars) => new LocalCaptureContext(snapshot,
                    new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = nint.Zero }, currentModSidecars: sidecars),
                CancellationToken.None);

            Assert.Equal("pet-names", partial.Snapshot.GetString(PairChangeType.PetNames, ObjectKind.Player));
            Assert.Equal("new-honorific", partial.Snapshot.GetString(PairChangeType.Honorific, ObjectKind.Player));
            Assert.Empty(partial.ModSidecars[ObjectKind.Player].PhysicalReplacements);
            Assert.Equal(1, penumbraCaptureCount);
            Assert.True(baselineBefore.SemanticallyEquals(baseline));
            Assert.Equal(PhysicalPath("player.mdl"),
                currentSidecars[ObjectKind.Player].PhysicalReplacements.Single().ResolvedPath);

            failPetNames = false;
            var recovered = await runner.CaptureAsync(partial.Snapshot, partial.ModSidecars, PlayerOnly(),
                static (_, _) => ValueTask.FromResult(true),
                (snapshot, sidecars) => new LocalCaptureContext(snapshot,
                    new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = nint.Zero }, currentModSidecars: sidecars),
                CancellationToken.None);

            Assert.Equal("new-pet-names", recovered.Snapshot.GetString(PairChangeType.PetNames, ObjectKind.Player));
            Assert.Equal("new-honorific", recovered.Snapshot.GetString(PairChangeType.Honorific, ObjectKind.Player));
            Assert.Empty(recovered.ModSidecars[ObjectKind.Player].PhysicalReplacements);
            Assert.Equal(2, penumbraCaptureCount);
            Assert.True(baselineBefore.SemanticallyEquals(baseline));
        }

        [Fact]
        public async Task Honorific_failure_preserves_its_field_while_later_sources_commit_and_a_retry_can_clear_it()
        {
            var failHonorific = true;
            var penumbraCaptureCount = 0;
            CharacterFieldIntegration[] integrations =
            [
                TestCharacterIntegrationComposition.CreateGlamourer(),
                TestCharacterIntegrationComposition.CreateCustomizePlus(),
                TestCharacterIntegrationComposition.CreateSimpleHeels(),
                new HonorificIntegration(new TestHonorificCharacterIpc
                {
                    CaptureTitle = _ =>
                        failHonorific
                            ? ValueTask.FromException<string>(new InvalidOperationException("Honorific IPC failed"))
                            : ValueTask.FromResult(string.Empty)
                }),
                TestCharacterIntegrationComposition.CreateMoodles(),
                TestCharacterIntegrationComposition.CreatePetNames(),
                new PenumbraIntegration(new TestPenumbraCapture
                {
                    Capture = (_, objectKinds, _, includeManipulation, _) =>
                    {
                        penumbraCaptureCount++;
                        return Task.FromResult(EmptyPenumbraCapture(objectKinds, includeManipulation));
                    }
                }, new TestPenumbraRealization(), new CacheLeaseRegistry()),
                PulsarScenarioFixture.CreateStoppedIntegration()
            ];
            var captureSources = TestCharacterIntegrationComposition.CreateCaptureSources(integrations);
            var engine = TestCharacterIntegrationComposition.CreateEngine(integrations);
            var runner = new CaptureDriver(captureSources, engine);
            var baseline = engine.ImportFull(CreatePopulatedBaseline());
            var baselineBefore = engine.ImportFull(engine.ExportFull(baseline));
            var sidecars = new Dictionary<ObjectKind, LocalModCaptureSidecar>
            {
                [ObjectKind.Player] = CreateSidecar("player")
            };
            var partial = await runner.CaptureAsync(baseline, sidecars, PlayerOnly(),
                static (_, _) => ValueTask.FromResult(true),
                (snapshot, capturedSidecars) => new LocalCaptureContext(snapshot,
                    new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = nint.Zero },
                    currentModSidecars: capturedSidecars), CancellationToken.None);

            Assert.True(baselineBefore.SemanticallyEquals(baseline));
            Assert.Empty(partial.Snapshot.GetFiles(PairChangeType.ModdedPaths, ObjectKind.Player));
            Assert.Equal("honorific", partial.Snapshot.GetString(PairChangeType.Honorific, ObjectKind.Player));
            Assert.Single(partial.Snapshot.GetFiles(PairChangeType.ModdedPaths, ObjectKind.MinionOrMount));
            Assert.Empty(partial.ModSidecars[ObjectKind.Player].PhysicalReplacements);
            Assert.Single(sidecars[ObjectKind.Player].PhysicalReplacements);
            Assert.Equal(1, penumbraCaptureCount);

            failHonorific = false;
            var cleared = await runner.CaptureAsync(partial.Snapshot, partial.ModSidecars, PlayerOnly(),
                static (_, _) => ValueTask.FromResult(true),
                (snapshot, capturedSidecars) => new LocalCaptureContext(snapshot,
                    new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = nint.Zero },
                    currentModSidecars: capturedSidecars), CancellationToken.None);

            Assert.Empty(cleared.Snapshot.GetFiles(PairChangeType.ModdedPaths, ObjectKind.Player));
            Assert.Equal(string.Empty, cleared.Snapshot.GetString(PairChangeType.Honorific, ObjectKind.Player));
            Assert.Single(cleared.Snapshot.GetFiles(PairChangeType.ModdedPaths, ObjectKind.MinionOrMount));
            Assert.Empty(cleared.ModSidecars[ObjectKind.Player].PhysicalReplacements);
            Assert.Equal(2, penumbraCaptureCount);
            Assert.True(baselineBefore.SemanticallyEquals(baseline));
        }

        [Fact]
        public async Task Full_capture_dispatches_only_to_sources_with_registered_fields_for_the_capturable_kind()
        {
            var playerOnlyCaptureCalls = 0;
            var penumbraCaptureCalls = 0;
            CharacterFieldIntegration[] integrations =
            [
                new GlamourerIntegration(new TestGlamourerCharacterIpc
                {
                    CaptureCustomization = static (_, _) => ValueTask.FromResult("minion-glamourer")
                }),
                new CustomizePlusIntegration(new TestCustomizePlusCharacterIpc
                {
                    CaptureScale = static (_, _) => ValueTask.FromResult("minion-customize")
                }),
                new SimpleHeelsIntegration(new TestSimpleHeelsCharacterIpc
                {
                    CaptureOffset = _ =>
                    {
                        playerOnlyCaptureCalls++;
                        return ValueTask.FromResult(string.Empty);
                    }
                }),
                new HonorificIntegration(new TestHonorificCharacterIpc
                {
                    CaptureTitle = _ =>
                    {
                        playerOnlyCaptureCalls++;
                        return ValueTask.FromResult(string.Empty);
                    }
                }),
                new MoodlesIntegration(new TestMoodlesCharacterIpc
                {
                    CaptureStatus = (_, _) =>
                    {
                        playerOnlyCaptureCalls++;
                        return ValueTask.FromResult(string.Empty);
                    }
                }),
                new PetNamesIntegration(new TestPetNamesCharacterIpc
                {
                    Capture = () =>
                    {
                        playerOnlyCaptureCalls++;
                        return string.Empty;
                    }
                }),
                new PenumbraIntegration(new TestPenumbraCapture
                {
                    Capture = (_, objectKinds, _, includeManipulation, _) =>
                    {
                        penumbraCaptureCalls++;
                        return Task.FromResult(EmptyPenumbraCapture(objectKinds, includeManipulation));
                    }
                }, new TestPenumbraRealization(), new CacheLeaseRegistry()),
                PulsarScenarioFixture.CreateStoppedIntegration(() => playerOnlyCaptureCalls++)
            ];
            var captureSources = TestCharacterIntegrationComposition.CreateCaptureSources(integrations);
            var runner = new CaptureDriver(captureSources, TestCharacterIntegrationComposition.CreateEngine(integrations));
            var minionOnly = new HashSet<ObjectKind> { ObjectKind.MinionOrMount };

            var captured = await runner.CaptureAsync(CharacterSyncSnapshot.Empty,
                new Dictionary<ObjectKind, LocalModCaptureSidecar>(), minionOnly,
                static (_, _) => ValueTask.FromResult(true),
                (snapshot, sidecars) => new LocalCaptureContext(snapshot,
                    new Dictionary<ObjectKind, nint> { [ObjectKind.MinionOrMount] = (nint)0x1234 },
                    currentModSidecars: sidecars), CancellationToken.None);

            Assert.Equal(0, playerOnlyCaptureCalls);
            Assert.Equal(1, penumbraCaptureCalls);
            Assert.Equal("minion-glamourer",
                captured.Snapshot.GetString(PairChangeType.Glamourer, ObjectKind.MinionOrMount));
            Assert.Equal("minion-customize",
                captured.Snapshot.GetString(PairChangeType.CustomizePlus, ObjectKind.MinionOrMount));
        }

        [Fact]
        public async Task Successful_full_capture_covers_selected_modded_paths_with_exactly_their_physical_sidecars()
        {
            var penumbra = new PenumbraIntegration(
                new TestPenumbraCapture
                {
                    Capture = static (_, objectKinds, _, includeManipulation, _) =>
                        Task.FromResult(EmptyPenumbraCapture(objectKinds, includeManipulation))
                }, new TestPenumbraRealization(), new CacheLeaseRegistry());
            var admittedKinds = PlayerAndMinion();
            var result = await penumbra.CaptureSlot.CaptureFullAsync(ObjectKindSet.From(admittedKinds),
                new LocalCaptureContext(CharacterSyncSnapshot.Empty, TrackedAddresses()), CancellationToken.None);

            Assert.True(admittedKinds.SetEquals(result.ModSidecars.Keys));
            Assert.True(admittedKinds.SetEquals(result.Patch.Fields
                .Where(static key => key.Type == PairChangeType.ModdedPaths)
                .Select(static key => key.ObjectKind)));
        }

        private static HashSet<ObjectKind> PlayerOnly()
        {
            return [ObjectKind.Player];
        }

        private static HashSet<ObjectKind> PlayerAndMinion()
        {
            return [ObjectKind.Player, ObjectKind.MinionOrMount];
        }

        private static Dictionary<ObjectKind, nint> TrackedAddresses()
        {
            return new Dictionary<ObjectKind, IntPtr>
            {
                [ObjectKind.Player] = nint.Zero, [ObjectKind.MinionOrMount] = nint.Zero
            };
        }

        private static LocalCaptureContext EmptyPlayerContext()
        {
            return new LocalCaptureContext(CharacterSyncSnapshot.Empty,
                new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = nint.Zero });
        }

        private static PenumbraCaptureResult CapturePenumbra(IEnumerable<FileReplacement> replacements, string manipulation)
        {
            var replacementSet = replacements.ToHashSet(FileReplacementComparer.Instance);
            return new PenumbraCaptureResult(
                new Dictionary<ObjectKind, LocalModCaptureSidecar>
                {
                    [ObjectKind.Player] = new(replacementSet, new HashSet<string>(StringComparer.OrdinalIgnoreCase))
                }, manipulation);
        }

        private static (CharacterSyncAlgebra Engine, CaptureDriver Runner) CreateRunner(
            Action<ObjectKindSet> observePenumbraCapture)
        {
            return CreateRunner((objectKinds, includeManipulation, _) =>
            {
                observePenumbraCapture(objectKinds);
                return Task.FromResult(EmptyPenumbraCapture(objectKinds, includeManipulation));
            });
        }

        private static (CharacterSyncAlgebra Engine, CaptureDriver Runner) CreateRunner(
            Func<ObjectKindSet, bool, CancellationToken, Task<PenumbraCaptureResult>> capturePenumbra)
        {
            CharacterFieldIntegration[] integrations =
            [
                TestCharacterIntegrationComposition.CreateGlamourer(),
                TestCharacterIntegrationComposition.CreateCustomizePlus(),
                TestCharacterIntegrationComposition.CreateSimpleHeels(),
                TestCharacterIntegrationComposition.CreateHonorific(),
                TestCharacterIntegrationComposition.CreateMoodles(),
                TestCharacterIntegrationComposition.CreatePetNames(),
                new PenumbraIntegration(
                    new TestPenumbraCapture
                    {
                        Capture = (_, objectKinds, _, includeManipulation, cancellationToken) =>
                            capturePenumbra(objectKinds, includeManipulation, cancellationToken)
                    }, new TestPenumbraRealization(), new CacheLeaseRegistry()),
                PulsarScenarioFixture.CreateStoppedIntegration()
            ];
            var captureSources = TestCharacterIntegrationComposition.CreateCaptureSources(integrations);
            var engine = TestCharacterIntegrationComposition.CreateEngine(integrations);
            return (engine, new CaptureDriver(captureSources, engine));
        }

        private sealed class CaptureDriver(
            IReadOnlyList<CharacterFieldIntegration> captureSources,
            CharacterSyncAlgebra syncAlgebra)
        {
            private readonly PlayerDataFactory _factory = new(NullLogger<PlayerDataFactory>.Instance, captureSources,
                syncAlgebra);

            public Task<LocalFullCaptureResult> CaptureAsync(CharacterSyncSnapshot baseline,
                IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> currentModSidecars,
                IEnumerable<ObjectKind> requestedObjectKinds,
                Func<ObjectKind, CancellationToken, ValueTask<bool>> ensureCaptureReady,
                Func<CharacterSyncSnapshot, IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar>, LocalCaptureContext>
                    createContext, CancellationToken cancellationToken, TimeSpan? perObjectTimeout = null)
            {
                var environment = new TestLocalCaptureEnvironment(ensureCaptureReady, createContext);
                return _factory.CaptureFullDetachedAsync(baseline, currentModSidecars,
                    ObjectKindSet.From(requestedObjectKinds), environment, cancellationToken, perObjectTimeout);
            }
        }

        private static PenumbraCaptureResult EmptyPenumbraCapture(ObjectKindSet objectKinds, bool includeManipulation)
        {
            return new PenumbraCaptureResult(
                objectKinds.ToDictionary(static objectKind => objectKind, static _ => LocalModCaptureSidecar.Empty),
                string.Empty);
        }

        private static ApiCharacterData CreatePopulatedBaseline()
        {
            return new ApiCharacterData
            {
                HeelsData = "heels",
                HonorificData = "honorific",
                ManipulationData = "manipulation",
                MoodlesData = "moodles",
                PetNamesData = "pet-names",
                CustomizePlusData =
                    new Dictionary<ObjectKind, string>
                    {
                        [ObjectKind.Player] = "player-customize", [ObjectKind.MinionOrMount] = "minion-customize"
                    },
                GlamourerData = new Dictionary<ObjectKind, string>
                {
                    [ObjectKind.Player] = "player-glamourer", [ObjectKind.MinionOrMount] = "minion-glamourer"
                },
                FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                {
                    [ObjectKind.Player] =
                    [
                        new ApiFileReplacementData { Hash = "PLAYER", GamePaths = ["chara/equipment/e0001/model.mdl"] }
                    ],
                    [ObjectKind.MinionOrMount] =
                    [
                        new ApiFileReplacementData { Hash = "MINION", GamePaths = ["chara/demihuman/d0001/model.mdl"] }
                    ]
                }
            };
        }

        private static LocalModCaptureSidecar CreateSidecar(string name)
        {
            return new LocalModCaptureSidecar([
                new FileReplacement([$"chara/{name}/model.mdl"], PhysicalPath($"{name}.mdl"))
                {
                    Hash = name.ToUpperInvariant()
                }
            ]);
        }

        private static string PhysicalPath(string relativePath)
        {
            return Path.GetFullPath(Path.Combine("Mods", relativePath)).Replace('\\', '/');
        }
    }
}