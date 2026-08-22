using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace LightlessSync.Tests
{
    public sealed class SyncIntegrationCompositionScenarioTests
    {
        [Fact]
        public void Metadata_composition_resolves_the_complete_concrete_schema()
        {
            using var provider = BuildMetadataComposition();

            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var composition = provider.GetRequiredService<IntegrationRegistry>();
            var expectedTypes = Enum.GetValues<PairChangeType>()
                .Where(IsSingleBit)
                .OrderBy(static type => (int)type)
                .ToArray();

            Assert.Equal(expectedTypes, engine.Bindings.Select(static field => field.Type));
            Assert.Equal(engine.Bindings,
                composition.CaptureIntegrations.SelectMany(static integration => integration.Fields)
                    .OrderBy(static field => field.Type));
            Assert.Same(engine, provider.GetRequiredService<CharacterSyncAlgebra>());
            Assert.Equal([PairChangeType.Manipulation, PairChangeType.ModdedPaths],
                provider.GetRequiredService<PenumbraIntegration>().Fields.Select(static field => field.Type).Order());
            Assert.Equal(PairChangeType.Pulsar, provider.GetRequiredService<PulsarIntegration>().Fields.Single().Type);
            Assert.Equal([PairChangeType.Glamourer, PairChangeType.CustomizePlus],
                engine.OwnedObjectBindings.Select(static field => field.Type));
            Assert.Equal(PairChangeType.Glamourer | PairChangeType.CustomizePlus, engine.OwnedObjectTypeMask);
        }

        [Fact]
        public void Registry_wires_capture_event_subscriptions_to_their_stable_slots()
        {
            using var provider = BuildMetadataComposition();
            var registry = provider.GetRequiredService<IntegrationRegistry>();
            var subscriptions = new TestSubscriptionSink();
            LocalCaptureSlot? invalidated = null;
            registry.SubscribeLocalCapture(new LocalChangeSubscriptionContext(subscriptions, slot => invalidated = slot));

            subscriptions.Publish(new HonorificMessage("new-title"));

            Assert.Same(provider.GetRequiredService<HonorificIntegration>().CaptureSlot, invalidated);
        }

        [Fact]
        public void Framework_apply_runs_in_fixed_order_with_prepared_pulsar_after_manipulation()
        {
            using var provider = BuildMetadataComposition();
            var runner = provider.GetRequiredService<PairIntegrationApplyRunner>();
            var pulsarIntegration = provider.GetRequiredService<PulsarIntegration>();
            using var session = new TestTargetAuthority();
            var target = new PairTarget(ObjectKind.Player, (nint)0x1234, 7, "composition-order",
                TestTargetEffectAdmission.BeginTarget(session, ObjectKind.Player));
            var selected = PairChangeType.Glamourer |
                           PairChangeType.CustomizePlus |
                           PairChangeType.Heels |
                           PairChangeType.Honorific |
                           PairChangeType.Moodles |
                           PairChangeType.PetNames |
                           PairChangeType.Pulsar;
            var context = new PairApplyTargetContext(Guid.NewGuid(), CharacterSyncSnapshot.Empty, selected, target,
                CancellationToken.None, TestTargetEffectAdmission.For(session, candidate => candidate == target),
                TestTargetEffectAdmission.Effects(session), penumbraSession: TestTargetEffectAdmission.Penumbra(session));

            var before = runner.ExecuteBeforePenumbraManipulationOnFrameworkThread(context);
            var after = runner.ExecutePlayerAfterPenumbraManipulationOnFrameworkThread(context,
                new PulsarPreparationResult(null));
            var all = runner.ExecutePlayerAllOnFrameworkThread(context, new PulsarPreparationResult(null));

            Assert.Equal([PairChangeType.Glamourer], before.Steps.Select(static step => step.Types));
            Assert.Equal([
                PairChangeType.CustomizePlus,
                PairChangeType.Heels,
                PairChangeType.Honorific,
                PairChangeType.Moodles,
                PairChangeType.PetNames,
                PairChangeType.Pulsar
            ], after.Steps.Select(static step => step.Types));
            Assert.Equal(before.Steps.Concat(after.Steps).Select(static step => step.Types),
                all.Steps.Select(static step => step.Types));
            Assert.Equal([
                    PairChangeType.ModdedPaths,
                    PairChangeType.Glamourer,
                    PairChangeType.Manipulation,
                    PairChangeType.CustomizePlus,
                    PairChangeType.Heels,
                    PairChangeType.Honorific,
                    PairChangeType.Moodles,
                    PairChangeType.PetNames,
                    PairChangeType.Pulsar
                ],
                new[] { PairChangeType.ModdedPaths, before.Steps.Single().Types, PairChangeType.Manipulation }.Concat(
                    after.Steps.Select(static step => step.Types)));
            Assert.IsNotAssignableFrom<IFrameworkCharacterApplyStep>(pulsarIntegration);
        }

        [Fact]
        public void Cleanup_composition_contains_every_plugin_owned_effect_in_semantic_order()
        {
            using var provider = BuildMetadataComposition();
            var composition = provider.GetRequiredService<IntegrationRegistry>();

            Assert.Equal([
                "Glamourer",
                "Customize+",
                "Simple Heels",
                "Honorific",
                "Moodles",
                "Pet Renamer",
                "Pulsar"
            ], composition.PluginStateCleanups.Select(static cleanup => cleanup.DisplayName));
            Assert.Same(provider.GetRequiredService<PenumbraIntegration>(), composition.Penumbra);
            Assert.Same(provider.GetRequiredService<PulsarIntegration>(), composition.Pulsar);
        }

        [Theory]
        [InlineData((int)PairChangeType.Glamourer, false, false, false)]
        [InlineData((int)PairChangeType.CustomizePlus, false, false, false)]
        [InlineData((int)PairChangeType.Heels, true, false, true)]
        [InlineData((int)PairChangeType.Honorific, true, false, true)]
        [InlineData((int)PairChangeType.Moodles, true, false, true)]
        [InlineData((int)PairChangeType.PetNames, true, false, true)]
        [InlineData((int)PairChangeType.Pulsar, true, false, true)]
        [InlineData((int)PairChangeType.Manipulation, true, false, false)]
        [InlineData((int)PairChangeType.ModdedPaths, false, true, false)]
        public void Field_bindings_carry_their_shape_and_baseline_requirements(int rawType, bool playerOnly, bool file,
            bool canApplyBeforeBaseline)
        {
            using var provider = BuildMetadataComposition();
            var engine = provider.GetRequiredService<CharacterSyncAlgebra>();
            var field = engine.Bindings.Single(field => field.Type == (PairChangeType)rawType);

            Assert.Equal(playerOnly, field.IsPlayerOnly);
            Assert.Equal(file, field.IsFile);
            Assert.Equal(canApplyBeforeBaseline, field.CanApplyBeforeBaseline);
        }

        private static ServiceProvider BuildMetadataComposition()
        {
            var services = new ServiceCollection();
            services.AddTestSyncIntegrations();
            return services.BuildServiceProvider(true);
        }

        private static bool IsSingleBit(PairChangeType type)
        {
            var value = (uint)type;
            return value != 0 && (value & (value - 1)) == 0;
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
                foreach (var handler in _handlers.GetValueOrDefault(typeof(TMessage)) ?? [])
                {
                    ((Action<TMessage>)handler)(message);
                }
            }
        }
    }
}