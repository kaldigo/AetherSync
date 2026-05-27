using ApiCharacterData = LightlessSync.API.Data.CharacterData;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Data;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> exposes the current local outbound character data snapshot for analyzer </summary>
public interface ILocalCharacterDataSnapshotProvider
{
    /// <summary> gets the current character data snapshot </summary>
    ApiCharacterData? CurrentSnapshot { get; }

    /// <summary> gets local resolved file replacement paths for the current snapshot </summary>
    IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> CurrentLocalFileReplacements { get; }
}
