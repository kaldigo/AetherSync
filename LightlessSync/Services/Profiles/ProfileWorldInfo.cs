namespace LightlessSync.Services.Profiles;

public readonly record struct ProfileWorldInfo(
    uint DataCenterId,
    ushort WorldId)
{
    public bool IsValid => DataCenterId != 0 && WorldId != 0;
}
