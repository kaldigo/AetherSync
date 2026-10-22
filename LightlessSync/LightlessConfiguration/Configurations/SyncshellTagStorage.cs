using System.Collections.Concurrent;

namespace LightlessSync.LightlessConfiguration.Configurations;

public class SyncshellTagStorage : ILightlessConfiguration
{
    public ConcurrentDictionary<string, Models.SyncshellTagStorage> ServerTagStorage { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int Version { get; set; } = 0;
}