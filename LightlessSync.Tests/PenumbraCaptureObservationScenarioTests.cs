using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.Tests
{
    public sealed class PenumbraCaptureObservationScenarioTests
    {
        [Fact]
        public void Null_resource_snapshot_is_inconclusive_but_confirmed_empty_is_authoritative()
        {
            Assert.Throws<InvalidOperationException>(() => PenumbraCapture.RequireAuthoritativeCharacterData(null));

            var confirmedEmpty = new Dictionary<string, HashSet<string>>();
            Assert.Empty(PenumbraCapture.RequireAuthoritativeCharacterData(confirmedEmpty));
        }
    }
}