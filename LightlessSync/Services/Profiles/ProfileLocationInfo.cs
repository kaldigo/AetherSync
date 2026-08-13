namespace LightlessSync.Services.Profiles;

/// <summary> groups the optional location fields shared by user and syncshell profiles </summary>
public readonly record struct ProfileLocationInfo(
    ProfileHousingAddress? Housing,
    ProfileWorldInfo? World,
    ProfileTimeInfo? Time);
