using LightlessSync.PlayerData.Pairs;

namespace LightlessSync.Services;

/// <summary>
/// Performance values calculated while preparing a player apply.
/// <see cref="CommitTo"/> publishes them after that apply succeeds.
/// </summary>
internal readonly record struct PlayerPerformanceMeasurement(
    long ApproximateVramBytes,
    long ApproximateEffectiveVramBytes,
    long DataTriangles,
    long ApproximateEffectiveTriangles)
{
    public void CommitTo(IPairPerformanceSubject subject)
    {
        subject.LastAppliedApproximateVRAMBytes = ApproximateVramBytes;
        subject.LastAppliedApproximateEffectiveVRAMBytes = ApproximateEffectiveVramBytes;
        subject.LastAppliedDataTris = DataTriangles;
        subject.LastAppliedApproximateEffectiveTris = ApproximateEffectiveTriangles;
    }
}

internal readonly record struct PlayerPerformanceCheckResult(bool Allowed, PlayerPerformanceMeasurement Measurement);
