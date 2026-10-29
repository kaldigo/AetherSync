using LightlessSync.PlayerData.Pairs;

namespace LightlessSync.UI.Optimization;

internal sealed record PairPerformanceTotals(
    long DisplayVramBytes,
    long OriginalVramBytes,
    long EffectiveVramBytes,
    bool HasOriginalVram,
    bool HasEffectiveVram,
    PairTriangleTotals Triangles)
{
    public bool HasVramData => HasOriginalVram || HasEffectiveVram;

    internal static PairPerformanceTotals FromStates(IEnumerable<PairDisplayRuntimeState> states)
    {
        long displayVram = 0;
        long originalVram = 0;
        long effectiveVram = 0;
        bool hasOriginalVram = false;
        bool hasEffectiveVram = false;
        long activeTriangles = 0;
        long? originalTriangles = 0;
        int ready = 0;
        int pending = 0;
        foreach (PairDisplayRuntimeState state in states)
        {
            if (!state.IsVisible)
                continue;

            if (state.LastAppliedApproximateVramBytes >= 0)
            {
                originalVram += state.LastAppliedApproximateVramBytes;
                hasOriginalVram = true;
            }
            if (state.LastAppliedApproximateEffectiveVramBytes >= 0)
            {
                effectiveVram += state.LastAppliedApproximateEffectiveVramBytes;
                displayVram += state.LastAppliedApproximateEffectiveVramBytes;
                hasEffectiveVram = true;
            }
            else if (state.LastAppliedApproximateVramBytes >= 0)
            {
                displayVram += state.LastAppliedApproximateVramBytes;
            }

            if (state.Triangles is not { } triangles)
            {
                ++pending;
                originalTriangles = null;
                continue;
            }

            ++ready;
            activeTriangles += triangles.Active;
            originalTriangles += triangles.BeforeDecimation;
        }

        return new PairPerformanceTotals(displayVram, originalVram, effectiveVram, hasOriginalVram, hasEffectiveVram,
            new PairTriangleTotals(ready == 0 ? null : new PairTriangleMetrics(activeTriangles, originalTriangles), pending));
    }
}

internal readonly record struct PairTriangleTotals(PairTriangleMetrics? Metrics, int PendingPairs);
