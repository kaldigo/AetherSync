using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Pairs;

internal sealed class PairRelationshipState
{
    private UserPermissions _persistentOwnPermissions;
    private UserPermissions _persistentOtherPermissions;
    private UserPermissions _temporaryOwnPermissions;
    private UserPermissions _temporaryOtherPermissions;

    public PairRelationshipState(UserPermissions ownPermissions, UserPermissions otherPermissions)
    {
        _persistentOwnPermissions = ownPermissions;
        _persistentOtherPermissions = otherPermissions;
    }

    public TemporarySyncSource TemporarySources { get; private set; }
    public bool HasTemporaryConnection => TemporarySources != TemporarySyncSource.None;

    public void SetPersistent(UserPermissions ownPermissions, UserPermissions otherPermissions)
    {
        _persistentOwnPermissions = ownPermissions;
        _persistentOtherPermissions = otherPermissions;
    }

    public void SetPersistentOwn(UserPermissions permissions)
        => _persistentOwnPermissions = permissions;

    public void SetPersistentOther(UserPermissions permissions)
        => _persistentOtherPermissions = permissions;

    public bool SetTemporary(
        TemporarySyncSource sources,
        UserPermissions ownPermissions,
        UserPermissions otherPermissions)
    {
        if (TemporarySources == sources
            && _temporaryOwnPermissions == ownPermissions
            && _temporaryOtherPermissions == otherPermissions)
        {
            return false;
        }

        TemporarySources = sources;
        _temporaryOwnPermissions = ownPermissions;
        _temporaryOtherPermissions = otherPermissions;
        return true;
    }

    public (UserPermissions Own, UserPermissions Other) GetEffectivePermissions(bool hasPersistentConnection)
        => hasPersistentConnection
            ? (_persistentOwnPermissions, _persistentOtherPermissions)
            : (_temporaryOwnPermissions, _temporaryOtherPermissions);
}
