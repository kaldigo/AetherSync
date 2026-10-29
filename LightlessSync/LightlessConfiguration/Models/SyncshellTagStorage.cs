using LightlessSync.Utils;
using System.Collections.Concurrent;

namespace LightlessSync.LightlessConfiguration.Models;

[Serializable]
public class SyncshellTagStorage
{
    public SnapshotSet<string> ServerAvailableSyncshellTags { get; set; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, SnapshotList<string>> SyncshellPairedTags { get; set; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, uint> SyncshellColors { get; set; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, uint> SyncshellTagColors { get; set; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, int> SyncshellIcons { get; set; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, int> SyncshellTagIcons { get; set; } = new(StringComparer.Ordinal);
}
