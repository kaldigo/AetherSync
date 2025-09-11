namespace LightlessSync.LightlessConfiguration.Configurations;

public class PairTagStorage : ILightlessConfiguration
{
    public Dictionary<string, Models.PairTagStorage> ServerTagStorage { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int Version { get; set; } = 0;
}