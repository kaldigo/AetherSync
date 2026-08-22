using LightlessSync.API.Data;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Integrations;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Immutable;

namespace LightlessSync.Tests
{
    internal sealed class CharacterStateDriver
    {
        private static readonly Lazy<CharacterSyncAlgebra> ProductionStateEngine = new(static () =>
        {
            var services = new ServiceCollection();
            services.AddTestSyncIntegrations();
            var provider = services.BuildServiceProvider(true);
            return provider.GetRequiredService<CharacterSyncAlgebra>();
        });

        private CharacterSyncSnapshot _snapshot;

        private CharacterStateDriver(CharacterSyncSnapshot snapshot)
        {
            _snapshot = snapshot;
        }

        public static CharacterStateDriver Import(CharacterData data)
        {
            return new CharacterStateDriver(Algebra.ImportFull(data));
        }

        public CharacterData Export()
        {
            return Algebra.ExportFull(_snapshot);
        }

        public bool SemanticallyEquals(CharacterStateDriver other)
        {
            return _snapshot.SemanticallyEquals(other._snapshot);
        }

        public CharacterStateDriver Clone()
        {
            return new CharacterStateDriver(_snapshot);
        }

        public (ImmutableArray<CharacterFieldKey> ChangedFields, PairVisualDeltaDto VisualDelta, PairModDeltaDto ModDelta)
            BuildDiffFrom(CharacterStateDriver baseline)
        {
            var changedFields = Algebra.GetChangedFields(baseline._snapshot, _snapshot);
            return (changedFields, Algebra.CreateSparseVisualDelta(_snapshot, changedFields),
                Algebra.CreateSparseModDelta(_snapshot, changedFields));
        }

        public void Apply(PairVisualDeltaDto visualDelta, PairModDeltaDto modDelta)
        {
            _snapshot = Algebra.ApplyDelta(_snapshot, visualDelta, modDelta).Snapshot;
        }

        private static CharacterSyncAlgebra Algebra => ProductionStateEngine.Value;
    }
}