using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using Microsoft.Extensions.DependencyInjection;
using LocalFileReplacementData = LightlessSync.PlayerData.Data.LocalFileReplacementData;

namespace LightlessSync.Tests
{
    public sealed class OutboundSyncScenarioTests
    {
        private static readonly Lazy<IServiceProvider> Services = new(static () =>
        {
            var services = new ServiceCollection();
            services.AddTestSyncIntegrations();
            services.AddSingleton<PairOutboundDispatchRules>();
            return services.BuildServiceProvider(true);
        });

        private static CharacterSyncAlgebra Algebra => Services.Value.GetRequiredService<CharacterSyncAlgebra>();

        [Fact]
        public void Consecutive_complete_observations_publish_latest_state_and_exact_recapture_scope()
        {
            var store = new LocalCharacterDataSnapshotStore(Algebra);
            var published = new List<PairOutboundDesiredObservation?>();
            store.ObservationChanged += published.Add;

            store.CommitObserved(Algebra.ImportFull(new CharacterData { PetNamesData = "Alpha" }),
                new Dictionary<ObjectKind, List<LocalFileReplacementData>>(), [ObjectKind.Player]);
            store.CommitObserved(Algebra.ImportFull(new CharacterData { PetNamesData = "Beta" }),
                new Dictionary<ObjectKind, List<LocalFileReplacementData>>(), [ObjectKind.Pet]);

            Assert.Collection(published, alpha =>
            {
                Assert.Equal("Alpha",
                    Algebra.ExportFull(Assert.IsType<PairOutboundDesiredObservation>(alpha).Snapshot).PetNamesData);
                Assert.Equal([ObjectKind.Player], alpha!.RecapturedObjectKinds);
            }, beta =>
            {
                Assert.Equal("Beta",
                    Algebra.ExportFull(Assert.IsType<PairOutboundDesiredObservation>(beta).Snapshot).PetNamesData);
                Assert.Equal([ObjectKind.Pet], beta!.RecapturedObjectKinds);
            });
            Assert.Equal("Beta", Assert.IsType<CharacterData>(store.CurrentSnapshot).PetNamesData);
        }

        [Fact]
        public void Runtime_reset_removes_old_state_and_allows_a_fresh_observation()
        {
            var store = new LocalCharacterDataSnapshotStore(Algebra);
            PairOutboundDesiredObservation? published = new(CharacterSyncAlgebra.Empty,
                System.Collections.Immutable.ImmutableHashSet<ObjectKind>.Empty);
            store.ObservationChanged += observation => published = observation;
            store.CommitObserved(Algebra.ImportFull(new CharacterData { PetNamesData = "Alpha" }),
                new Dictionary<ObjectKind, List<LocalFileReplacementData>>
                {
                    [ObjectKind.Player] =
                    [
                        new LocalFileReplacementData("ABC", "C:/mods/player.mdl", ["chara/equipment/e0001/model.mdl"])
                    ]
                });

            store.ResetRuntime();

            Assert.Null(published);
            Assert.Null(store.CurrentSnapshot);
            Assert.Empty(store.CurrentLocalFileReplacements);

            store.CommitObserved(Algebra.ImportFull(new CharacterData { PetNamesData = "Fresh" }),
                new Dictionary<ObjectKind, List<LocalFileReplacementData>>());

            Assert.Equal("Fresh",
                Algebra.ExportFull(Assert.IsType<PairOutboundDesiredObservation>(published).Snapshot).PetNamesData);
            Assert.Equal("Fresh", Assert.IsType<CharacterData>(store.CurrentSnapshot).PetNamesData);
            Assert.Empty(store.CurrentLocalFileReplacements);
        }

        [Fact]
        public void Scalar_only_commit_preserves_the_existing_local_file_projection()
        {
            var store = new LocalCharacterDataSnapshotStore(Algebra);
            store.CommitObserved(CharacterSyncAlgebra.Empty, new Dictionary<ObjectKind, List<LocalFileReplacementData>>
            {
                [ObjectKind.Player] =
                [
                    new LocalFileReplacementData("ABC", "C:/mods/player.mdl", ["chara/equipment/e0001/model.mdl"])
                ]
            });

            store.CommitObserved(Algebra.ImportFull(new CharacterData { PetNamesData = "Alpha" }));
            store.CommitObserved(Algebra.ImportFull(new CharacterData { PetNamesData = "Beta" }));

            Assert.Equal("Beta", Assert.IsType<CharacterData>(store.CurrentSnapshot).PetNamesData);
            Assert.Equal("C:/mods/player.mdl",
                Assert.Single(store.CurrentLocalFileReplacements[ObjectKind.Player]).ResolvedPath);
        }

        [Fact]
        public void Dispatch_routes_are_derived_from_the_exact_changed_fields()
        {
            var rules = Services.Value.GetRequiredService<PairOutboundDispatchRules>();
            var visual = rules.ResolveDispatchPlan([new CharacterFieldKey(PairChangeType.PetNames, ObjectKind.Player)]);
            Assert.Equal(PairOutboundRoute.Visual, visual.Route);

            var mods = rules.ResolveDispatchPlan([
                new CharacterFieldKey(PairChangeType.ModdedPaths, ObjectKind.Player),
                new CharacterFieldKey(PairChangeType.Manipulation, ObjectKind.Player)
            ]);
            Assert.Equal(PairOutboundRoute.Mods, mods.Route);
            Assert.True(mods.HasManipulationChanges);

            var mixed = rules.ResolveDispatchPlan([
                new CharacterFieldKey(PairChangeType.ModdedPaths, ObjectKind.Player),
                new CharacterFieldKey(PairChangeType.PetNames, ObjectKind.Player)
            ]);
            Assert.Equal(PairOutboundRoute.Full, mixed.Route);
        }
    }
}