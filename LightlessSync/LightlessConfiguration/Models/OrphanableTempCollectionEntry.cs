namespace LightlessSync.LightlessConfiguration.Models;

public sealed class OrphanableTempCollectionEntry
{
    public Guid Id { get; set; }
    public DateTime RegisteredAtUtc { get; set; } = DateTime.MinValue;
}
