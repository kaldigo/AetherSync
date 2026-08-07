using LightlessSync.API.Data;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>
///     performance metrics for each pair handler
/// </summary>
public interface IPairPerformanceSubject
{
    string Ident { get; }
    string PlayerName { get; }
    UserData UserData { get; }
    bool IsPaused { get; }
    bool IsDirectlyPaired { get; }
    bool HasStickyPermissions { get; }
    long LastAppliedApproximateVRAMBytes { get; set; }
    long LastAppliedApproximateEffectiveVRAMBytes { get; set; }
    long LastAppliedDataTris { get; set; }
    long LastAppliedApproximateEffectiveTris { get; set; }
    /// <summary> returns whether this subject still owns the retained height state </summary>
    /// <param name="inputFingerprint">height input to validate, or null to validate only the subject lifetime</param>
    /// <returns>true when the subject and optional input are current</returns>
    bool IsCurrentHeightThresholdState(string? inputFingerprint);
    bool ShouldUseOriginalTexture(string hash);
    bool ShouldUseOriginalModel(string hash);
}
