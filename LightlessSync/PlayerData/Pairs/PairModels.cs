namespace LightlessSync.PlayerData.Pairs;

public readonly record struct PairUniqueIdentifier(string UserId);

public sealed record PairTriangleMetrics(long Active, long? BeforeDecimation)
{
    public static PairTriangleMetrics Empty { get; } = new(0, 0);
    public long? Saved => BeforeDecimation is { } original && original >= Active ? original - Active : null;
}
