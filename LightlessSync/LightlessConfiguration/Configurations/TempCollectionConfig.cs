using LightlessSync.LightlessConfiguration.Models;

namespace LightlessSync.LightlessConfiguration.Configurations;

[Serializable]
public sealed class TempCollectionConfig : ILightlessConfiguration
{
    public int Version { get; set; } = 1;
    public List<OrphanableTempCollectionEntry> OrphanableTempCollectionEntries { get; set; } = [];
}
