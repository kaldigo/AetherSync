namespace LightlessSync.PlayerData.Pairs;

/// <summary> supplies the player texture identities needed by performance checks </summary>
internal interface IPlayerPerformanceDataView
{
    /// <summary> unique player texture hashes in replacement order, excluding explicit file swaps </summary>
    IReadOnlyList<string> PlayerTextureHashes { get; }
}
