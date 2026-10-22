using LightlessSync.LightlessConfiguration.Models;

using LightlessSync.Utils;

namespace LightlessSync.LightlessConfiguration.Configurations;

[Serializable]
public sealed class TempCollectionConfig : ILightlessConfiguration
{
    public int Version { get; set; } = 2;
    public SnapshotList<OrphanableTempCollectionEntry> OrphanableTempCollectionEntries { get; set; } = [];
}
