using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace LightlessSync.Tests
{
    public sealed class LocalCaptureContractScenarioTests
    {
        [Fact]
        public async Task Payload_carried_scalar_changes_preserve_latest_value_and_explicit_clear()
        {
            var integration = TestCharacterIntegrationComposition.CreatePetNames();
            var host = new LocalChangeHarness(integration);

            host.Publish(new PetNamesMessage("older"));
            host.Publish(new PetNamesMessage("newer"));

            var populated = await host.TakePending().CaptureAsync(EmptyContext(), CancellationToken.None);
            Assert.Equal("newer", CapturedString(populated, PairChangeType.PetNames, ObjectKind.Player));

            host.Publish(new PetNamesMessage(string.Empty));
            var cleared = await host.TakePending().CaptureAsync(EmptyContext(), CancellationToken.None);

            Assert.Equal(string.Empty, CapturedString(cleared, PairChangeType.PetNames, ObjectKind.Player));
            Assert.Contains(new CharacterFieldKey(PairChangeType.PetNames, ObjectKind.Player), cleared.Patch.Fields);
        }

        [Fact]
        public async Task Heels_invalidation_queries_authoritative_state_and_honorific_event_uses_its_value()
        {
            var heelsReads = 0;
            var heels = new SimpleHeelsIntegration(new TestSimpleHeelsCharacterIpc
            {
                CaptureOffset = _ =>
                {
                    heelsReads++;
                    return ValueTask.FromResult("authoritative-heels");
                }
            });
            var honorificReads = 0;
            var honorific = new HonorificIntegration(new TestHonorificCharacterIpc
            {
                CaptureTitle = _ =>
                {
                    honorificReads++;
                    return ValueTask.FromResult("stale-reader-title");
                }
            });
            var heelsHost = new LocalChangeHarness(heels);
            var honorificHost = new LocalChangeHarness(honorific);

            heelsHost.Publish(new HeelsOffsetMessage());
            honorificHost.Publish(new HonorificMessage("event-carried-title"));

            var heelsResult = await heelsHost.TakePending().CaptureAsync(EmptyContext(), CancellationToken.None);
            var honorificResult = await honorificHost.TakePending().CaptureAsync(EmptyContext(), CancellationToken.None);

            Assert.Equal(1, heelsReads);
            Assert.Equal(0, honorificReads);
            Assert.Equal("authoritative-heels", CapturedString(heelsResult, PairChangeType.Heels, ObjectKind.Player));
            Assert.Equal("event-carried-title",
                CapturedString(honorificResult, PairChangeType.Honorific, ObjectKind.Player));
        }

        [Fact]
        public async Task Ready_transitions_refresh_local_authoritative_state()
        {
            var playerAddress = (nint)0x1234;
            var customizeReads = 0;
            var heelsReads = 0;
            var honorificReads = 0;
            var petNamesReads = 0;
            var customize = new CustomizePlusIntegration(new TestCustomizePlusCharacterIpc
            {
                CaptureScale = (address, _) =>
                {
                    Assert.Equal(playerAddress, address);
                    customizeReads++;
                    return ValueTask.FromResult("ready-customize");
                }
            });
            var heels = new SimpleHeelsIntegration(new TestSimpleHeelsCharacterIpc
            {
                CaptureOffset = _ =>
                {
                    heelsReads++;
                    return ValueTask.FromResult("ready-heels");
                }
            });
            var honorific = new HonorificIntegration(new TestHonorificCharacterIpc
            {
                CaptureTitle = _ =>
                {
                    honorificReads++;
                    return ValueTask.FromResult("ready-honorific");
                }
            });
            var petNames = new PetNamesIntegration(new TestPetNamesCharacterIpc
            {
                Capture = () =>
                {
                    petNamesReads++;
                    return "ready-pet-names";
                }
            });
            var customizeHost = new LocalChangeHarness(customize);
            var heelsHost = new LocalChangeHarness(heels);
            var honorificHost = new LocalChangeHarness(honorific);
            var petNamesHost = new LocalChangeHarness(petNames);

            customizeHost.Publish(new CharacterIntegrationReadyMessage(PairChangeType.CustomizePlus));
            heelsHost.Publish(new CharacterIntegrationReadyMessage(PairChangeType.Heels));
            honorificHost.Publish(new CharacterIntegrationReadyMessage(PairChangeType.Honorific));
            petNamesHost.Publish(new CharacterIntegrationReadyMessage(PairChangeType.PetNames));

            var customizeResult = await customizeHost.TakePending()
                .CaptureAsync(
                    new LocalCaptureContext(CharacterSyncSnapshot.Empty,
                        new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = playerAddress }), CancellationToken.None);
            var heelsResult = await heelsHost.TakePending().CaptureAsync(EmptyContext(), CancellationToken.None);
            var honorificResult = await honorificHost.TakePending().CaptureAsync(EmptyContext(), CancellationToken.None);
            var petNamesResult = await petNamesHost.TakePending().CaptureAsync(EmptyContext(), CancellationToken.None);

            Assert.Equal(1, customizeReads);
            Assert.Equal(1, heelsReads);
            Assert.Equal(1, honorificReads);
            Assert.Equal(1, petNamesReads);
            Assert.Equal("ready-customize",
                CapturedString(customizeResult, PairChangeType.CustomizePlus, ObjectKind.Player));
            Assert.Equal("ready-heels", CapturedString(heelsResult, PairChangeType.Heels, ObjectKind.Player));
            Assert.Equal("ready-honorific", CapturedString(honorificResult, PairChangeType.Honorific, ObjectKind.Player));
            Assert.Equal("ready-pet-names", CapturedString(petNamesResult, PairChangeType.PetNames, ObjectKind.Player));
        }

        [Fact]
        public void Required_glamourer_does_not_turn_generic_ready_or_disabled_events_into_incremental_work()
        {
            var host = new LocalChangeHarness(TestCharacterIntegrationComposition.CreateGlamourer());

            host.Publish(new CharacterIntegrationReadyMessage(PairChangeType.Glamourer));
            host.Publish(new CharacterIntegrationDisabledMessage(PairChangeType.Glamourer));

            Assert.False(host.HasPending);
        }

        [Fact]
        public async Task Disabled_integrations_publish_authoritative_clears_without_querying_unavailable_ipc()
        {
            var queryCount = 0;
            (CharacterFieldIntegration Integration, PairChangeType Type)[] integrations =
            [
                (new CustomizePlusIntegration(new TestCustomizePlusCharacterIpc
                {
                    CaptureScale = (_, _) =>
                    {
                        queryCount++;
                        return ValueTask.FromResult("must-not-be-read");
                    }
                }), PairChangeType.CustomizePlus),
                (new SimpleHeelsIntegration(new TestSimpleHeelsCharacterIpc
                {
                    CaptureOffset = _ =>
                    {
                        queryCount++;
                        return ValueTask.FromResult("must-not-be-read");
                    }
                }), PairChangeType.Heels),
                (new HonorificIntegration(new TestHonorificCharacterIpc
                {
                    CaptureTitle = _ =>
                    {
                        queryCount++;
                        return ValueTask.FromResult("must-not-be-read");
                    }
                }), PairChangeType.Honorific),
                (new MoodlesIntegration(new TestMoodlesCharacterIpc
                {
                    CaptureStatus = (_, _) =>
                    {
                        queryCount++;
                        return ValueTask.FromResult("must-not-be-read");
                    }
                }), PairChangeType.Moodles),
                (new PetNamesIntegration(new TestPetNamesCharacterIpc
                {
                    Capture = () =>
                    {
                        queryCount++;
                        return "must-not-be-read";
                    }
                }), PairChangeType.PetNames),
                (PulsarScenarioFixture.CreateStoppedIntegration(() => queryCount++), PairChangeType.Pulsar)
            ];

            foreach (var (integration, type) in integrations)
            {
                var host = new LocalChangeHarness(integration);
                host.Publish(new CharacterIntegrationDisabledMessage(type));

                var result = await host.TakePending().CaptureAsync(EmptyContext(), CancellationToken.None);

                Assert.Equal(string.Empty, CapturedString(result, type, ObjectKind.Player));
            }

            Assert.Equal(0, queryCount);
        }

        [Fact]
        public async Task Latest_disabled_or_ready_fact_wins_and_repeated_ready_coalesces()
        {
            var playerAddress = (nint)0x1234;
            var currentValue = "first-current-customize";
            var reads = 0;
            var integration = new CustomizePlusIntegration(new TestCustomizePlusCharacterIpc
            {
                CaptureScale = (address, _) =>
                {
                    Assert.Equal(playerAddress, address);
                    reads++;
                    return ValueTask.FromResult(currentValue);
                }
            });
            var host = new LocalChangeHarness(integration);

            host.Publish(new CharacterIntegrationDisabledMessage(PairChangeType.CustomizePlus));
            host.Publish(new CharacterIntegrationReadyMessage(PairChangeType.CustomizePlus));
            host.Publish(new CharacterIntegrationDisabledMessage(PairChangeType.CustomizePlus));

            var cleared = await host.TakePending().CaptureAsync(EmptyContext(), CancellationToken.None);

            Assert.Equal(string.Empty, CapturedString(cleared, PairChangeType.CustomizePlus, ObjectKind.Player));
            Assert.Equal(0, reads);

            host.Publish(new CharacterIntegrationReadyMessage(PairChangeType.CustomizePlus));
            var populated = await host.TakePending()
                .CaptureAsync(
                    new LocalCaptureContext(CharacterSyncSnapshot.Empty,
                        new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = playerAddress }), CancellationToken.None);

            Assert.Equal("first-current-customize",
                CapturedString(populated, PairChangeType.CustomizePlus, ObjectKind.Player));
            Assert.Equal(1, reads);

            currentValue = "latest-current-customize";
            host.Publish(new CharacterIntegrationReadyMessage(PairChangeType.CustomizePlus));
            host.Publish(new CharacterIntegrationReadyMessage(PairChangeType.CustomizePlus));

            var latest = await host.TakePending()
                .CaptureAsync(
                    new LocalCaptureContext(CharacterSyncSnapshot.Empty,
                        new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = playerAddress }), CancellationToken.None);

            Assert.Equal("latest-current-customize",
                CapturedString(latest, PairChangeType.CustomizePlus, ObjectKind.Player));
            Assert.Equal(2, reads);
        }

        [Fact]
        public async Task Glamourer_and_customize_events_capture_populated_values_for_the_resolved_target()
        {
            var address = (nint)0x1234;
            var glamourerReads = 0;
            var customizeReads = 0;
            var glamourer = new GlamourerIntegration(new TestGlamourerCharacterIpc
            {
                CaptureCustomization = (capturedAddress, _) =>
                {
                    Assert.Equal(address, capturedAddress);
                    glamourerReads++;
                    return ValueTask.FromResult("glamourer-state");
                }
            });
            var customize = new CustomizePlusIntegration(new TestCustomizePlusCharacterIpc
            {
                CaptureScale = (capturedAddress, _) =>
                {
                    Assert.Equal(address, capturedAddress);
                    customizeReads++;
                    return ValueTask.FromResult("customize-state");
                }
            });
            var glamourerHost = new LocalChangeHarness(glamourer);
            var customizeHost = new LocalChangeHarness(customize);
            var context = new LocalCaptureContext(CharacterSyncSnapshot.Empty,
                new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = address }, CaptureEmptyTrackedModState);

            glamourerHost.Publish(new GlamourerChangedMessage(address));
            customizeHost.Publish(new CustomizePlusMessage(address));

            var glamourerResult = await glamourerHost.TakePending().CaptureAsync(context, CancellationToken.None);
            var customizeResult = await customizeHost.TakePending().CaptureAsync(context, CancellationToken.None);

            Assert.Equal(1, glamourerReads);
            Assert.Equal(1, customizeReads);
            Assert.Empty(glamourerResult.FullCaptureRequiredKinds);
            Assert.Equal("glamourer-state", CapturedString(glamourerResult, PairChangeType.Glamourer, ObjectKind.Player));
            Assert.Equal("customize-state",
                CapturedString(customizeResult, PairChangeType.CustomizePlus, ObjectKind.Player));
        }

        [Fact]
        public async Task Moodles_ready_refreshes_authoritative_state()
        {
            var queryCount = 0;
            var integration = new MoodlesIntegration(new TestMoodlesCharacterIpc
            {
                CaptureStatus = (_, _) =>
                {
                    queryCount++;
                    return ValueTask.FromResult("authoritative");
                }
            });
            var host = new LocalChangeHarness(integration);
            var context = new LocalCaptureContext(CharacterSyncSnapshot.Empty,
                new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = (nint)0x1234 });

            host.Publish(new CharacterIntegrationReadyMessage(PairChangeType.Moodles));
            var refreshed = await host.TakePending().CaptureAsync(context, CancellationToken.None);

            Assert.Equal(1, queryCount);
            Assert.Equal("authoritative", CapturedString(refreshed, PairChangeType.Moodles, ObjectKind.Player));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Moodles_refresh_preserves_current_state_when_player_target_is_missing_or_zero(
            bool includeZeroAddress)
        {
            var queryCount = 0;
            var integration = new MoodlesIntegration(new TestMoodlesCharacterIpc
            {
                CaptureStatus = (_, _) =>
                {
                    queryCount++;
                    return ValueTask.FromResult("must-not-be-read");
                }
            });
            var host = new LocalChangeHarness(integration);
            var targetAddresses = includeZeroAddress
                ? new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = nint.Zero }
                : new Dictionary<ObjectKind, nint>();

            host.Publish(new CharacterIntegrationReadyMessage(PairChangeType.Moodles));
            var result = await host.TakePending()
                .CaptureAsync(new LocalCaptureContext(CharacterSyncSnapshot.Empty, targetAddresses), CancellationToken.None);

            Assert.Equal(0, queryCount);
            Assert.Empty(result.Patch.Fields);
            Assert.True(result.Patch.IsEmpty);
        }

        [Fact]
        public void Zero_addresses_are_not_resolved_as_concrete_targets()
        {
            var knownAddress = (nint)0x1234;
            var context = new LocalCaptureContext(CharacterSyncSnapshot.Empty,
                new Dictionary<ObjectKind, nint>
                {
                    [ObjectKind.Player] = nint.Zero, [ObjectKind.Pet] = nint.Zero, [ObjectKind.Companion] = knownAddress
                });

            Assert.False(context.TryResolveAddress(nint.Zero, out _));
            Assert.True(context.TryResolveAddress(knownAddress, out var resolvedKind));
            Assert.Equal(ObjectKind.Companion, resolvedKind);
        }

        [Fact]
        public async Task Unknown_customize_address_captures_every_tracked_object_once()
        {
            var integration = TestCharacterIntegrationComposition.CreateCustomizePlus();
            var host = new LocalChangeHarness(integration);
            var targetAddresses = Enum.GetValues<ObjectKind>().ToDictionary(static kind => kind, static _ => nint.Zero);

            host.Publish(new CustomizePlusMessage(null));
            var result = await host.TakePending()
                .CaptureAsync(new LocalCaptureContext(CharacterSyncSnapshot.Empty, targetAddresses), CancellationToken.None);

            var expectedFields = Enum.GetValues<ObjectKind>()
                .Select(static kind => new CharacterFieldKey(PairChangeType.CustomizePlus, kind))
                .ToHashSet();
            Assert.True(expectedFields.SetEquals(result.Patch.Fields));
            foreach (var field in expectedFields)
            {
                Assert.Equal(string.Empty, CapturedString(result, field.Type, field.ObjectKind));
            }
        }

        [Fact]
        public async Task Glamourer_change_requests_full_reseed_when_tracked_mod_cache_is_not_authoritative()
        {
            var integration = TestCharacterIntegrationComposition.CreateGlamourer();
            var host = new LocalChangeHarness(integration);
            var targetAddresses = new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = nint.Zero };

            host.Publish(new GlamourerChangedMessage(nint.Zero));
            var recovery = await host.TakePending()
                .CaptureAsync(new LocalCaptureContext(CharacterSyncSnapshot.Empty, targetAddresses), CancellationToken.None);

            Assert.Contains(ObjectKind.Player, recovery.FullCaptureRequiredKinds);
            Assert.Empty(recovery.Patch.Fields);

            host.Publish(new GlamourerChangedMessage(nint.Zero));
            var current = await host.TakePending()
                .CaptureAsync(
                    new LocalCaptureContext(CharacterSyncSnapshot.Empty, targetAddresses, CaptureEmptyTrackedModState),
                    CancellationToken.None);

            Assert.Empty(current.FullCaptureRequiredKinds);
            Assert.Contains(new CharacterFieldKey(PairChangeType.Glamourer, ObjectKind.Player), current.Patch.Fields);
        }

        [Fact]
        public async Task Glamourer_recovery_detects_a_physical_path_change_even_when_wire_mod_state_is_equal()
        {
            var integration = TestCharacterIntegrationComposition.CreateGlamourer();
            var host = new LocalChangeHarness(integration);
            var current = new LocalModCaptureSidecar([
                new FileReplacement(["chara/equipment/e0001/model.mdl"], PhysicalPath("old/model.mdl")) { Hash = "SAME" }
            ]);
            var observed = new LocalModCaptureSidecar([
                new FileReplacement(["chara/equipment/e0001/model.mdl"], PhysicalPath("new/model.mdl")) { Hash = "SAME" }
            ]);

            LocalModCaptureSidecar CaptureObserved(ObjectKind _)
            {
                return observed;
            }

            host.Publish(new GlamourerChangedMessage(nint.Zero));
            var result = await host.TakePending()
                .CaptureAsync(
                    new LocalCaptureContext(CharacterSyncSnapshot.Empty,
                        new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = nint.Zero }, CaptureObserved,
                        new Dictionary<ObjectKind, LocalModCaptureSidecar> { [ObjectKind.Player] = current }),
                    CancellationToken.None);

            Assert.Empty(result.Patch.Fields);
            Assert.Contains(ObjectKind.Player, result.FullCaptureRequiredKinds);
        }

        [Fact]
        public async Task Glamourer_reseeds_nonempty_wire_mod_state_when_its_physical_sidecar_is_missing()
        {
            var integration = TestCharacterIntegrationComposition.CreateGlamourer();
            var host = new LocalChangeHarness(integration);
            var observed = new LocalModCaptureSidecar([
                new FileReplacement(["chara/equipment/e0001/model.mdl"], PhysicalPath("model.mdl")) { Hash = "SAME" }
            ]);
            var builder = new CharacterSyncBuilder();
            builder.SetFiles(PairChangeType.ModdedPaths, ObjectKind.Player, observed.BuildCanonicalFileReplacements());

            LocalModCaptureSidecar CaptureObserved(ObjectKind _)
            {
                return observed;
            }

            host.Publish(new GlamourerChangedMessage(nint.Zero));
            var result = await host.TakePending()
                .CaptureAsync(
                    new LocalCaptureContext(builder.Build(),
                        new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = nint.Zero }, CaptureObserved),
                    CancellationToken.None);

            Assert.Empty(result.Patch.Fields);
            Assert.Contains(ObjectKind.Player, result.FullCaptureRequiredKinds);
        }

        [Fact]
        public void Physical_mod_sidecar_is_detached_from_mutable_capture_objects()
        {
            var source = new FileReplacement(["chara/equipment/e0001/model.mdl"],
                PhysicalPath("model.mdl")) { Hash = "ABC" };
            var sidecar = new LocalModCaptureSidecar([source]);

            source.Hash = "MUTATED";
            source.GamePaths.Clear();
            var cloned = Assert.Single(sidecar.ClonePhysicalReplacements());

            Assert.Equal("ABC", cloned.Hash);
            Assert.Contains("chara/equipment/e0001/model.mdl", cloned.GamePaths);
        }

        [Fact]
        public async Task Transient_resource_changes_reseed_only_when_observed_physical_state_diverges()
        {
            var integration = TestCharacterIntegrationComposition.CreatePenumbra();
            var host = new LocalChangeHarness(integration);
            var current = new LocalModCaptureSidecar([
                new FileReplacement(["chara/equipment/e0001/model.mdl"], PhysicalPath("old/model.mdl")) { Hash = "OLD" }
            ]);
            var observed = current;

            LocalModCaptureSidecar CaptureObserved(ObjectKind _)
            {
                return observed;
            }

            var context = new LocalCaptureContext(CharacterSyncSnapshot.Empty,
                new Dictionary<ObjectKind, nint> { [ObjectKind.Player] = (nint)0x1234 }, CaptureObserved,
                new Dictionary<ObjectKind, LocalModCaptureSidecar> { [ObjectKind.Player] = current });

            host.Publish(new TransientResourceChangedMessage((nint)0x1234));
            var unchanged = await host.TakePending().CaptureAsync(context, CancellationToken.None);
            Assert.Empty(unchanged.Patch.Fields);
            Assert.Empty(unchanged.FullCaptureRequiredKinds);

            observed = new LocalModCaptureSidecar([
                new FileReplacement(["chara/equipment/e0001/model.mdl"], PhysicalPath("new/model.mdl")) { Hash = "NEW" }
            ]);
            host.Publish(new TransientResourceChangedMessage((nint)0x1234));
            var recovery = await host.TakePending().CaptureAsync(context, CancellationToken.None);

            Assert.Empty(recovery.Patch.Fields);
            Assert.Contains(ObjectKind.Player, recovery.FullCaptureRequiredKinds);
        }

        [Fact]
        public void Production_composition_requires_runtime_capture_dependencies()
        {
            var services = new ServiceCollection();
            services.AddSyncIntegrations();
            using var provider = services.BuildServiceProvider(true);

            var exception = Assert.Throws<InvalidOperationException>(() =>
                provider.GetRequiredService<GlamourerIntegration>());

            Assert.Contains(nameof(IpcCallerGlamourer), exception.ToString());
        }

        private static LocalCaptureContext EmptyContext()
        {
            return new LocalCaptureContext(CharacterSyncSnapshot.Empty, new Dictionary<ObjectKind, nint>());
        }

        private static string CapturedString(LocalCaptureResult result, PairChangeType type, ObjectKind objectKind)
        {
            Assert.True(result.Patch.TryGetString(type, objectKind, out var value));
            return value;
        }

        private static LocalModCaptureSidecar CaptureEmptyTrackedModState(ObjectKind _)
        {
            return LocalModCaptureSidecar.Empty;
        }

        private static string PhysicalPath(string relativePath)
        {
            return Path.GetFullPath(Path.Combine("Mods", relativePath)).Replace('\\', '/');
        }

        private sealed class LocalChangeHarness
        {
            private readonly TestSubscriptionSink _subscriptions = new();
            private readonly LocalCaptureSlot _slot;
            private bool _pending;

            public LocalChangeHarness(CharacterFieldIntegration source)
            {
                _slot = source.CaptureSlot;
                var context = new LocalChangeSubscriptionContext(_subscriptions, _ => _pending = true);
                context.Attach(_slot);
                source.Subscribe(context);
            }

            public void Publish<TMessage>(TMessage message) where TMessage : MessageBase
            {
                _subscriptions.Publish(message);
            }

            public bool HasPending => _pending;

            public PendingCapture TakePending()
            {
                if (!_pending || !_slot.TryBegin(DateTimeOffset.MaxValue))
                {
                    throw new InvalidOperationException("No local capture work is pending.");
                }

                _pending = false;
                return new PendingCapture(_slot);
            }
        }

        private sealed class PendingCapture(LocalCaptureSlot slot)
        {
            public async ValueTask<LocalCaptureResult> CaptureAsync(LocalCaptureContext context,
                CancellationToken cancellationToken)
            {
                try
                {
                    return await slot.CaptureActiveAsync(context, cancellationToken);
                }
                finally
                {
                    slot.CompleteActive(DateTimeOffset.UtcNow);
                }
            }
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