namespace LightlessSync.LightlessConfiguration.Models;

[Serializable]
public class SyncshellTagStorage
{
    public HashSet<string> ServerAvailableSyncshellTags { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<string>> SyncshellPairedTags { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, uint> SyncshellColors { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, uint> SyncshellTagColors { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> SyncshellIcons { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> SyncshellTagIcons { get; set; } = new(StringComparer.Ordinal);
}
