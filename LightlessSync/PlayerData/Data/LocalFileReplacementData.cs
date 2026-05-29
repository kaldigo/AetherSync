namespace LightlessSync.PlayerData.Data;

/// <summary> local resolved replacement path data that is NEVER sent to the server </summary>
public sealed record LocalFileReplacementData(
    string Hash,
    string ResolvedPath,
    string[] GamePaths);
