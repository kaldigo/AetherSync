namespace LightlessSync.WebAPI.SignalR;

public record JwtIdentifier(string ApiUrl, string CharaHash, string UID, string SecretKeyOrOAuth, bool UseOAuth2)
{
    public override string ToString()
    {
        return "{JwtIdentifier; Url: " + ApiUrl + ", Chara: " + CharaHash + ", UID: " + UID + ", HasSecretKeyOrOAuth: " + !string.IsNullOrEmpty(SecretKeyOrOAuth) + "}";
    }
}