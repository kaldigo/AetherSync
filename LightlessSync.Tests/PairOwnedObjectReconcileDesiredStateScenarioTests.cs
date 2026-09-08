using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;

namespace LightlessSync.Tests
{
    public sealed class PairOwnedObjectReconcileDesiredStateScenarioTests
    {
        private const ObjectKind Kind = ObjectKind.Pet;

        [Fact]
        public void Full_then_sparse_update_preserves_the_other_field_and_explicit_clear_remains_known()
        {
            var state = new PairOwnedObjectReconcileState(Kind, OwnedObjectScenarioFields.Bindings,
                OwnedObjectScenarioFields.TypeMask);

            Assert.Equal(PairChangeType.Glamourer | PairChangeType.CustomizePlus,
                state.ApplyDesiredPatch(Full("glamour-a", "scale-a")));
            var full = state.Capture();

            Assert.Equal(PairChangeType.Glamourer, state.ApplyDesiredPatch(Delta("glamour-b")));
            var sparse = state.Capture();
            Assert.Equal("glamour-b", GetDesired(sparse, PairChangeType.Glamourer));
            Assert.Equal("scale-a", GetDesired(sparse, PairChangeType.CustomizePlus));

            Assert.Equal(PairChangeType.CustomizePlus, state.ApplyDesiredPatch(Delta(customizePlus: string.Empty)));
            var cleared = state.Capture();
            Assert.Equal(PairChangeType.Glamourer | PairChangeType.CustomizePlus, cleared.SelectedTypes);
            Assert.Equal(string.Empty, GetDesired(cleared, PairChangeType.CustomizePlus));
            Assert.Equal(PairChangeType.None, state.ApplyDesiredPatch(Delta(customizePlus: string.Empty)));

            // A captured apply still contains the values that existed when it was captured.
            Assert.Equal("glamour-a", GetDesired(full, PairChangeType.Glamourer));
            Assert.Equal("scale-a", GetDesired(full, PairChangeType.CustomizePlus));
        }

        [Fact]
        public void Full_state_marks_missing_values_as_authoritative_known_clears()
        {
            var state = new PairOwnedObjectReconcileState(Kind, OwnedObjectScenarioFields.Bindings,
                OwnedObjectScenarioFields.TypeMask);

            var changed = state.ApplyDesiredPatch(Full("glamour-only"));
            var capture = state.Capture();

            Assert.Equal(PairChangeType.Glamourer | PairChangeType.CustomizePlus, changed);
            Assert.Equal(PairChangeType.Glamourer | PairChangeType.CustomizePlus, capture.SelectedTypes);
            Assert.Equal("glamour-only", GetDesired(capture, PairChangeType.Glamourer));
            Assert.Equal(string.Empty, GetDesired(capture, PairChangeType.CustomizePlus));
        }

        [Fact]
        public void Known_empty_value_can_be_settled_and_selected_for_an_explicit_replay()
        {
            var state = new PairOwnedObjectReconcileState(Kind, OwnedObjectScenarioFields.Bindings,
                OwnedObjectScenarioFields.TypeMask);
            state.ApplyDesiredPatch(Delta(customizePlus: string.Empty));
            var initial = state.Capture();
            state.Complete(initial, PairChangeType.CustomizePlus, false);

            Assert.Equal(PairChangeType.None, state.Capture().SelectedTypes);
            Assert.True(state.SelectKnown(PairChangeType.CustomizePlus));

            var replay = state.Capture();
            Assert.Equal(PairChangeType.CustomizePlus, replay.SelectedTypes);
            Assert.Equal(string.Empty, GetDesired(replay, PairChangeType.CustomizePlus));
        }

        private static string GetDesired(PairOwnedObjectReconcileWork work, PairChangeType type)
        {
            Assert.True(work.Desired.TryGetString(type, Kind, out var value));
            return value;
        }

        private static CharacterSyncPatch Full(string? glamourer = null, string? customizePlus = null)
        {
            return Delta(glamourer ?? string.Empty, customizePlus ?? string.Empty);
        }

        private static CharacterSyncPatch Delta(string? glamourer = null, string? customizePlus = null)
        {
            var fields = new List<KeyValuePair<CharacterFieldKey, CharacterFieldValue>>();
            if (glamourer is not null)
            {
                fields.Add(new KeyValuePair<CharacterFieldKey, CharacterFieldValue>(
                    new CharacterFieldKey(PairChangeType.Glamourer, Kind), CharacterFieldValue.From(glamourer)));
            }

            if (customizePlus is not null)
            {
                fields.Add(new KeyValuePair<CharacterFieldKey, CharacterFieldValue>(
                    new CharacterFieldKey(PairChangeType.CustomizePlus, Kind), CharacterFieldValue.From(customizePlus)));
            }

            return new CharacterSyncPatch(fields);
        }
    }
}