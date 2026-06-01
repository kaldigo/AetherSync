namespace LightlessSync.WebAPI.SignalR.Utils;

public enum ServerState
{
    Offline,
    Connecting,
    Reconnecting,
    Disconnecting,
    Disconnected,
    Connected,
    Unauthorized,
    Forbidden,
    VersionMisMatch,
    RateLimited,
    NoSecretKey,
    MultiChara,
    OAuthNotSignedIn,
    OAuthCharacterNotRegistered,
    OAuthUidNotAssigned,
    OAuthUidNotOnAccount,
    OAuthLoginTokenStale,
    NoAutoLogon
}