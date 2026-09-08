namespace LightlessSync.PlayerData.Pairs;

/// <summary>
/// Pair properties used by <see cref="PairRuntimeController"/>.
/// </summary>
internal interface IPairRuntimeOwner
{
    string RuntimeUid { get; }
    bool IsEffectivelyPaused { get; }
}
