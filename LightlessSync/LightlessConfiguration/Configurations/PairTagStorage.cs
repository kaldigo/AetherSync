using System.Collections.Concurrent;

namespace LightlessSync.LightlessConfiguration.Configurations;

public class PairTagStorage : ILightlessConfiguration
{
    public ConcurrentDictionary<string, Models.PairTagStorage> ServerTagStorage { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int Version { get; set; } = 0;
}