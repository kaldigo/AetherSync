using LightlessSync.FileFormats;
using System.Collections.Concurrent;

namespace LightlessSync.LightlessConfiguration.Configurations;

public class XivDataStorageConfig : ILightlessConfiguration
{
    public ConcurrentDictionary<string, ModelTriangleData> ModelTriangles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int Version { get; set; } = 1;
}