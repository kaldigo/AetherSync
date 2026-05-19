namespace LightlessSync.LightlessConfiguration.Models;

public sealed class OrphanableTempCollectionEntry
{
    public Guid Id { get; set; }
    public DateTime RegisteredAtUtc { get; set; } = DateTime.MinValue;
    public DateTime LastSeenAtUtc { get; set; } = DateTime.MinValue;
    public int HostProcessId { get; set; }
    public DateTime HostProcessStartedAtUtc { get; set; } = DateTime.MinValue;
}
