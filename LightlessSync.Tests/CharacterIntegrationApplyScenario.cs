using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.Tests
{
    internal sealed class CharacterIntegrationApplyScenario : IDisposable
    {
        private readonly TestTargetAuthority _authority = new();

        public CharacterIntegrationApplyScenario()
        {
            Target = new PairTarget(ObjectKind.Player, (nint)0x4567, 51, "visible-pair",
                TestTargetEffectAdmission.BeginTarget(_authority, ObjectKind.Player));
        }

        public PairTarget Target { get; }

        public PairIntegrationEffectReceipts Receipts => TestTargetEffectAdmission.Effects(_authority);

        public AdmittedPairApplyContext Apply(string value)
        {
            return new AdmittedPairApplyContext(Guid.NewGuid(), value, Target, null, Receipts);
        }

        public PairCleanupContext Cleanup(PairCleanupMode mode = PairCleanupMode.RevertAndReleaseStructuralSources)
        {
            return new PairCleanupContext(Guid.NewGuid(), "integration apply scenario", mode, Target,
                TestTargetEffectAdmission.For(_authority), Receipts,
                penumbraSession: TestTargetEffectAdmission.Penumbra(_authority));
        }

        public void Dispose()
        {
            _authority.Dispose();
        }
    }
}