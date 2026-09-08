namespace LightlessSync.Services.Profiles;

/// <summary> describes whether profile content is ready for display or editing </summary>
public enum ProfileDataState
{
    Loading,
    Ready,
    Unavailable,
    Blocked,
}
