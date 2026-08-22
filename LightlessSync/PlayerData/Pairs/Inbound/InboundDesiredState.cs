using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
namespace LightlessSync.PlayerData.Pairs
{
    /// <summary>
    /// Stores pair data before it is passed to a runtime. <see cref="Authority"/>
    /// contains fields that may be applied now. <see cref="PendingBeforeBaseline"/>
    /// keeps patches received before the first full update so they can be added
    /// to that baseline.
    /// </summary>
    internal sealed record InboundDesiredState(
        CharacterSyncPatch Authority,
        CharacterSyncPatch PendingBeforeBaseline,
        bool HasBaseline)
    {
        public static InboundDesiredState Initial()
        {
            return new InboundDesiredState(CharacterSyncPatch.Empty, CharacterSyncPatch.Empty, false);
        }

        public bool HasState => !Authority.IsEmpty;
    }

    internal enum InboundDesiredMutationDisposition
    {
        NoChange,
        BufferedUntilBaseline,
        Changed
    }

    internal readonly record struct InboundDesiredTransition(
        InboundDesiredState State,
        InboundDesiredMutationDisposition Disposition);

    /// <summary>Applies full updates and patches to <see cref="InboundDesiredState"/>.</summary>
    internal sealed class InboundDesiredStateReducer(CharacterSyncAlgebra syncAlgebra)
    {
        public InboundDesiredTransition Replace(InboundDesiredState state, CharacterSyncSnapshot baseline)
        {
            var snapshot = state.PendingBeforeBaseline.IsEmpty
                ? baseline
                : syncAlgebra.ApplyPatch(baseline, state.PendingBeforeBaseline).Snapshot;
            var authority = syncAlgebra.CreatePatch(snapshot, syncAlgebra.Fields);
            var disposition = !state.HasBaseline || !state.Authority.SemanticallyEquals(authority)
                ? InboundDesiredMutationDisposition.Changed
                : InboundDesiredMutationDisposition.NoChange;

            return new InboundDesiredTransition(
                state with
                {
                    Authority = authority,
                    PendingBeforeBaseline = CharacterSyncPatch.Empty,
                    HasBaseline = true
                }, disposition);
        }

        public InboundDesiredTransition Patch(InboundDesiredState state, CharacterSyncPatch patch)
        {
            if (patch.IsEmpty)
            {
                return new InboundDesiredTransition(state, InboundDesiredMutationDisposition.NoChange);
            }

            var touchedFields = patch.EnumerateFields().ToArray();
            var beforeBaseline = !state.HasBaseline;
            var pending = beforeBaseline ? state.PendingBeforeBaseline.Overlay(patch) : state.PendingBeforeBaseline;
            if (beforeBaseline && !touchedFields.All(field => syncAlgebra.CanApplyBeforeBaseline(field.Type)))
            {
                return new InboundDesiredTransition(state with { PendingBeforeBaseline = pending },
                    InboundDesiredMutationDisposition.BufferedUntilBaseline);
            }

            var authority = state.Authority.Overlay(patch);
            return state.Authority.SemanticallyEquals(authority)
                ? new InboundDesiredTransition(state, InboundDesiredMutationDisposition.NoChange)
                : new InboundDesiredTransition(
                    state with
                    {
                        Authority = authority,
                        PendingBeforeBaseline = pending,
                    }, InboundDesiredMutationDisposition.Changed);
        }

        public InboundDesiredState Clear()
        {
            return InboundDesiredState.Initial();
        }
    }
}
