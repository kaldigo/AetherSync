using LightlessSync.Utils;
using System.Collections.Concurrent;

namespace LightlessSync.LightlessConfiguration.Models;

[Serializable]
public class PairTagStorage
{
    public SnapshotSet<string> OpenPairTags { get; set; } = new(StringComparer.Ordinal);
    public SnapshotSet<string> ServerAvailablePairTags { get; set; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, SnapshotList<string>> UidServerPairedUserTags { get; set; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, uint> PairTagColors { get; set; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, int> PairTagIcons { get; set; } = new(StringComparer.Ordinal);
    private List<string> _folderOrder = [];

    public List<string> FolderOrder
    {
        get => Volatile.Read(ref _folderOrder);
        set => Volatile.Write(ref _folderOrder, value);
    }
    public int FolderOrderVersion { get; set; }
}
