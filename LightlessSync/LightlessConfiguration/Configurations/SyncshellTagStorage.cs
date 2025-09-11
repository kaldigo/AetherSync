namespace LightlessSync.LightlessConfiguration.Configurations;

public class SyncshellTagStorage : ILightlessConfiguration
{
    public Dictionary<string, Models.SyncshellTagStorage> ServerTagStorage { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int Version { get; set; } = 0;
}