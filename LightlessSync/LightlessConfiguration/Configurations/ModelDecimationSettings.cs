namespace LightlessSync.LightlessConfiguration.Configurations;

public static class ModelDecimationDefaults
{
    public const bool EnableAutoDecimation = false;
    public const int TriangleThreshold = 1_000;
    public const double TargetRatio = 0.8;
    public const bool AvoidBodyIntersection = true;

    public const double BatchTargetRatio = 0.8;
    public const bool BatchAvoidBodyIntersection = true;
    public const bool ShowBatchDecimationWarning = true;

    public const bool KeepOriginalModelFiles = true;
    public const bool SkipPreferredPairs = true;
    public const bool AllowBody = false;
    public const bool AllowFaceHead = false;
    public const bool AllowTail = false;
    public const bool AllowClothing = true;
    public const bool AllowAccessories = true;
}
