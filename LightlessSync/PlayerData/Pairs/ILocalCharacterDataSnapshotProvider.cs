using ApiCharacterData = LightlessSync.API.Data.CharacterData;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Data;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> exposes the current local outbound character data snapshot for analyzer </summary>
public interface ILocalCharacterDataSnapshotProvider
{
    /// <summary> gets the current character data snapshot </summary>
    ApiCharacterData? CurrentSnapshot { get; }

    /// <summary> gets an indented JSON export, reused until the captured state changes </summary>
    /// <remarks> returns null before the first capture and after the runtime is reset </remarks>
    string? CurrentSnapshotJson { get; }

    /// <summary> gets local resolved file replacement paths for the current snapshot </summary>
    IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> CurrentLocalFileReplacements { get; }
}
