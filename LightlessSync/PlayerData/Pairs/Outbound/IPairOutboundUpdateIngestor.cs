using LightlessSync.API.Data;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> captures outbound update state and visible user snapshots </summary>
internal interface IPairOutboundUpdateIngestor
{
    CharacterData? LastCreatedData { get; }
    int SessionVersion { get; }

    bool TryUpdateCreatedCharacterData(CharacterData characterData);

    List<UserData> CaptureAllVisibleUsers();

    List<UserData> CaptureNewVisibleUsers();

    void ResetVisibilitySnapshot();
}
