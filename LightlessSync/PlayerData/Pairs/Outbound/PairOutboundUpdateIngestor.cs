using LightlessSync.API.Data;
using LightlessSync.API.Data.Comparer;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> tracks latest created data and visible user diff snapshots </summary>
internal sealed class PairOutboundUpdateIngestor : IPairOutboundUpdateIngestor
{
    private readonly PairManager _pairManager;
    private readonly List<UserData> _previouslyVisiblePlayers = [];
    private int _sessionVersion;

    public PairOutboundUpdateIngestor(PairManager pairManager)
    {
        _pairManager = pairManager;
    }

    public CharacterData? LastCreatedData { get; private set; }
    public int SessionVersion => Volatile.Read(ref _sessionVersion);

    public bool TryUpdateCreatedCharacterData(CharacterData characterData)
    {
        if (LastCreatedData is null
            || !string.Equals(characterData.DataHash.Value, LastCreatedData.DataHash.Value, StringComparison.Ordinal))
        {
            LastCreatedData = characterData;
            return true;
        }

        return false;
    }

    public List<UserData> CaptureAllVisibleUsers()
        => _pairManager.GetVisibleUsers();

    public List<UserData> CaptureNewVisibleUsers()
    {
        var allVisibleUsers = _pairManager.GetVisibleUsers();
        var newVisibleUsers = allVisibleUsers
            .Except(_previouslyVisiblePlayers, UserDataComparer.Instance)
            .ToList();

        _previouslyVisiblePlayers.Clear();
        _previouslyVisiblePlayers.AddRange(allVisibleUsers);

        return newVisibleUsers;
    }

    public void ResetVisibilitySnapshot()
    {
        _previouslyVisiblePlayers.Clear();
        Interlocked.Increment(ref _sessionVersion);
    }
}
