using LightlessSync.API.Data;

namespace LightlessSync.PlayerData.Pairs;

public interface ILocalCharacterDataSnapshotProvider
{
    CharacterData? CurrentSnapshot { get; }
}
